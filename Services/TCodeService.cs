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
    private readonly Device _device;
    private TCodeModuleSettings _settings;
    private UserDevice _selectedDevice;
    private Task? _updateTCodeTask;
    private bool _isInitialized;

    public TCodeService(ILogger<TCodeService> logger)
    {
        _logger = logger;
        _connectionHandler = new ConnectionHandler(logger);
        
        // Initialize with default settings
        _settings = new TCodeModuleSettings();
        _selectedDevice = new UserDevice
        {
            Name = "Default",
            DeviceType = DeviceType.SSR2,
            ConnectionType = ConnectionType.Serial,
            SerialPort = "/dev/ttyUSB0",
            StrokeMin = 0,
            StrokeMax = 9999,
            StrokeEnabled = true
        };
        
        _device = new Device(_selectedDevice.DeviceType);
        _connectionHandler.ConnectedStateChange += OnConnectionChange;
    }

    /// <summary>
    /// Initialize the service with settings
    /// </summary>
    public void Initialize(TCodeModuleSettings settings)
    {
        _settings = settings;
        
        var selected = GetUserDevice(settings.SelectedDevice);
        if (selected == null)
        {
            _logger.LogError("No device found with name '{DeviceName}'", settings.SelectedDevice);
            return;
        }
        
        _selectedDevice = selected;
        InitSettings(_device, _selectedDevice);
        _connectionHandler.Init(_selectedDevice.ConnectionType);
        _isInitialized = true;
        
        // Start the update loop
        _updateTCodeTask = UpdateTCode();
        
        _logger.LogInformation("TCode service initialized with device: {DeviceName}", _selectedDevice.Name);
    }

    /// <summary>
    /// Connect to the configured device
    /// </summary>
    public async Task Connect()
    {
        if (_selectedDevice.ConnectionType == ConnectionType.Serial && !_connectionHandler.IsConnected(ConnectionType.Serial))
        {
            await _connectionHandler.Connect(_selectedDevice.ConnectionType, _selectedDevice.SerialPort);
        }
        else if (_selectedDevice.ConnectionType == ConnectionType.UDP || _selectedDevice.ConnectionType == ConnectionType.WebSocket)
        {
            await _connectionHandler.Connect(_selectedDevice.ConnectionType, _selectedDevice.NetworkAddress, _selectedDevice.NetworkPort);
        }
        await Task.Delay(10);
    }

    /// <summary>
    /// Disconnect from the device
    /// </summary>
    public async Task Disconnect()
    {
        await _connectionHandler.Disconnect();
    }

    /// <summary>
    /// Change the active device connection
    /// </summary>
    public async Task ChangeConnection(string name)
    {
        bool isConnected = _connectionHandler.IsConnected();
        if (_selectedDevice.Name == name && isConnected)
            return;
            
        if (isConnected)
            await Disconnect();
            
        var selectedDevice = GetUserDevice(name);
        if (selectedDevice == null)
        {
            _logger.LogError("Device not found: {DeviceName}", name);
            return;
        }
        
        _selectedDevice = selectedDevice;
        InitSettings(_device, _selectedDevice);
        await Connect();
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
                _connectionHandler.SendTCode(GetTCode(channelKV.Key, MathExtension.Map(switchPosition, 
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
    /// Get the currently selected device
    /// </summary>
    public UserDevice GetSelectedDevice() => _selectedDevice;

    /// <summary>
    /// Get all configured devices
    /// </summary>
    public List<UserDevice> GetDevices() => _settings.Devices;

    private void OnConnectionChange(object? sender, ConnectionEventArgs e)
    {
        _logger.LogInformation("Connection for {Type} changed to: {State}", e.Type, e.State);
    }

    private UserDevice? GetUserDevice(string name)
    {
        if (_settings.Devices.Count == 0)
        {
            _logger.LogError("No devices configured");
            return null;
        }
        
        return _settings.Devices.FirstOrDefault(d => d.Name == name);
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
        
        while (true)
        {
            if (!_connectionHandler.IsConnected())
            {
                await Task.Delay(1000);
                continue;
            }
            
            foreach (var channelKV in _device.ChannelsMap)
            {
                var channel = channelKV.Value;
                if (!channel.Enabled)
                    continue;
                    
                channel.Lock();
                if (channel.Target.Speed > 0 && watch.ElapsedMilliseconds - channel.LastTimer > channel.Target.Speed)
                {
                    channel.LastTimer = watch.ElapsedMilliseconds;
                    channel.LastTCode = GetTCode(channelKV.Key, 
                        (int)(channel.AtTop ? channel.Target.Top : channel.Target.Bottom), 
                        (int)channel.Target.Speed);
                    tcode.Append(channel.LastTCode);
                    channel.AtTop = !channel.AtTop;
                    
                    if (!_device.ChannelsMap.Last().Equals(channelKV))
                    {
                        tcode.Append(' ');
                    }
                }
                channel.Unlock();
            }
            
            if (tcode.Length > 0)
            {
                _connectionHandler.SendTCode(tcode.ToString());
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