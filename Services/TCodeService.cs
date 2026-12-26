using Microsoft.Extensions.Logging;
using Voxta.Modules.TCode.Helper;
using Voxta.Modules.TCode.Models;
using System.Text;

namespace Voxta.Modules.TCode.Services;

/// <summary>
/// Core service for controlling TCode devices
/// </summary>
public class TCodeService
{
    private readonly ILogger<TCodeService> _logger;
    private readonly ConnectionHandler _connectionHandler;
    private Device _device;
    private TCodeModuleSettings _settings;
    private UserDevice _selectedDevice;
    private Task? _updateTCodeTask;
    private bool _isInitialized;

    /// <summary>
    /// Number of active chats whose TCode augmentation is currently activated.
    /// The device runtime (update loop + connection) only runs while this is
    /// greater than zero, so users who rarely open a chat don't pay for a
    /// background loop and an open connection they never use.
    /// </summary>
    private int _activeChatCount;
    private CancellationTokenSource? _loopCts;
    private readonly object _lifecycleLock = new();

    /// <summary>
    /// Shared phase clock for oscillating channels, as a 0-1 fraction of a
    /// full back-and-forth cycle. It advances at the stroke channel's rhythm
    /// and FREEZES while the stroke is not moving, so other channels keep
    /// their phase offset relative to the stroke instead of drifting away.
    /// Each channel samples the clock with its own Phase offset added.
    /// </summary>
    private double _phaseClock;
    private long _phaseClockLastMs;

    /// <summary>
    /// Raised when the device connection state changes. Chat augmentations use
    /// this to keep the AI informed of the real device state.
    /// </summary>
    public event EventHandler? StateChanged;

    private bool _disconnectRequested;

    /// <summary>
    /// True if the most recent disconnect was initiated deliberately (disconnect
    /// tool or action), as opposed to the device dropping unexpectedly.
    /// </summary>
    public bool DisconnectWasRequested => _disconnectRequested;

    public TCodeService(ILogger<TCodeService> logger)
    {
        _logger = logger;
        _connectionHandler = new ConnectionHandler(logger);

        // Placeholder until Initialize binds the real settings.
        _settings = new TCodeModuleSettings();
        _selectedDevice = _settings.GetActiveDevice();
        _device = new Device(_selectedDevice);
        _connectionHandler.ConnectedStateChange += OnConnectionChange;
    }

    /// <summary>
    /// Initialize the service with settings
    /// </summary>
    public void Initialize(TCodeModuleSettings settings)
    {
        _settings = settings;
        _selectedDevice = settings.GetActiveDevice();

        // The channel map is the full predefined set for every device, and the
        // connection parameters travel with the device, so rebuild it from
        // settings.
        _device = new Device(_selectedDevice);

        InitSettings(_device, _selectedDevice);
        _connectionHandler.Init(_device.ConnectionType);
        _isInitialized = true;

        // NOTE: the update loop and the connection are deliberately NOT
        // started here. They only run while at least one chat has the TCode
        // augmentation active (see Acquire/ReleaseAsync), so installing the
        // module costs nothing in the background. If a chat is already active
        // when settings are reloaded, the running loop picks up the rebuilt
        // channel map on its next iteration.
        if (_activeChatCount > 0)
            _logger.LogInformation(
                "TCode settings reloaded for device: {DeviceName}; {Count} chat(s) active, runtime keeps running",
                _selectedDevice.Name, _activeChatCount);
        else
            _logger.LogInformation(
                "TCode service configured with device: {DeviceName}; it will start when a chat activates the augmentation",
                _selectedDevice.Name);
    }

