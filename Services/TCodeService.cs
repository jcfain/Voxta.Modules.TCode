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
        _selectedDevice = _settings.Device;
        _device = new Device(_selectedDevice.DeviceType);
        _connectionHandler.ConnectedStateChange += OnConnectionChange;
    }

    /// <summary>
    /// Initialize the service with settings
    /// </summary>
    public void Initialize(TCodeModuleSettings settings)
    {
        _settings = settings;
        _selectedDevice = settings.Device;

        // The channel map depends on the device type, so rebuild it.
        _device = new Device(_selectedDevice.DeviceType);

        InitSettings(_device, _selectedDevice);
        _connectionHandler.Init(_selectedDevice.ConnectionType);
        _isInitialized = true;

        // Start the update loop once.
        _updateTCodeTask ??= UpdateTCode();

        // Auto-connect so a configured device works without any tool call.
        _ = Connect();

        _logger.LogInformation("TCode service initialized with device: {DeviceName} ({DeviceType})",
            _selectedDevice.Name, _selectedDevice.DeviceType);
    }

    /// <summary>
    /// Connect to the configured device
    /// </summary>
    public async Task Connect()
    {
        _disconnectRequested = false;
        if (_selectedDevice.ConnectionType == ConnectionType.Serial && !_connectionHandler.IsConnected(ConnectionType.Serial))
        {
            await _connectionHandler.Connect(_selectedDevice.ConnectionType, _selectedDevice.SerialPort);
        }
        else if (_selectedDevice.ConnectionType == ConnectionType.UDP || _selectedDevice.ConnectionType == ConnectionType.WebSocket)
        {
            await _connectionHandler.Connect(_selectedDevice.ConnectionType, _selectedDevice.NetworkAddress, _selectedDevice.NetworkPort);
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
            
            if (rangeString == null || positionString == null)
            {
                StopChannel(ref channel);
                continue;
            }
            
            if (!int.TryParse(rangeString, out int range) || !int.TryParse(positionString, out int position))
            {
                StopChannel(ref channel);
                continue;
            }
            
            var speedString = arguments.GetValueOrDefault(channel.SpeedName) ?? "0";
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
    /// Whether pattern memory is enabled in the module settings. When false the
    /// augmentation hides the save/delete tools and stores nothing.
    /// </summary>
    public bool PatternMemoryEnabled => _settings.EnablePatternMemory;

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
            _disconnectRequested = false;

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

    private async Task UpdateTCode()
    {
        _logger.LogInformation("Starting TCode update loop");
        var tcode = new StringBuilder();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int period = 10;
        _phaseClockLastMs = watch.ElapsedMilliseconds;
        
        while (true)
        {
            if (!_connectionHandler.IsConnected())
            {
                await Task.Delay(1000);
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
            
            foreach (var channelKV in _device.ChannelsMap)
            {
                var channel = channelKV.Value;
                if (!channel.Enabled)
                    continue;
                    
                channel.Lock();
                if (channel.Target.Speed > 0)
                {
                    if (channel.Phase > 0 && strokeChannel != null && strokeChannel.Target.Speed > 0)
                    {
                        // Phase-locked channel: slaved to the stroke's rhythm.
                        // Sample the shared clock with this channel's phase
                        // offset added, and interpolate smoothly across the
                        // range (the firmware's G0/I smoothing handles the
                        // actual motion between the points we stream).
                        var phase = (_phaseClock + channel.Phase) % 1.0;
                        
                        // Triangle wave over the cycle: 0 -> 1 -> 0. The first
                        // half maps bottom->top, the second half top->bottom.
                        int value;
                        if (phase < 0.5)
                            value = (int)(channel.Target.Bottom + (channel.Target.Top - channel.Target.Bottom) * (phase * 2.0));
                        else
                            value = (int)(channel.Target.Top + (channel.Target.Bottom - channel.Target.Top) * ((phase - 0.5) * 2.0));
                        
                        // Keep AtTop in sync so diagnostics and any consumers
                        // see which end of the range the channel is at.
                        channel.AtTop = phase >= 0.25 && phase < 0.75;
                        
                        channel.LastTCode = GetTCode(channelKV.Key, value, (int)channel.Target.Speed);
                        tcode.Append(channel.LastTCode);
                        
                        if (!_device.ChannelsMap.Last().Equals(channelKV))
                        {
                            tcode.Append(' ');
                        }
                    }
                    else
                    {
                        // Independent channel (phase 0, or no stroke to lock
                        // to): toggle between the two endpoints on the
                        // channel's OWN speed, exactly as before phase was
                        // introduced. The firmware interpolates between the
                        // streamed endpoints (G0/I smoothing).
                        if (watch.ElapsedMilliseconds - channel.LastTimer > channel.Target.Speed)
                        {
                            channel.LastTimer = watch.ElapsedMilliseconds;
                            channel.AtTop = !channel.AtTop;
                            channel.LastTCode = GetTCode(channelKV.Key,
                                (int)(channel.AtTop ? channel.Target.Top : channel.Target.Bottom),
                                (int)channel.Target.Speed);
                        }
                        
                        tcode.Append(channel.LastTCode);
                        
                        if (!_device.ChannelsMap.Last().Equals(channelKV))
                        {
                            tcode.Append(' ');
                        }
                    }
                }
                channel.Unlock();
            }
            
            if (tcode.Length > 0)
            {
                SendTCode(tcode.ToString());
                tcode.Clear();
            }
            
            await Task.Delay(period);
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