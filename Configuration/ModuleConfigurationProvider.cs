using System.Diagnostics.CodeAnalysis;
using Voxta.Abstractions.Registration;
using Voxta.Abstractions.Security;
using Voxta.Model.Shared.Forms;
using Voxta.Modules.TCode.Models;

namespace Voxta.Modules.TCode.Configuration;

/// <summary>
/// Builds the TCode module settings page: device selection, connection settings,
/// and per-channel controls generated from the selected device type.
/// </summary>
[SuppressMessage("ReSharper", "MemberCanBePrivate.Global", Justification = "Fields are read back by services through ToSettings.")]
public class ModuleConfigurationProvider : ModuleConfigurationProviderBase, IModuleConfigurationProvider
{
    // Field names, kept as constants so services and the form always agree.
    public const string DeviceTypeName = "DeviceType";
    public const string ConnectionTypeName = "ConnectionType";
    public const string SerialPortName = "SerialPort";
    public const string NetworkAddressName = "NetworkAddress";
    public const string NetworkPortName = "NetworkPort";
    public const string AutoReplyDelayName = "AutoReplyDelay";
    public const string EnablePatternMemoryName = "EnablePatternMemory";
    public const string MaxIntervalName = "MaxInterval";
    public const string MinIntervalName = "MinInterval";

    // ---------- Channels ----------

    /// <summary>
    /// Every channel any device type can have: the settings property name, a display
    /// label, whether it takes a min/max range (motion channels), and whether it is
    /// enabled by default. Switch channels (suck, lube, vibes) only have an on/off.
    /// </summary>
    private static readonly (ChannelID Id, string Prop, string Label, bool HasRange, bool EnabledByDefault)[] ChannelSpecs =
    [
        (ChannelID.Stroke,    "Stroke", "Stroke",     true,  true),
        (ChannelID.Surge,     "Surge",  "Surge",      true,  false),
        (ChannelID.Sway,      "Sway",   "Sway",       true,  false),
        (ChannelID.Twist,     "Twist",  "Twist",      true,  true),
        (ChannelID.Roll,      "Roll",   "Roll",       true,  false),
        (ChannelID.Pitch,     "Pitch",  "Pitch",      true,  false),
        (ChannelID.SuckLevel, "Suck",   "Suction",    false, false),
        (ChannelID.Lube,      "Lube",   "Lube",       false, false),
        (ChannelID.Vibe1,     "Vibe1",  "Vibrator 1", false, false),
        (ChannelID.Vibe2,     "Vibe2",  "Vibrator 2", false, false),
    ];

    /// <summary>
    /// Capability names are namespaced so they never collide with other modules'
    /// forms. A device choice grants one capability per channel the device
    /// physically has; every channel field requires its own capability, so the
    /// client shows or hides the channel's controls live as the device selection
    /// changes - no save and reopen needed.
    /// </summary>
    private static string CapabilityFor(string prop) => "tcode." + prop.ToLowerInvariant();

    /// <summary>ChannelID to settings property name, for mapping a device's channels to capabilities.</summary>
    private static readonly Dictionary<ChannelID, string> ChannelPropById =
        ChannelSpecs.ToDictionary(spec => spec.Id, spec => spec.Prop);

    /// <summary>The capabilities a device type grants: one per channel it physically has.</summary>
    private static FormCapability[] CapabilitiesFor(DeviceType type) =>
        new Device(type).ChannelsMap.Keys
            .Where(ChannelPropById.ContainsKey)
            .Select(id => new FormCapability { Name = CapabilityFor(ChannelPropById[id]) })
            .ToArray();

    /// <summary>
    /// All channel fields (the union across device types), keyed by field name.
    /// The form always contains every one of them; the client hides the channels
    /// the selected device does not have via their capability requirements.
    /// </summary>
    private static readonly Dictionary<string, FormField> ChannelFields = BuildChannelFields();

    private static Dictionary<string, FormField> BuildChannelFields()
    {
        var fields = new Dictionary<string, FormField>();

        foreach (var (id, prop, label, hasRange, enabledByDefault) in ChannelSpecs)
        {
            var enabledName = prop + "Enabled";
            var lower = label.ToLowerInvariant();
            // Hidden unless the selected device physically has this channel.
            var capability = new[] { CapabilityFor(prop) };

            var enabled = new FormBooleanField
            {
                Name = enabledName,
                Label = label,
                Text = hasRange
                    ? $"Enable the {lower} channel and set how far it can travel."
                    : $"Enable the {lower} channel.",
                DefaultValue = enabledByDefault,
            }.HiddenUnless(capability);

            if (hasRange)
            {
                // Grey the range sliders out while the channel is off.
                enabled.EnablesFieldsOnActive = [prop + "Min", prop + "Max"];

                fields[prop + "Min"] = new FormIntSliderField()
                {
                    Name = prop + "Min",
                    Label = label + " minimum",
                    Text = $"Lowest value the {lower} channel may reach.",
                    DefaultValue = ChannelDefault.TCodeMin,
                    Min = ChannelDefault.TCodeMin,
                    Max = ChannelDefault.TCodeMax,
                }.HiddenUnless(capability);

                fields[prop + "Max"] = new FormIntSliderField()
                {
                    Name = prop + "Max",
                    Label = label + " maximum",
                    Text = $"Highest value the {lower} channel may reach.",
                    DefaultValue = ChannelDefault.TCodeMax,
                    Min = ChannelDefault.TCodeMin,
                    Max = ChannelDefault.TCodeMax,
                }.HiddenUnless(capability);
            }

            fields[enabledName] = enabled;
        }

        return fields;
    }

