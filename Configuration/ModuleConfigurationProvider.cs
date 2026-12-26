using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Voxta.Abstractions.Registration;
using Voxta.Abstractions.Security;
using Voxta.Model.Shared.Forms;
using Voxta.Modules.TCode.Models;

namespace Voxta.Modules.TCode.Configuration;

/// <summary>
/// Builds the TCode module settings page: a list of configurable devices
/// (each with its own connection and channel settings), a default-device
/// picker, and the module-wide behavior settings. Devices are edited as rows in
/// a FormArrayOfObjectsField; the default is chosen from a dropdown built from
/// the saved device names. In chat, /tcode connect &lt;name&gt; switches the
/// active device without leaving the conversation.
/// </summary>
[SuppressMessage("ReSharper", "MemberCanBePrivate.Global", Justification = "Fields are read back by services through ToSettings.")]
public class ModuleConfigurationProvider : ModuleConfigurationProviderBase, IModuleConfigurationProvider
{
    // Field names, kept as constants so services and the form always agree.
    public const string DevicesFieldName = "Devices";
    public const string DefaultDeviceFieldName = "DefaultDevice";
    public const string AutoReplyDelayName = "AutoReplyDelay";
    public const string EnablePatternMemoryName = "EnablePatternMemory";
    public const string EnablePerCharacterPatternsName = "EnablePerCharacterPatterns";
    public const string MaxIntervalName = "MaxInterval";
    public const string MinIntervalName = "MinInterval";

    // Per-device row field names. These are scoped inside each row of the
    // devices array, so they never collide with the top-level fields; they are
    // also reused when reading a legacy single-device configuration during
    // migration.
    public const string DeviceNameFieldName = "Name";
    public const string ConnectionTypeName = "ConnectionType";
    public const string SerialPortName = "SerialPort";
    public const string NetworkAddressName = "NetworkAddress";
    public const string NetworkPortName = "NetworkPort";

    // ---------- Channels ----------

    /// <summary>
    /// The full predefined channel set every device carries: the settings
    /// property name, a display label, whether it takes a min/max range (motion
    /// channels), and whether it is enabled by default. Switch channels (suck,
    /// lube, vibes) only have an on/off.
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

    // ---------- Choices shared by the device row template ----------

    private static FormChoice[] ConnectionTypeChoices() =>
    [
        new FormChoice(nameof(ConnectionType.Serial)),
        new FormChoice(nameof(ConnectionType.UDP)),
        new FormChoice(nameof(ConnectionType.WebSocket)),
    ];

    // ---------- Devices list ----------

