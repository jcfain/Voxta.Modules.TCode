using System.Diagnostics.CodeAnalysis;
using Voxta.Abstractions.Registration;
using Voxta.Abstractions.Security;
using Voxta.Model.Shared.Forms;
using Voxta.Modules.TCode.Models;

namespace Voxta.Modules.TCode.Configuration;

/// <summary>
/// Provides configuration for the TCode module
/// </summary>
[SuppressMessage("ReSharper", "MemberCanBePrivate.Global", Justification = "Normalize fields visibility for consistency")]
public class ModuleConfigurationProvider : ModuleConfigurationProviderBase, IModuleConfigurationProvider
{
    /// <summary>
    /// Fields that require a module reload when changed
    /// </summary>
    public static string[] FieldsRequiringReload => 
    [
        nameof(TCodeModuleSettings.SelectedDevice),
        nameof(TCodeModuleSettings.Devices)
    ];

    public static readonly FormTextField SelectedDevice = new()
    {
        Name = nameof(TCodeModuleSettings.SelectedDevice),
        Label = "Selected Device",
        Text = "The name of the TCode device to use",
        DefaultValue = "Default Device",
    };

    public static readonly FormTextField Devices = new()
    {
        Name = nameof(TCodeModuleSettings.Devices),
        Label = "Devices Configuration",
        Text = "JSON array of device configurations",
        DefaultValue = "[]",
    };

    public static readonly FormIntegerField AutoReplyDelay = new()
    {
        Name = nameof(TCodeModuleSettings.AutoReplyDelay),
        Label = "Auto-Reply Delay (ms)",
        Text = "Delay in milliseconds before auto-reply (-1 to disable)",
        DefaultValue = -1,
    };

    /// <summary>
    /// Get the configuration fields for this module
    /// </summary>
    public Task<FormField[]> GetModuleConfigurationFieldsAsync(
        IAuthenticationContext auth,
        ISettingsSource settings,
        CancellationToken cancellationToken
    )
    {
        var fields = FormBuilder.Build(
            FormTitleField.Create("TCode Device Configuration"),
            SelectedDevice,
            Devices,
            AutoReplyDelay
        );
        return Task.FromResult(fields);
    }
}