    /// <summary>
    /// Connect to the configured device. The connection parameters live on
    /// the device object itself (copied from settings when it was built).
    /// </summary>
    public async Task Connect()
    {
        _disconnectRequested = false;
        if (_device.ConnectionType == ConnectionType.Serial && !_connectionHandler.IsConnected(ConnectionType.Serial))
        {
            await _connectionHandler.Connect(_device.ConnectionType, _device.SerialPort);
        }
        else if (_device.ConnectionType == ConnectionType.UDP || _device.ConnectionType == ConnectionType.WebSocket)
        {
            await _connectionHandler.Connect(_device.ConnectionType, _device.NetworkAddress, _device.NetworkPort);
        }
    }

    /// <summary>
    /// Disconnect from the device
    /// </summary>
    public async Task Disconnect()
    {
        _disconnectRequested = true;
        await _connectionHandler.Disconnect();
    }

    /// <summary>
    /// Take a lease on the device runtime for a chat that just activated the
    /// TCode augmentation. The FIRST lease starts the update loop and
    /// auto-connects the configured device; later leases are no-ops. Every
    /// lease must be paired with a <see cref="ReleaseAsync"/> call when the
    /// chat ends. Returns true if this call was the one that started the
    /// runtime.
    /// </summary>
    public bool Acquire()
    {
        lock (_lifecycleLock)
        {
            _activeChatCount++;
            if (_activeChatCount > 1 || _loopCts != null)
                return false;

            _loopCts = new CancellationTokenSource();
            _updateTCodeTask = UpdateTCode(_loopCts.Token);

            // Auto-connect so a configured device works without any tool call.
            _ = Connect();

            _logger.LogInformation(
                "TCode runtime started for the first active chat (device: {DeviceName})",
                _selectedDevice.Name);
            return true;
        }
    }

    /// <summary>
    /// Release a lease taken by <see cref="Acquire"/> when a chat ends. When
    /// the LAST chat releases, the update loop is stopped and all channel
    /// state is reset to defaults, so the module uses no resources while no
    /// chat is using it — and the next chat starts from a clean device
    /// (disconnected, at its default position) instead of inheriting stale
    /// motion state from the previous conversation.
    /// </summary>
    public async Task ReleaseAsync()
    {
        Task? loopTask;
        lock (_lifecycleLock)
        {
            if (_activeChatCount <= 0)
                return;

            _activeChatCount--;
            if (_activeChatCount > 0)
                return;

            // Last chat left: stop the runtime.
            loopTask = _updateTCodeTask;
            _updateTCodeTask = null;
            _loopCts?.Cancel();
            _loopCts = null;
        }

        // Let the loop observe the cancellation and exit before resetting
        // state, so it can't build a frame from half-reset channels.
        if (loopTask != null)
        {
            try
            {
                await loopTask;
            }
            catch (OperationCanceledException)
            {
                // Expected: the loop was cancelled on shutdown.
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "TCode update loop ended with an error during shutdown");
            }
        }