    // ---------- Behavior ----------

    public static readonly FormIntField AutoReplyDelayField = new()
    {
        Name = AutoReplyDelayName,
        Label = "Auto-reply delay (ms)",
        Text = "Reply in chat when the user says nothing for this long. -1 disables it.",
        DefaultValue = -1,
        Min = -1,
        Max = 3_600_000,
    };

    public static readonly FormBooleanField EnablePatternMemoryField = new()
    {
        Name = EnablePatternMemoryName,
        Label = "Remember patterns & preferences",
        Text = "Let the AI remember what you like: motion patterns you enjoy (saved per character) and free-form preference notes (saved per user, shared across all characters), so they can be recalled in future sessions. Both are stored as entries in your Voxta memory books, so you can view, edit, or delete them like any other memory. Disabled by default: nothing is written unless this is on.",
        DefaultValue = false,
    };

    public static readonly FormIntField MaxIntervalField = new()
    {
        Name = MaxIntervalName,
        Label = "Slowest interval (ms)",
        Text = " milliseconds between device steps at speed 0. Higher is slower.",
        DefaultValue = 1000,
        Min = 1,
        Max = 10_000,
    };

    public static readonly FormIntField MinIntervalField = new()
    {
        Name = MinIntervalName,
        Label = "Fastest interval (ms)",
        Text = "Milliseconds between device steps at speed 100. Lower is faster.",
        DefaultValue = 100,
        Min = 1,
        Max = 10_000,
    };

    // ---------- Device ----------

    public static readonly FormChoicesField DeviceTypeField = new()
    {
        Name = DeviceTypeName,
        Label = "Device",
        Text = "The TCode device model to control.",
        DefaultValue = nameof(DeviceType.SSR2),
        // Each choice grants the capabilities of the channels its device has,
        // so the channel fields below appear live when it is picked.
        Choices =
        [
            new FormChoice(nameof(DeviceType.SSR1)) { Capabilities = CapabilitiesFor(DeviceType.SSR1) },
            new FormChoice(nameof(DeviceType.SSR2)) { Capabilities = CapabilitiesFor(DeviceType.SSR2) },
            new FormChoice(nameof(DeviceType.OSR2)) { Capabilities = CapabilitiesFor(DeviceType.OSR2) },
            new FormChoice(nameof(DeviceType.OSR6)) { Capabilities = CapabilitiesFor(DeviceType.OSR6) },
            new FormChoice(nameof(DeviceType.TVIBE)) { Capabilities = CapabilitiesFor(DeviceType.TVIBE) },
        ],
    };

    public static readonly FormChoicesField ConnectionTypeField = new()
    {
        Name = ConnectionTypeName,
        Label = "Connection",
        Text = "How the Voxta server reaches the device.",
        DefaultValue = nameof(ConnectionType.Serial),
        Choices =
        [
            new FormChoice(nameof(ConnectionType.Serial)),
            new FormChoice(nameof(ConnectionType.UDP)),
            new FormChoice(nameof(ConnectionType.WebSocket)),
        ],
        // SerialPort greys out while a network connection is picked;
        // the network fields grey out while Serial is picked.
        InactiveValue = nameof(ConnectionType.Serial),
        EnablesFieldsOnActive = [NetworkAddressName, NetworkPortName],
        DisablesFieldsOnActive = [SerialPortName],
    };

    public static readonly FormTextField SerialPortField = new()
    {
        Name = SerialPortName,
        Label = "Serial port",
        Text = "Serial device path, e.g. /dev/ttyUSB0 on Linux or COM3 on Windows.",
        DefaultValue = "/dev/ttyUSB0",
        // A path on the server's disk: only admins may aim it.
        AdminOnly = true,
    };

    public static readonly FormTextField NetworkAddressField = new()
    {
        Name = NetworkAddressName,
        Label = "Network address",
        Text = "Host name or IP address used for UDP and WebSocket connections.",
        DefaultValue = "tcode.local",
    };

    public static readonly FormIntField NetworkPortField = new()
    {
        Name = NetworkPortName,
        Label = "Network port",
        Text = "UDP or WebSocket port.",
        DefaultValue = 80,
        Min = 1,
        Max = 65535,
    };

    // ---------- Mapping ----------

