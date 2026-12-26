using Microsoft.Extensions.Logging;
using Voxta.Abstractions.Chats.Sessions;
using Voxta.Abstractions.Registration;
using Voxta.Abstractions.Services;
using Voxta.Abstractions.Services.ChatAugmentations;
using Voxta.Abstractions.Services.TextGen;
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

                // Create the augmentation instance when activated. Which path
                // is created depends on the chat's text-generation service:
                // native tool calling when the model supports it, the
                // action-inference fallback otherwise. The two invocation modes
                // are mutually exclusive by design, so exactly one instance is
                // created per chat and they never run together.
                ActivateAsync = (session, _) =>
                {
                    IChatAugmentationServiceInstanceBase instance;

                    if (SupportsToolCalling(session, logger))
                    {
                        logger.LogInformation(
                            "Activating TCode tool-calling augmentation for session {SessionId}",
                            session.SessionId
                        );
                        instance = new TCodeChatAugmentationInstance(
                            session,
                            tCodeService,
                            patternMemory,
                            preferenceMemory,
                            loggerFactory.CreateLogger<TCodeChatAugmentationInstance>()
                        );
                    }
                    else
                    {
                        logger.LogInformation(
                            "Activating TCode action-inference fallback for session {SessionId} (model does not support tool calling)",
                            session.SessionId
                        );
                        instance = new TCodeActionInferenceAugmentation(
                            session,
                            tCodeService,
                            loggerFactory.CreateLogger<TCodeActionInferenceAugmentation>()
                        );
                    }

                    return Task.FromResult<IChatAugmentationServiceInstanceBase?>(instance);
                },
            },
        ]);
    }

    /// <summary>
    /// Decide whether this chat's text-generation service can do native tool
    /// calling. This is the same capability the model interface's tool-calling
    /// toggle controls: on means the tool path, off means the action-inference
    /// fallback. If the service cannot be inspected for any reason, default to
    /// the tool path (the modern default) so behaviour is unchanged from before
    /// the fallback existed.
    /// </summary>
    private static bool SupportsToolCalling(
        IChatSessionChatAugmentationApi session,
        ILogger logger
    )
    {
        try
        {
            var textGen = session.GetService<ITextGenService>();
            return textGen?.SupportsToolCalling ?? true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not determine tool-calling support for session {SessionId}; defaulting to the tool path.",
                session.SessionId
            );
            return true;
        }
    }
}