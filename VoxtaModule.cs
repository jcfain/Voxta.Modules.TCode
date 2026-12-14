using Microsoft.Extensions.DependencyInjection;
using Voxta.Abstractions.Modules;
using Voxta.Abstractions.Registration;
using Voxta.Modules.TCode.Configuration;
using Voxta.Modules.TCode.Services;

namespace Voxta.Modules.TCode;

/// <summary>
/// Voxta module for controlling TCode devices
/// </summary>
public class VoxtaModule : IVoxtaModule
{
    /// <summary>
    /// The unique identifier of this module
    /// </summary>
    public const string ServiceName = TCodeConstants.ServiceName;

    /// <summary>
    /// Configure dependency injection and module features
    /// </summary>
    public void Configure(IVoxtaModuleBuilder builder)
    {
        builder.Register(new ModuleDefinition
        {
            ServiceName = ServiceName,
            Label = "TCode Device Control",
            Version = ModuleInfo.Version,
            Flags = [ModuleFlag.Experimental, ModuleFlag.SupportsExplicitContent],
            InstallableBy = ModuleInstallableBy.Anyone,
            Supports = new()
            {
                ChatAugmentations = new(ServiceDefinitionCategoryScore.Medium),
            },
            Pricing = ServiceDefinitionPricing.Free,
            Hosting = ServiceDefinitionHosting.Builtin,
            Notes = "Controls TCode compatible devices for physical interaction via Serial, UDP, or WebSocket connections.",
            HelpLink = "https://github.com/your-repo/voxta-modules-tcode",
            Augmentations = TCodeConstants.Augmentations,
            ModuleConfigurationProviderType = typeof(ModuleConfigurationProvider),
            ModuleConfigurationFieldsRequiringReload = ModuleConfigurationProvider.FieldsRequiringReload,
        });

        // Register the TCode service
        builder.Services.AddSingleton<TCodeService>();
        
        // Add chat augmentations service for tool calling
        builder.AddChatAugmentationsService<TCodeChatAugmentationsService>(ServiceName);
    }
}