    /// <summary>
    /// The fields of ONE device row. Every device in the list is edited with
    /// these. Every device carries the full predefined channel set; the user
    /// enables only the channels their hardware actually has (the runtime
    /// ignores the disabled ones), so each row shows all of them.
    /// </summary>
    private static FormField[] BuildDeviceFieldTemplate()
    {
        var fields = new List<FormField>
        {
            new FormTextField
            {
                Name = DeviceNameFieldName,
                Label = "Device name",
                Text = "A unique name for this device. Used by the in-chat connect command.",
                Help = "A unique name for this device. The in-chat `/tcode connect <name>` command uses it.",
                DefaultValue = "My device",
            },
            new FormChoicesField
            {
                Name = ConnectionTypeName,
                Label = "Connection",
                Text = "How the Voxta server reaches this device.",
                DefaultValue = nameof(ConnectionType.Serial),
                Choices = ConnectionTypeChoices(),
            },
            new FormTextField
            {
                Name = SerialPortName,
                Label = "Serial port",
                Text = "Serial device path, e.g. /dev/ttyUSB0 on Linux or COM3 on Windows.",
                DefaultValue = "/dev/ttyUSB0",
                // A path on the server's disk: only admins may aim it.
                AdminOnly = true,
            },
            new FormTextField
            {
                Name = NetworkAddressName,
                Label = "Network address",
                Text = "Host name or IP address used for UDP and WebSocket connections.",
                DefaultValue = "tcode.local",
            },
            new FormIntField
            {
                Name = NetworkPortName,
                Label = "Network port",
                Text = "UDP or WebSocket port.",
                DefaultValue = 80,
                Min = 1,
                Max = 65535,
            },
        };

        foreach (var (_, prop, label, hasRange, enabledByDefault) in ChannelSpecs)
        {
            var lower = label.ToLowerInvariant();
            var enabledFieldName = prop + "Enabled";

            var enabledField = new FormBooleanField
            {
                Name = enabledFieldName,
                Label = label,
                Text = hasRange
                    ? $"Enable the {lower} channel and set how far it can travel."
                    : $"Enable the {lower} channel.",
                DefaultValue = enabledByDefault,
            };

            // While the switch is on it contributes this capability to the row,
            // which is how the range sliders below know to show themselves.
            if (hasRange)
                enabledField.Capabilities = [new FormCapability { Name = enabledFieldName }];

            fields.Add(enabledField);

            if (hasRange)
            {
                // The sliders only make sense while the channel is enabled, so
                // they are hidden otherwise. The row editor only resets a
                // field's value when its capability's shape (default/min/max)
                // changes, never when the capability merely appears or
                // disappears, so the user's saved min/max survive toggling the
                // channel off and on.
                fields.Add(
                    new FormIntSliderField
                    {
                        Name = prop + "Min",
                        Label = label + " minimum",
                        Text = $"Lowest value the {lower} channel may reach.",
                        DefaultValue = ChannelDefault.TCodeMin,
                        Min = ChannelDefault.TCodeMin,
                        Max = ChannelDefault.TCodeMax,
                    }.HiddenUnless([enabledFieldName])
                );
                fields.Add(
                    new FormIntSliderField
                    {
                        Name = prop + "Max",
                        Label = label + " maximum",
                        Text = $"Highest value the {lower} channel may reach.",
                        DefaultValue = ChannelDefault.TCodeMax,
                        Min = ChannelDefault.TCodeMin,
                        Max = ChannelDefault.TCodeMax,
                    }.HiddenUnless([enabledFieldName])
                );
            }
        }

        return [.. fields];
    }

