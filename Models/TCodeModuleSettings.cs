using System.ComponentModel.DataAnnotations;

namespace Voxta.Modules.TCode.Models;

/// <summary>
/// Module configuration settings for TCode devices.
/// Flat, single-device configuration rendered by the module settings form.
/// </summary>
public class TCodeModuleSettings
{
    /// <summary>
    /// The configured device: type, connection and per-channel settings.
    /// </summary>
    public UserDevice Device { get; set; } = new()
    {
        Name = "Default",
        DeviceType = DeviceType.OSR2,
        ConnectionType = ConnectionType.Serial,
        SerialPort = "/dev/ttyUSB0",
        NetworkAddress = "tcode.local",
        NetworkPort = 8000,
        StrokeEnabled = true,
        StrokeMin = 0,
        StrokeMax = 9999,
        TwistEnabled = true,
    };

    /// <summary>
    /// Auto-reply delay in milliseconds (-1 to disable)
    /// </summary>
    public int AutoReplyDelay { get; set; } = -1;

    /// <summary>
    /// When true, the AI may save motion patterns the user likes (per character)
    /// so they can be recalled in future sessions. Disabled by default: some
    /// users don't want anything stored on disk.
    /// </summary>
    public bool EnablePatternMemory { get; set; }
}

/// <summary>
/// Configuration for a single TCode device
/// </summary>
public class UserDevice
{
    [Required]
    public string Name { get; set; } = string.Empty;

    [Required]
    public ConnectionType ConnectionType { get; set; }

    [Required]
    public string SerialPort { get; set; } = string.Empty;

    [Required]
    public string NetworkAddress { get; set; } = string.Empty;

    [Required]
    public int NetworkPort { get; set; }

    [Required]
    public DeviceType DeviceType { get; set; }

    // Stroke settings
    [Required]
    public bool StrokeEnabled { get; set; } = true;
    [Required]
    public int StrokeMin { get; set; } = 0;
    [Required]
    public int StrokeMax { get; set; } = 9999;

    // Surge settings
    [Required]
    public bool SurgeEnabled { get; set; }
    [Required]
    public int SurgeMin { get; set; } = 0;
    [Required]
    public int SurgeMax { get; set; } = 9999;

    // Sway settings
    [Required]
    public bool SwayEnabled { get; set; }
    [Required]
    public int SwayMin { get; set; } = 0;
    [Required]
    public int SwayMax { get; set; } = 9999;

    // Twist settings
    [Required]
    public bool TwistEnabled { get; set; }
    [Required]
    public int TwistMin { get; set; } = 0;
    [Required]
    public int TwistMax { get; set; } = 9999;

    // Roll settings
    [Required]
    public bool RollEnabled { get; set; }
    [Required]
    public int RollMin { get; set; } = 0;
    [Required]
    public int RollMax { get; set; } = 9999;

    // Pitch settings
    [Required]
    public bool PitchEnabled { get; set; }
    [Required]
    public int PitchMin { get; set; } = 0;
    [Required]
    public int PitchMax { get; set; } = 9999;

    // Suck settings
    [Required]
    public bool SuckEnabled { get; set; }

    // Lube settings
    [Required]
    public bool LubeEnabled { get; set; }

    // Vibe settings
    [Required]
    public bool Vibe1Enabled { get; set; }
    [Required]
    public bool Vibe2Enabled { get; set; }

    // Timing settings
    [Required]
    public int MaxInterval { get; set; } = 1000;
    [Required]
    public int MinInterval { get; set; } = 100;
}