        ResetChannelState();
        _logger.LogInformation("TCode runtime stopped: no active chats are using the module");
    }

    /// <summary>
    /// Reset every channel to its default, at-rest state: stopped, centered,
    /// no phase, no remembered position. Called when the last chat ends, so
    /// the next chat starts from a clean slate — the device is assumed
    /// disconnected and sitting at its default position. Settings-derived
    /// values (Min/Max/Enabled) are kept; only runtime state is cleared.
    /// </summary>
    public void ResetChannelState()
    {
        foreach (var channel in _device.ChannelsMap.Values)
        {
            channel.Lock();
            channel.Target.Mode = "stop";
            channel.Target.Top = channel.IsSwitch ? 0 : 5000;
            channel.Target.Bottom = channel.IsSwitch ? 0 : 5000;
            channel.Target.Speed = 0;
            channel.LastPosition = null;
            channel.LastRange = null;
            channel.Phase = 0;
            channel.AtTop = false;
            channel.Timer = 0;
            channel.LastTimer = 0;
            channel.LastTCode = "";
            channel.LastSentTCode = null;
            channel.LastPhaseSegment = null;
            channel.Unlock();
        }

        _phaseClock = 0;
        _logger.LogInformation("TCode channel state reset to defaults (device assumed disconnected at rest)");
    }

    /// <summary>
    /// Handle a stroke action
    /// </summary>
    public void HandleStroke(Dictionary<string, string> arguments)
    {
        _logger.LogInformation("Handling stroke action");
        
        foreach (var channelKV in _device.ChannelsMap)
        {
            var channel = channelKV.Value;
            if (!channel.Enabled)
                continue;
                
            if (channel.IsSwitch)
            {
                var positionSwitchString = arguments.GetValueOrDefault(channel.PositionName);
                if (positionSwitchString == null)
                {
                    StopChannel(ref channel);
                    continue;
                }
                
                if (!int.TryParse(positionSwitchString, out int switchPosition))
                {
                    StopChannel(ref channel);
                    continue;
                }
                
                switchPosition = Math.Clamp(switchPosition, channel.PositionPercentage?.Item1 ?? 0, channel.PositionPercentage?.Item2 ?? 100);
                SendTCode(GetTCode(channelKV.Key, MathExtension.Map(switchPosition, 
                    channel.PositionPercentage?.Item1 ?? 0, 
                    channel.PositionPercentage?.Item2 ?? 100, 
                    channel.Min, 
                    channel.Max)));
                continue;
            }
            
            var rangeString = arguments.GetValueOrDefault(channel.RangeName);
            var positionString = arguments.GetValueOrDefault(channel.PositionName);
            var speedString = arguments.GetValueOrDefault(channel.SpeedName) ?? "0";

            // A missing or unparsable position no longer stops the channel: it falls
            // back to the last position this channel was given (or 50, the center, if
            // it has never been set). This lets the model drive a channel with just
            // range + speed — the common case — and the channel keeps oscillating
            // around where it already was instead of being frozen.
            int range = 0;
            int position = 0;
            var hasRange = rangeString != null && int.TryParse(rangeString, out range);
            var hasPosition = positionString != null && int.TryParse(positionString, out position);
            if (!hasPosition)
                position = channel.LastPosition ?? 50;

            // A missing range falls back to the last range this channel was given.
            // This lets the model change a channel's speed or phase without
            // re-stating the range every time — the channel keeps its previous
            // oscillation width instead of being stopped. If the channel has
            // never been given a range, default to 50 so it still moves.
            var hasSpeed = speedString != "0" && int.TryParse(speedString, out var speedCheck) && speedCheck > 0;
            if (!hasRange)
            {
                if (channel.LastRange.HasValue)
                {
                    range = channel.LastRange.Value;
                    hasRange = true;
                }
                else if (hasSpeed)
                {
                    // No range ever set but speed requested: use a sensible default
                    // so the channel actually oscillates on its first invocation.
                    range = 50;
                    hasRange = true;
                }
            }

            if (!hasRange)
            {
                // No usable range and no speed: hold the channel at its position (no oscillation).
                StopChannel(ref channel);
                continue;
            }

            var speed = 0f;

            // Phase semantics: 0 = the channel runs on its OWN speed, independent
            // of the stroke. Non-zero = the channel locks to the stroke's rhythm
            // (a full cycle is two half-cycles of the stroke speed) and the phase
            // value is its offset within that cycle; the channel's own speed is
            // then ignored. The stroke channel is the backbone and always runs on
            // its own speed.
            var phaseString = arguments.GetValueOrDefault(channel.PhaseName) ?? "0";
            var phasePercent = int.TryParse(phaseString, out var p) ? p : 0;
            phasePercent = Math.Clamp(phasePercent, channel.PhasePercentage?.Item1 ?? 0, channel.PhasePercentage?.Item2 ?? 100);
            channel.Phase = phasePercent / 100f;
            if (channelKV.Key == ChannelID.Stroke)
                channel.Phase = 0;
            
            var rangeTotal = Math.Clamp(Math.Abs(channel.Max - channel.Min), ChannelDefault.TCodeMin, ChannelDefault.TCodeMax);
            var rangePercentage = range / 100f;
            var positionPercentage = position / 100f;
            var offset = MathExtension.Map((int)(rangeTotal * positionPercentage), 0, rangeTotal, channel.Min, channel.Max);
            var rangeTCodeMiddle = (int)(rangeTotal * rangePercentage) / 2;
            
            var max = Math.Clamp(offset + rangeTCodeMiddle, channel.Min, channel.Max);
            var min = Math.Clamp(offset - rangeTCodeMiddle, channel.Min, channel.Max);
            
            if (max != min && float.TryParse(speedString, out speed))
            {
                speed = Math.Clamp((int)Math.Round(speed), channel.SpeedPercentage?.Item1 ?? 0, channel.SpeedPercentage?.Item2 ?? 100);
                if (!ChannelDefault.UseStreaming)
                {
                    speed = MathExtension.Map((int)Math.Round(speed), 
                        channel.SpeedPercentage?.Item1 ?? 1, 
                        channel.SpeedPercentage?.Item2 ?? 100, 
                        _selectedDevice.MaxInterval, 
                        _selectedDevice.MinInterval);
                }
            }
            
            channel.Target.Mode = "stroke";
            channel.Target.Top = max;
            channel.Target.Bottom = min;
            channel.Target.Speed = speed;

            // Remember the position so a later call that omits it keeps this channel
            // oscillating around the same center instead of snapping to the middle.
            channel.LastPosition = position;

            // Remember the range so a later call that omits it (e.g. only changing
            // speed or phase) keeps this channel oscillating with its previous
            // width instead of being stopped.
            if (hasRange)
                channel.LastRange = range;

            _logger.LogInformation("{Name} Top: {Top}, Bottom: {Bottom}, Speed: {Speed}", 
                channel.FullName, max, min, speed);
        }
    }

    /// <summary>
    /// Apply a manual stroke pattern (range/position/speed percentages, plus an
    /// optional phase offset relative to the stroke backbone) directly
    /// to all enabled motion channels, bypassing the AI. Used by the /tcode pattern
    /// manual command.
    /// </summary>
    public void HandlePattern(int range, int position, int speed, int phase = 0)
    {
        _logger.LogInformation("Handling manual pattern: range {Range}, position {Position}, speed {Speed}, phase {Phase}",
            range, position, speed, phase);

        var arguments = new Dictionary<string, string>();
        foreach (var channelKV in _device.ChannelsMap)
        {
            var channel = channelKV.Value;
            if (!channel.Enabled || channel.IsSwitch)
                continue;

            arguments[channel.RangeName] = range.ToString();
            arguments[channel.PositionName] = position.ToString();
            arguments[channel.SpeedName] = speed.ToString();
            arguments[channel.PhaseName] = phase.ToString();
        }

        if (arguments.Count == 0)
        {
            _logger.LogWarning("Manual pattern requested but no enabled motion channels");
            return;
        }

        HandleStroke(arguments);
    }

    /// <summary>
    /// Stop all channels
    /// </summary>
    public void HandleStop()
    {
        _logger.LogInformation("Handling stop action");
        foreach (var channelKV in _device.ChannelsMap)
        {
            var channel = channelKV.Value;
            StopChannel(ref channel);
        }
    }

    /// <summary>
    /// Check if connected
    /// </summary>
    public bool IsConnected() => _connectionHandler.IsConnected();

    /// <summary>
    /// Build a human-readable description of the current device state.
    /// Used as tool results and context so the AI always knows the real state.
    /// </summary>
    public string DescribeDeviceState()
    {
        var device = GetSelectedDevice();
        var status = IsConnected() ? "connected" : "disconnected";
        return $"TCode device ({device.Name}, {device.ConnectionType}) is {status}.";
    }

    /// <summary>
    /// Get the currently selected device
    /// </summary>
    public UserDevice GetSelectedDevice() => _selectedDevice;

    /// <summary>
    /// All configured devices (from settings), in list order.
    /// </summary>
    public IReadOnlyList<UserDevice> GetDevices() => _settings.Devices;

    /// <summary>
    /// The names of all configured devices, for the /tcode devices command.
    /// </summary>
    public IReadOnlyList<string> GetDeviceNames() =>
        _settings.Devices.Select(d => d.Name).ToList();

    /// <summary>
    /// Switch the active device to the named one: stop the current motion,
    /// disconnect, rebuild the runtime device from the new profile, reset all
    /// channel state (the new device is assumed disconnected and at rest), and
    /// reconnect if a chat is actively using the module. Only one device is
    /// ever connected at a time. Returns false when no device has that name.
    /// </summary>
    public async Task<bool> SwitchDevice(string name)
    {
        var target = _settings.Devices
            .FirstOrDefault(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            _logger.LogWarning("Cannot switch to TCode device '{Name}': no device with that name is configured", name);
            return false;
        }

        // Stop any motion and drop the current connection before swapping.
        HandleStop();
        await Disconnect();

        // Rebuild the runtime device from the new profile.
        _selectedDevice = target;
        _device = new Device(target);
        InitSettings(_device, _selectedDevice);
        _connectionHandler.Init(_device.ConnectionType);

        // Clean slate: the new device is assumed disconnected and at rest.
        ResetChannelState();

        // Reconnect only if a chat is actively using the module; otherwise the
        // new device simply becomes the one that connects on the next chat.
        if (_activeChatCount > 0)
            await Connect();

        _logger.LogInformation("Switched TCode active device to {DeviceName}", target.Name);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// Whether pattern memory is enabled in the module settings. When false the
    /// augmentation hides the save/delete tools and stores nothing.
    /// </summary>
    public bool PatternMemoryEnabled => _settings.EnablePatternMemory;

    /// <summary>
    /// Whether saved patterns are scoped per character (one book per character)
    /// rather than per user (one shared book). Only meaningful when
    /// <see cref="PatternMemoryEnabled"/> is true.
    /// </summary>
    public bool PerCharacterPatternsEnabled => _settings.EnablePerCharacterPatterns;

    /// <summary>
    /// Snapshot the currently applied motion pattern as 0-100 percentages — the
    /// same values the stroke tool takes — so it can be saved and re-applied
    /// later. Channels that are stopped (centered, not moving) are skipped.
    /// </summary>
    public Dictionary<string, SavedChannelPattern> SnapshotPattern()
    {
        var result = new Dictionary<string, SavedChannelPattern>();

        foreach (var channel in _device.ChannelsMap.Values)
        {
            if (!channel.Enabled || channel.IsSwitch)
                continue;

            var top = channel.Target.Top;
            var bottom = channel.Target.Bottom;

            // Stopped channels sit centered (top == bottom) with no speed: not a pattern.
            if (top == bottom && channel.Target.Speed <= 0)
                continue;

            var rangeTotal = Math.Max(1, Math.Abs(channel.Max - channel.Min));
            var middle = (top - bottom) / 2f;
            var offset = (top + bottom) / 2f;

            var rangePct = (int)Math.Round(middle * 2f / rangeTotal * 100f);
            var positionPct = (int)Math.Round((offset - channel.Min) / rangeTotal * 100f);

            // Target.Speed holds the interval in ms when not streaming (mapped
            // from the 0-100 speed percentage); invert that mapping here.
            var speedLo = channel.SpeedPercentage?.Item1 ?? 1;
            var speedHi = channel.SpeedPercentage?.Item2 ?? 100;
            var speedPct = ChannelDefault.UseStreaming
                ? (int)Math.Round(channel.Target.Speed)
                : (int)Math.Round(
                    (channel.Target.Speed - _selectedDevice.MaxInterval)
                        * (speedHi - speedLo)
                        / (float)(_selectedDevice.MinInterval - _selectedDevice.MaxInterval)
                    + speedLo);
            speedPct = Math.Clamp(speedPct, speedLo, speedHi);

            var phasePct = (int)Math.Round(channel.Phase * 100f);

            result[channel.FullName] = new SavedChannelPattern
            {
                Range = Math.Clamp(rangePct, 0, 100),
                Position = Math.Clamp(positionPct, 0, 100),
                Speed = speedPct,
                Phase = Math.Clamp(phasePct, 0, 100),
            };
        }

        return result;
    }

    /// <summary>
    /// Describe the motion currently running on the device as a compact string in
    /// the same 0-100 value space the stroke tool takes, so the model can see what
    /// is actually moving right now and evolve from it instead of replaying a
    /// remembered transition. Returns "disconnected" when the device is not
    /// connected and "at rest" when nothing is moving. This is a read-only view
    /// for context/prompting; pattern memory keeps using
    /// <see cref="SnapshotPattern"/> directly.
    /// </summary>
    public string DescribeCurrentMotion()
    {
        if (!IsConnected())
            return "disconnected";

        var snapshot = SnapshotPattern();
        if (snapshot.Count == 0)
            return "at rest";

        // Map FullName -> enabled channel so we can render with the real argument
        // names (strokeRange, twistSpeed, ...) the stroke tool expects.
        var byName = new Dictionary<string, Channel>(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in _device.ChannelsMap.Values)
            if (channel.Enabled)
                byName[channel.FullName] = channel;

        var parts = new List<string>();
        foreach (var (name, values) in snapshot)
        {
            if (!byName.TryGetValue(name, out var channel))
                continue;

            var part = $"{channel.RangeName} {values.Range}, {channel.PositionName} {values.Position}, {channel.SpeedName} {values.Speed}";
            if (values.Phase != 0)
                part += $", {channel.PhaseName} {values.Phase}";
            parts.Add(part);
        }

        return parts.Count == 0 ? "at rest" : string.Join(" | ", parts);
    }

    /// <summary>
    /// The live channel map (settings applied). Used by the chat augmentation so
    /// tool schemas and argument parsing operate on the same channel instances
    /// that HandleStroke/UpdateTCode use, instead of a throwaway copy.
    /// </summary>
    public IReadOnlyDictionary<ChannelID, Channel> GetChannels() => _device.ChannelsMap;

    /// <summary>
    /// Last TCode string sent to the device (updated by the update loop).
    /// Exposed for diagnostics so tool results can report what actually went out.
    /// </summary>
    public string LastSentTCode => _lastSentTCode;
    private string _lastSentTCode = "";

    /// <summary>
    /// Send a TCode string to the device and record it for diagnostics.
    /// </summary>
    public void SendTCode(string tcode)
    {
        _lastSentTCode = tcode;
        _connectionHandler.SendTCode(tcode);
    }

    private void OnConnectionChange(object? sender, ConnectionEventArgs e)
    {
        _logger.LogInformation("Connection for {Type} changed to: {State}", e.Type, e.State);

        // A fresh connection clears the intentional-disconnect marker, so a
        // later unexpected drop is still reported to the chat.
        if (e.State == ConnectState.Connected)
        {
            _disconnectRequested = false;

            // Delta-only sending means the device may have missed values while
            // it was disconnected (or a message was lost on the wireless link).
            // Force every channel to re-send its current value once, even if it
            // hasn't changed since the last send.
            foreach (var channel in _device.ChannelsMap.Values)
            {
                channel.LastSentTCode = null;
                channel.LastPhaseSegment = null;
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void InitSettings(Device device, UserDevice userDevice)
    {
        _logger.LogInformation("Initializing settings for device: {DeviceName}", userDevice.Name);
        
        // Initialize each channel based on device configuration
        if (device.ChannelsMap.TryGetValue(ChannelID.Stroke, out var strokeChannel))
        {
            strokeChannel.Min = userDevice.StrokeMin;
            strokeChannel.Max = userDevice.StrokeMax;
            strokeChannel.Enabled = userDevice.StrokeEnabled;
        }
        
        if (device.ChannelsMap.TryGetValue(ChannelID.Surge, out var surgeChannel))
        {
            surgeChannel.Min = userDevice.SurgeMin;
            surgeChannel.Max = userDevice.SurgeMax;
            surgeChannel.Enabled = userDevice.SurgeEnabled;
        }
        
        if (device.ChannelsMap.TryGetValue(ChannelID.Sway, out var swayChannel))
        {
            swayChannel.Min = userDevice.SwayMin;
            swayChannel.Max = userDevice.SwayMax;
            swayChannel.Enabled = userDevice.SwayEnabled;
        }
        
        if (device.ChannelsMap.TryGetValue(ChannelID.Twist, out var twistChannel))
        {
            twistChannel.Min = userDevice.TwistMin;
            twistChannel.Max = userDevice.TwistMax;
            twistChannel.Enabled = userDevice.TwistEnabled;
        }
        
        if (device.ChannelsMap.TryGetValue(ChannelID.Roll, out var rollChannel))
        {
            rollChannel.Min = userDevice.RollMin;
            rollChannel.Max = userDevice.RollMax;
            rollChannel.Enabled = userDevice.RollEnabled;
        }
        
        if (device.ChannelsMap.TryGetValue(ChannelID.Pitch, out var pitchChannel))
        {
            pitchChannel.Min = userDevice.PitchMin;
            pitchChannel.Max = userDevice.PitchMax;
            pitchChannel.Enabled = userDevice.PitchEnabled;
        }
        
        if (device.ChannelsMap.TryGetValue(ChannelID.SuckLevel, out var suckChannel))
        {
            suckChannel.Enabled = userDevice.SuckEnabled;
        }
        
        if (device.ChannelsMap.TryGetValue(ChannelID.Vibe1, out var vibe1Channel))
        {
            vibe1Channel.Enabled = userDevice.Vibe1Enabled;
        }
        
        if (device.ChannelsMap.TryGetValue(ChannelID.Vibe2, out var vibe2Channel))
        {
            vibe2Channel.Enabled = userDevice.Vibe2Enabled;
        }
        
        if (device.ChannelsMap.TryGetValue(ChannelID.Lube, out var lubeChannel))
        {
            lubeChannel.Enabled = userDevice.LubeEnabled;
        }
    }

    private async Task UpdateTCode(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting TCode update loop");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int period = 10;
        _phaseClockLastMs = watch.ElapsedMilliseconds;
        
        try
        {
        while (true)
        {
            if (!_connectionHandler.IsConnected())
            {
                await Task.Delay(1000, cancellationToken);
                _phaseClockLastMs = watch.ElapsedMilliseconds;
                continue;
            }
            
            // Advance the shared phase clock at the stroke channel's rhythm.
            // Only channels with a non-zero phase lock to this clock; the clock
            // freezes while the stroke is not moving so phase-locked channels
            // hold their offset relative to it instead of drifting.
            var nowMs = watch.ElapsedMilliseconds;
            var elapsed = nowMs - _phaseClockLastMs;
            _phaseClockLastMs = nowMs;
            
            var strokeChannel = _device.ChannelsMap.TryGetValue(ChannelID.Stroke, out var sc) ? sc : null;
            if (strokeChannel != null && strokeChannel.Enabled && strokeChannel.Target.Speed > 0)
            {
                // A full back-and-forth cycle is two half-cycles (top->bottom
                // and bottom->top), each lasting Target.Speed milliseconds.
                _phaseClock += elapsed / (strokeChannel.Target.Speed * 2.0);
                _phaseClock %= 1.0;
            }
            
            // Delta-only sending (the link is wireless, so keep it minimal):
            // each channel's command is put on the wire exactly once — when its
            // value changes — and never re-sent. Multiple channels that changed
            // in the same tick are batched into one space-separated message.
            var tcode = new StringBuilder();
            var hasChannel = false;
            
            foreach (var channelKV in _device.ChannelsMap)
            {
                var channel = channelKV.Value;
                if (!channel.Enabled)
                    continue;
                    
                channel.Lock();
                string? command = null;
                if (channel.Target.Speed > 0)
                {
                    if (channel.Phase > 0 && strokeChannel != null && strokeChannel.Target.Speed > 0)
                    {
                        // Phase-locked channel: slaved to the stroke's rhythm via
                        // the shared phase clock, like the xtp timer-offset
                        // approach. The channel only toggles between its two
                        // endpoints when it crosses a half-cycle boundary — once
                        // per half-cycle, offset from the stroke by the phase
                        // value. The firmware's I command interpolates between
                        // the endpoints, so no per-tick streaming is needed.
                        var phase = (_phaseClock + channel.Phase) % 1.0;
                        var segment = phase < 0.5 ? "up" : "down";
                        if (segment != channel.LastPhaseSegment)
                        {
                            channel.LastPhaseSegment = segment;
                            // "up" = moving toward Top, "down" = toward Bottom.
                            // Send the endpoint the channel is heading to, with
                            // the STROKE's half-cycle time as the I interval so
                            // the firmware's interpolation stays locked to the
                            // stroke's rhythm (this channel's own Speed is
                            // ignored while phase-locked).
                            var interval = (int)strokeChannel.Target.Speed;
                            command = GetTCode(channelKV.Key,
                                (int)(segment == "up" ? channel.Target.Top : channel.Target.Bottom),
                                interval);
                            channel.AtTop = segment == "up";
                        }
                    }
                    else
                    {
                        // Independent channel (phase 0, or no stroke to lock
                        // to): toggle between the two endpoints on the
                        // channel's OWN speed, exactly as before phase was
                        // introduced. The firmware interpolates between the
                        // streamed endpoints (G0/I smoothing).
                        if (nowMs - channel.LastTimer > channel.Target.Speed)
                        {
                            channel.LastTimer = nowMs;
                            // Match the original TCode.Voxta provider: compute the
                            // endpoint with the CURRENT AtTop, THEN flip, so the
                            // channel starts at Bottom (AtTop=false) on its first
                            // peak. The port had flipped first, swapping the start.
                            command = GetTCode(channelKV.Key,
                                (int)(channel.AtTop ? channel.Target.Top : channel.Target.Bottom),
                                (int)channel.Target.Speed);
                            channel.AtTop = !channel.AtTop;
                        }
                    }
                }
                
                // Only a NEW command crosses the wire — a channel whose value
                // hasn't changed since its last send contributes nothing.
                if (command != null && command != channel.LastSentTCode)
                {
                    channel.LastSentTCode = command;
                    if (hasChannel)
                        tcode.Append(' ');
                    tcode.Append(command);
                    hasChannel = true;
                }
                channel.Unlock();
            }
            
            if (hasChannel)
            {
                SendTCode(tcode.ToString());
            }
            
            await Task.Delay(period, cancellationToken);
        }
        }
        catch (OperationCanceledException)
        {
            // Expected when the last chat releases the runtime (ReleaseAsync).
            _logger.LogInformation("TCode update loop stopped");
        }
    }

    private void StopChannel(ref Channel channel)
    {
        channel.Lock();
        channel.Target.Mode = "stop";
        channel.Target.Top = channel.IsSwitch ? 0 : 5000;
        channel.Target.Bottom = channel.IsSwitch ? 0 : 5000;
        channel.Target.Speed = 0;
        channel.Unlock();
    }

    private string GetTCode(ChannelID channelID, int value, int speed = -1)
    {
        var channel = _device.ChannelsMap[channelID];
        value = Math.Clamp(value, channel.Min, channel.Max);
        
        string intervalOut = "";
        if (speed > -1)
        {
            intervalOut = "I" + speed.ToString();
        }
        
        return channel.Name + value.ToString().PadLeft(4, '0') + intervalOut + "G0";
    }
}