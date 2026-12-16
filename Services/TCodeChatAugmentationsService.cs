using Microsoft.Extensions.Logging;
using Voxta.Abstractions.Registration;
using Voxta.Abstractions.Services;
using Voxta.Abstractions.Services.ChatAugmentations;
using Voxta.Model.Shared;
using Voxta.Modules.TCode.ChatAugmentations;
using Voxta.Modules.TCode.Configuration;
using Voxta.Modules.TCode.Services;

namespace Voxta.Modules.TCode.Services;

/// <summary>
/// Chat augmentation service for TCode device control
/// </summary>
public class TCodeChatAugmentationsService(
    ILogger<TCodeChatAugmentationsService> logger,
    ILoggerFactory loggerFactory,
    TCodeService tCodeService,
    PatternMemoryStore patternMemory,
    PreferenceMemoryStore preferenceMemory
) : ServiceBase(logger), IToolsChatAugmentationsService
{
    /// <summary>
    /// Bind the device service to the module settings once, with the settings available.
    /// </summary>
    protected override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await base.InitializeAsync(cancellationToken);

        var settings = ModuleConfigurationProvider.ToSettings(ModuleConfiguration);
        tCodeService.Initialize(settings);
    }

    /// <summary>
    /// Plan which augmentations to enable for a chat
    /// </summary>
    public Task<AugmentationPlanItem[]> PlanAsync(
        IChatAugmentationPlanContext context,
        CancellationToken cancellationToken
    )
    {
        var augmentation = TCodeConstants.Augmentations
            .FirstOrDefault(a => a.Key == TCodeConstants.AugmentationKey);

        return Task.FromResult<AugmentationPlanItem[]>([
            new AugmentationPlanItem
            {
                Key = TCodeConstants.AugmentationKey,
                Label = augmentation?.Label ?? "TCode Device Control",
                Description = augmentation?.Description ?? "Controls TCode devices",

                // Declare the tools this augmentation provides
                Tools =
                [
                    new AugmentationToolDeclaration(TCodeConstants.StrokeToolName, TCodeConstants.ContextKey),
                    new AugmentationToolDeclaration(TCodeConstants.StopToolName, TCodeConstants.ContextKey),
                    new AugmentationToolDeclaration(TCodeConstants.ConnectToolName, TCodeConstants.ContextKey),
                    new AugmentationToolDeclaration(TCodeConstants.DisconnectToolName, TCodeConstants.ContextKey),
                    new AugmentationToolDeclaration(TCodeConstants.StoryToolName, TCodeConstants.ContextKey),
                    // Pattern tools only exist when the user enabled pattern memory.
                    ..(tCodeService.PatternMemoryEnabled
                        ? new AugmentationToolDeclaration[]
                        {
                            new(TCodeConstants.SavePatternToolName, TCodeConstants.ContextKey),
                            new(TCodeConstants.DeletePatternToolName, TCodeConstants.ContextKey),
                            new(TCodeConstants.SavePreferenceToolName, TCodeConstants.ContextKey),
                            new(TCodeConstants.DeletePreferenceToolName, TCodeConstants.ContextKey),
                        }
                        : []),
                ],

                // OptIn: user must explicitly enable this augmentation
                Activation = AugmentationActivation.OptIn,

                // Suggest for assistant chats
                Suggested = context.ChatStyle == ChatStyles.Assistant,

                // Don't include in catch-all (user must explicitly enable)
                IncludeInCatchAll = false,

                // Create the augmentation instance when activated
                ActivateAsync = (session, _) =>
                {
                    logger.LogInformation("Activating TCode augmentation for session {SessionId}", session.SessionId);
                    
                    return Task.FromResult<IChatAugmentationServiceInstanceBase?>(
                        new TCodeChatAugmentationInstance(
                            session,
                            tCodeService,
                            patternMemory,
                            preferenceMemory,
                            loggerFactory.CreateLogger<TCodeChatAugmentationInstance>()
                        )
                    );
                },
            },
        ]);
    }
}