    /// <summary>
    /// The devices list: one row per device, each edited with
    /// <see cref="BuildDeviceFieldTemplate"/>. Users add, rename, disable and
    /// remove rows; device names must be unique because /tcode connect matches
    /// on them.
    /// </summary>
    public static readonly FormArrayOfObjectsField DevicesField = new()
    {
        Name = DevicesFieldName,
        Label = "Devices",
        Text = "Your TCode devices. Add a row for each device you own.",
        Help = "Your TCode devices. Add a row for each device you own, set its connection, and enable/configure the channels it has. Choose the default above, or switch in chat with `/tcode connect <name>`.",
        FieldTemplate = BuildDeviceFieldTemplate(),
        ButtonLabel = "Add device",
        AllowAddRemove = true,
        AllowRename = true,
        AllowDisable = true,
        UniqueFields = [DeviceNameFieldName],
        DefaultValue = "[]",
    };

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
        Text = "Let the AI remember what you like: motion patterns you enjoy and free-form preference notes.",
        Help = "Let the AI remember what you like: motion patterns you enjoy and free-form preference notes, so they can be recalled in future sessions. Both are stored as entries in your Voxta memory books, so you can view, edit, or delete them like any other memory. Disabled by default: nothing is written unless this is on.",
        DefaultValue = false,
        // While this is on it contributes this capability, which is how the
        // per-character option below knows to show itself.
        Capabilities = [new FormCapability { Name = EnablePatternMemoryName }],
    };

    public static readonly FormBooleanField EnablePerCharacterPatternsField = new FormBooleanField
    {
        Name = EnablePerCharacterPatternsName,
        Label = "Save patterns per character",
        Text = "Keep a separate set of motion patterns for each character.",
        Help = "By default, saved motion patterns are shared across all characters (one book per user), since a pattern is a recipe for how you like to be moved. Turn this on to keep a separate set of patterns for each character instead. Only applies when pattern memory is enabled above.",
        DefaultValue = false,
    }.HiddenUnless([EnablePatternMemoryName]);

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

    // ---------- Mapping ----------

    /// <summary>
    /// Converts the stored form values into the typed settings record.
    /// </summary>
    public static TCodeModuleSettings ToSettings(ISettingsSource settings)
    {
        var devices = ReadDevices(settings);

        // Best-effort migration: if no devices are stored yet, try to build one
        // from the legacy single-device fields so an existing configuration is
        // not lost on upgrade.
        if (devices.Count == 0)
        {
            var legacy = ReadLegacyDevice(settings);
            if (legacy != null)
                devices.Add(legacy);
        }

        // Interval settings are module-wide; mirror them onto each device so the
        // service can keep reading them off the selected device.
        var maxInterval = settings.GetRequired(MaxIntervalField);
        var minInterval = settings.GetRequired(MinIntervalField);
        foreach (var device in devices)
        {
            device.MaxInterval = maxInterval;
            device.MinInterval = minInterval;
        }

        // Resolve the default: the stored name when it still matches a device,
        // else the first device.
        var defaultName = settings.GetRawValue(DefaultDeviceFieldName);
        if (string.IsNullOrWhiteSpace(defaultName) ||
            !devices.Any(d => d.Name.Equals(defaultName, StringComparison.OrdinalIgnoreCase)))
        {
            defaultName = devices.FirstOrDefault()?.Name ?? string.Empty;
        }

        return new TCodeModuleSettings
        {
            Devices = devices,
            DefaultDeviceName = defaultName,
            AutoReplyDelay = settings.GetRequired(AutoReplyDelayField),
            EnablePatternMemory = settings.GetRequired(EnablePatternMemoryField),
            EnablePerCharacterPatterns = settings.GetRequired(EnablePerCharacterPatternsField),
        };
    }

    // ---------- Reading the devices list ----------
    // The array field stores a JSON array of objects mapping each template field
    // name to its value, plus a per-row "enabled" flag. Values are read
    // defensively (case-insensitive keys, string-or-number tolerant) because the
    // exact stored shape is produced by the client.

    private static List<UserDevice> ReadDevices(ISettingsSource settings)
    {
        var result = new List<UserDevice>();
        var raw = settings.GetRawValue(DevicesFieldName);
        if (string.IsNullOrWhiteSpace(raw))
            raw = DevicesField.DefaultValue ?? "[]";

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var row in doc.RootElement.EnumerateArray())
            {
                var device = ParseDeviceRow(row);
                if (device != null)
                    result.Add(device);
            }
        }
        catch (JsonException)
        {
            // Malformed stored value: fall through to the legacy migration.
        }

        return result;
    }

    private static UserDevice? ParseDeviceRow(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object)
            return null;

        // A row the user disabled in the UI is skipped entirely.
        if (GetRowString(row, "enabled") is string enabled &&
            enabled.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new UserDevice
        {
            Name = GetRowString(row, DeviceNameFieldName) ?? "Device",
            ConnectionType = ParseEnum(GetRowString(row, ConnectionTypeName), ConnectionType.Serial),
            SerialPort = GetRowString(row, SerialPortName) ?? "/dev/ttyUSB0",
            NetworkAddress = GetRowString(row, NetworkAddressName) ?? "tcode.local",
            NetworkPort = GetRowInt(row, NetworkPortName) ?? 80,

            StrokeEnabled = GetRowBool(row, "StrokeEnabled") ?? true,
            StrokeMin = GetRowInt(row, "StrokeMin") ?? 0,
            StrokeMax = GetRowInt(row, "StrokeMax") ?? 9999,
            SurgeEnabled = GetRowBool(row, "SurgeEnabled") ?? false,
            SurgeMin = GetRowInt(row, "SurgeMin") ?? 0,
            SurgeMax = GetRowInt(row, "SurgeMax") ?? 9999,
            SwayEnabled = GetRowBool(row, "SwayEnabled") ?? false,
            SwayMin = GetRowInt(row, "SwayMin") ?? 0,
            SwayMax = GetRowInt(row, "SwayMax") ?? 9999,
            TwistEnabled = GetRowBool(row, "TwistEnabled") ?? true,
            TwistMin = GetRowInt(row, "TwistMin") ?? 0,
            TwistMax = GetRowInt(row, "TwistMax") ?? 9999,
            RollEnabled = GetRowBool(row, "RollEnabled") ?? false,
            RollMin = GetRowInt(row, "RollMin") ?? 0,
            RollMax = GetRowInt(row, "RollMax") ?? 9999,
            PitchEnabled = GetRowBool(row, "PitchEnabled") ?? false,
            PitchMin = GetRowInt(row, "PitchMin") ?? 0,
            PitchMax = GetRowInt(row, "PitchMax") ?? 9999,
            SuckEnabled = GetRowBool(row, "SuckEnabled") ?? false,
            LubeEnabled = GetRowBool(row, "LubeEnabled") ?? false,
            Vibe1Enabled = GetRowBool(row, "Vibe1Enabled") ?? false,
            Vibe2Enabled = GetRowBool(row, "Vibe2Enabled") ?? false,
        };
    }

    /// <summary>
    /// Best-effort migration of the legacy single-device configuration (the flat
    /// ConnectionType/channel fields from before the devices list existed).
    /// Returns null when there is nothing to migrate.
    /// </summary>
    private static UserDevice? ReadLegacyDevice(ISettingsSource settings)
    {
        var connection = settings.GetRawValue(ConnectionTypeName);
        var serial = settings.GetRawValue(SerialPortName);
        var networkAddress = settings.GetRawValue(NetworkAddressName);
        var networkPort = settings.GetRawValue(NetworkPortName);

        if (string.IsNullOrWhiteSpace(connection) &&
            string.IsNullOrWhiteSpace(serial) && string.IsNullOrWhiteSpace(networkAddress) &&
            string.IsNullOrWhiteSpace(networkPort))
        {
            return null;
        }

        return new UserDevice
        {
            Name = "Default",
            ConnectionType = ParseEnum(connection, ConnectionType.Serial),
            SerialPort = string.IsNullOrWhiteSpace(serial) ? "/dev/ttyUSB0" : serial,
            NetworkAddress = string.IsNullOrWhiteSpace(networkAddress) ? "tcode.local" : networkAddress,
            NetworkPort = int.TryParse(networkPort, out var port) ? port : 80,

            StrokeEnabled = GetLegacyBool(settings, "StrokeEnabled", true),
            StrokeMin = GetLegacyInt(settings, "StrokeMin", 0),
            StrokeMax = GetLegacyInt(settings, "StrokeMax", 9999),
            SurgeEnabled = GetLegacyBool(settings, "SurgeEnabled", false),
            SurgeMin = GetLegacyInt(settings, "SurgeMin", 0),
            SurgeMax = GetLegacyInt(settings, "SurgeMax", 9999),
            SwayEnabled = GetLegacyBool(settings, "SwayEnabled", false),
            SwayMin = GetLegacyInt(settings, "SwayMin", 0),
            SwayMax = GetLegacyInt(settings, "SwayMax", 9999),
            TwistEnabled = GetLegacyBool(settings, "TwistEnabled", true),
            TwistMin = GetLegacyInt(settings, "TwistMin", 0),
            TwistMax = GetLegacyInt(settings, "TwistMax", 9999),
            RollEnabled = GetLegacyBool(settings, "RollEnabled", false),
            RollMin = GetLegacyInt(settings, "RollMin", 0),
            RollMax = GetLegacyInt(settings, "RollMax", 9999),
            PitchEnabled = GetLegacyBool(settings, "PitchEnabled", false),
            PitchMin = GetLegacyInt(settings, "PitchMin", 0),
            PitchMax = GetLegacyInt(settings, "PitchMax", 9999),
            SuckEnabled = GetLegacyBool(settings, "SuckEnabled", false),
            LubeEnabled = GetLegacyBool(settings, "LubeEnabled", false),
            Vibe1Enabled = GetLegacyBool(settings, "Vibe1Enabled", false),
            Vibe2Enabled = GetLegacyBool(settings, "Vibe2Enabled", false),
        };
    }

    // Row values are read case-insensitively and tolerate string or number JSON
    // kinds, because the exact stored shape is produced by the client.

    private static string? GetRowString(JsonElement row, string key)
    {
        foreach (var property in row.EnumerateObject())
        {
            if (!property.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                continue;

            return property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number => property.Value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => property.Value.GetRawText(),
            };
        }

        return null;
    }

    private static bool? GetRowBool(JsonElement row, string key)
    {
        var value = GetRowString(row, key);
        if (value == null)
            return null;
        return value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1";
    }

    private static int? GetRowInt(JsonElement row, string key)
    {
        var value = GetRowString(row, key);
        return int.TryParse(value, out var parsed) ? parsed : null;
    }

    private static TEnum ParseEnum<TEnum>(string? value, TEnum fallback)
        where TEnum : struct, Enum
    {
        return !string.IsNullOrWhiteSpace(value) && Enum.TryParse<TEnum>(value, true, out var parsed)
            ? parsed
            : fallback;
    }

    // Legacy channel fields are read back as raw strings with explicit defaults.

    private static bool GetLegacyBool(ISettingsSource settings, string name, bool defaultValue)
    {
        var raw = settings.GetRawValue(name);
        return bool.TryParse(raw, out var value) ? value : defaultValue;
    }

    private static int GetLegacyInt(ISettingsSource settings, string name, int defaultValue)
    {
        var raw = settings.GetRawValue(name);
        return int.TryParse(raw, out var value) ? value : defaultValue;
    }

    /// <summary>
    /// Every field affects the long-lived device service, so any change reloads
    /// the module.
    /// </summary>
    public static string[] FieldsRequiringReload =>
    [
        DevicesFieldName,
        DefaultDeviceFieldName,
        AutoReplyDelayField.Name,
        EnablePatternMemoryField.Name,
        EnablePerCharacterPatternsField.Name,
        MaxIntervalField.Name,
        MinIntervalField.Name,
    ];

    // ---------- Form ----------

    public Task<FormField[]> GetModuleConfigurationFieldsAsync(
        IAuthenticationContext auth,
        ISettingsSource settings,
        CancellationToken cancellationToken
    )
    {
        var devices = ReadDevices(settings);

        var fields = new List<FormField>
        {
            FormTitleField.Create("Behavior"),
            AutoReplyDelayField,
            MaxIntervalField,
            MinIntervalField,
            EnablePatternMemoryField,
            EnablePerCharacterPatternsField,
            FormTitleField.Create("Devices", text: "Each row is one TCode device you own. Add a row per device and set its connection and channels. The default device is activated when a chat starts; switch anytime in chat with `/tcode connect <name>`."),
        };

        // The default-device picker only makes sense once at least one device
        // exists (the form rejects a choices field with no options). It is added
        // before the devices list so the active device is chosen before adding rows.
        if (devices.Count > 0)
        {
            fields.Add(new FormChoicesField
            {
                Name = DefaultDeviceFieldName,
                Label = "Default device",
                Text = "The device activated when a chat starts.",
                Help = "The device this module activates when a chat starts. You can still switch mid-chat with `/tcode connect <name>`.",
                Choices = devices.Select(d => new FormChoice(d.Name)).ToArray(),
                DefaultValue = ResolveDefaultName(settings, devices),
            });
        }

        fields.Add(DevicesField);

        FormField[] fieldArray = [.. fields];
        return Task.FromResult(FormBuilder.Build(fieldArray));
    }

    /// <summary>
    /// The default device to preselect in the dropdown: the stored name when it
    /// still matches a configured device, else the first device.
    /// </summary>
    private static string ResolveDefaultName(ISettingsSource settings, List<UserDevice> devices)
    {
        if (devices.Count == 0)
            return string.Empty;

        var stored = settings.GetRawValue(DefaultDeviceFieldName);
        if (!string.IsNullOrWhiteSpace(stored) &&
            devices.Any(d => d.Name.Equals(stored, StringComparison.OrdinalIgnoreCase)))
        {
            return stored;
        }

        return devices[0].Name;
    }
}