    /// <summary>
    /// Converts the stored form values into the typed settings record.
    /// </summary>
    public static TCodeModuleSettings ToSettings(ISettingsSource settings)
    {
        var device = new UserDevice
        {
            Name = "Default",
            DeviceType = Enum.Parse<DeviceType>(settings.GetRequired(DeviceTypeField)),
            ConnectionType = Enum.Parse<ConnectionType>(settings.GetRequired(ConnectionTypeField)),
            SerialPort = settings.GetRequired(SerialPortField),
            NetworkAddress = settings.GetOptional(NetworkAddressField) ?? "tcode.local",
            NetworkPort = settings.GetRequired(NetworkPortField),

            StrokeEnabled = GetChannelBool(settings, "StrokeEnabled", true),
            StrokeMin = GetChannelInt(settings, "StrokeMin", 0),
            StrokeMax = GetChannelInt(settings, "StrokeMax", 9999),
            SurgeEnabled = GetChannelBool(settings, "SurgeEnabled", false),
            SurgeMin = GetChannelInt(settings, "SurgeMin", 0),
            SurgeMax = GetChannelInt(settings, "SurgeMax", 9999),
            SwayEnabled = GetChannelBool(settings, "SwayEnabled", false),
            SwayMin = GetChannelInt(settings, "SwayMin", 0),
            SwayMax = GetChannelInt(settings, "SwayMax", 9999),
            TwistEnabled = GetChannelBool(settings, "TwistEnabled", true),
            TwistMin = GetChannelInt(settings, "TwistMin", 0),
            TwistMax = GetChannelInt(settings, "TwistMax", 9999),
            RollEnabled = GetChannelBool(settings, "RollEnabled", false),
            RollMin = GetChannelInt(settings, "RollMin", 0),
            RollMax = GetChannelInt(settings, "RollMax", 9999),
            PitchEnabled = GetChannelBool(settings, "PitchEnabled", false),
            PitchMin = GetChannelInt(settings, "PitchMin", 0),
            PitchMax = GetChannelInt(settings, "PitchMax", 9999),
            SuckEnabled = GetChannelBool(settings, "SuckEnabled", false),
            LubeEnabled = GetChannelBool(settings, "LubeEnabled", false),
            Vibe1Enabled = GetChannelBool(settings, "Vibe1Enabled", false),
            Vibe2Enabled = GetChannelBool(settings, "Vibe2Enabled", false),

            MaxInterval = settings.GetRequired(MaxIntervalField),
            MinInterval = settings.GetRequired(MinIntervalField),
        };

        return new TCodeModuleSettings
        {
            Device = device,
            AutoReplyDelay = settings.GetRequired(AutoReplyDelayField),
            EnablePatternMemory = settings.GetRequired(EnablePatternMemoryField),
        };
    }

    // Channel fields are generated dynamically, so they are read back as raw
    // strings with explicit defaults instead of through the typed GetRequired
    // overloads (which dispatch on the field's static type).

    private static bool GetChannelBool(ISettingsSource settings, string name, bool defaultValue)
    {
        var raw = settings.GetRawValue(name);
        return bool.TryParse(raw, out var value) ? value : defaultValue;
    }

    private static int GetChannelInt(ISettingsSource settings, string name, int defaultValue)
    {
        var raw = settings.GetRawValue(name);
        return int.TryParse(raw, out var value) ? value : defaultValue;
    }

    /// <summary>
    /// Every field affects the long-lived device service, so any change reloads the module.
    /// </summary>
    public static string[] FieldsRequiringReload =>
    [
        DeviceTypeField.Name,
        ConnectionTypeField.Name,
        SerialPortField.Name,
        NetworkAddressField.Name,
        NetworkPortField.Name,
        AutoReplyDelayField.Name,
        EnablePatternMemoryField.Name,
        MaxIntervalField.Name,
        MinIntervalField.Name,
        .. ChannelFields.Keys,
    ];

    // ---------- Form ----------

    public Task<FormField[]> GetModuleConfigurationFieldsAsync(
        IAuthenticationContext auth,
        ISettingsSource settings,
        CancellationToken cancellationToken
    )
    {
        // Every channel field is always in the form; the client hides the ones the
        // selected device does not have (capability requirements), so switching the
        // Device dropdown updates the channels live without saving.
        var channelFields = new List<FormField>();
        foreach (var (_, prop, _, hasRange, _) in ChannelSpecs)
        {
            channelFields.Add(ChannelFields[prop + "Enabled"]);
            if (hasRange)
            {
                channelFields.Add(ChannelFields[prop + "Min"]);
                channelFields.Add(ChannelFields[prop + "Max"]);
            }
        }

        FormField[] fields =
        [
            FormTitleField.Create("TCode Device", text: "The physical device the TCode augmentation controls."),
            DeviceTypeField,
            ConnectionTypeField,
            SerialPortField,
            NetworkAddressField,
            NetworkPortField,
            FormTitleField.Create("Channels", text: "Only the channels of the selected device are shown. Range sliders set the physical limits each channel may travel."),
            .. channelFields,
            FormTitleField.Create("Behavior"),
            AutoReplyDelayField,
            MaxIntervalField,
            MinIntervalField,
            EnablePatternMemoryField,
        ];

        return Task.FromResult(FormBuilder.Build(fields));
    }
}