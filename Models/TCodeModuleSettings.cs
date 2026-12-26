using System.ComponentModel.DataAnnotations;

namespace Voxta.Modules.TCode.Models;

/// <summary>
/// Module configuration settings for TCode devices.
/// Holds the list of configured devices (each edited as a row in the module
/// settings' devices list) plus which one is the default. The runtime activates
/// one device at a time; /tcode connect &lt;name&gt; in chat switches between them.
/// </summary>
public class TCodeModuleSettings
{
    /// <summary>
    /// The configured devices. Each entry is one physical TCode device the user
    /// owns. The runtime activates one of them at a time (see
    /// <see cref="GetActiveDevice"/>).
    /// </summary>
    public List<UserDevice> Devices { get; set; } = [];

    /// <summary>
    /// The name of the device activated by default when a chat starts. When it
    /// is empty or matches no device, the first configured device is used.
    /// </summary>
    public string DefaultDeviceName { get; set; } = string.Empty;

    /// <summary>
    /// The device the runtime should activate: the one named by
    /// <see cref="DefaultDeviceName"/>, else the first configured device, else a
    /// sensible built-in default (so the service never holds a null device even
    /// before the user has configured anything).
    /// </summary>
    public UserDevice GetActiveDevice() =>
        Devices.FirstOrDefault(d => d.Name.Equals(DefaultDeviceName, StringComparison.OrdinalIgnoreCase))
        ?? Devices.FirstOrDefault()
        ?? UserDevice.CreateDefault();

    /// <summary>
    /// Auto-reply delay in milliseconds (-1 to disable)
    /// </summary>
    public int AutoReplyDelay { get; set; } = -1;

    /// <summary>
    /// When true, the AI may save motion patterns the user likes and free-form
    /// preference notes, so they can be recalled in future sessions. Patterns are
    /// stored per user by default, or per character when
    /// <see cref="EnablePerCharacterPatterns"/> is on. Disabled by default: some
    /// users don't want anything stored on disk.
    /// </summary>
    public bool EnablePatternMemory { get; set; }

    /// <summary>
    /// When true, saved motion patterns are stored per character (one memory
    /// book per character). When false (the default), patterns are stored per
    /// user in a single book shared across all characters — a pattern is a
    /// recipe for how the user likes to be moved, so it travels with them.
    /// Only meaningful when <see cref="EnablePatternMemory"/> is on.
    /// </summary>
    public bool EnablePerCharacterPatterns { get; set; }
}

/// <summary>
/// Configuration for a single TCode device
/// </summary>
public class UserDevice
{
    /// <summary>
    /// A sensible built-in device used as a fallback when nothing is configured
    /// yet, so the service always has a valid device to build from.
    /// </summary>
    public static UserDevice CreateDefault() => new()
    {
        Name = "Default",
        ConnectionType = ConnectionType.Serial,
        SerialPort = "/dev/ttyUSB0",
        NetworkAddress = "tcode.local",
        NetworkPort = 80,
        StrokeEnabled = true,
        StrokeMin = 0,
        StrokeMax = 9999,
        TwistEnabled = true,
        MaxInterval = 1000,
        MinInterval = 100,
    };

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