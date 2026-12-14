using Microsoft.Extensions.Logging;
using Voxta.Abstractions.Registration;
using Voxta.Abstractions.Services;
using Voxta.Abstractions.Services.ChatAugmentations;
using Voxta.Model.Shared;
using Voxta.Modules.TCode.ChatAugmentations;
using Voxta.Modules.TCode.Services;

namespace Voxta.Modules.TCode.Services;

/// <summary>
/// Chat augmentation service for TCode device control
/// </summary>
public class TCodeChatAugmentationsService(
    ILogger<TCodeChatAugmentationsService> logger,
    ILoggerFactory loggerFactory,
    TCodeService tCodeService
) : ServiceBase(logger), IToolsChatAugmentationsService
{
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
                            loggerFactory.CreateLogger<TCodeChatAugmentationInstance>()
                        )
                    );
                },
            },
        ]);
    }
}