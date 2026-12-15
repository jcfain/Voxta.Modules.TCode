using Microsoft.Extensions.Logging;
using Voxta.Abstractions.Chats.Sessions;
using Voxta.Abstractions.Model;
using Voxta.Abstractions.Services.ChatAugmentations;
using Voxta.Model.Shared;
using Voxta.Model.WebsocketMessages.ClientMessages;
using Voxta.Model.WebsocketMessages.ServerMessages;
using Voxta.Modules.TCode.Services;

namespace Voxta.Modules.TCode.ChatAugmentations;

/// <summary>
/// Provides device context and handles action inference for TCode devices
/// </summary>
public class TCodeActionInferenceAugmentation(
    IChatSessionChatAugmentationApi session,
    TCodeService tCodeService,
    ILogger<TCodeActionInferenceAugmentation> logger
) : IActionInferenceAugmentation
{
    public ServiceTypes[] GetRequiredServiceTypes() => [ServiceTypes.ActionInference];
    
    /// <summary>
    /// Register the device context and available actions
    /// This is called when the augmentation is activated
    /// </summary>
    public IEnumerable<ClientUpdateContextMessage> RegisterChatContext()
    {
        var isConnected = tCodeService.IsConnected();
        var selectedDevice = tCodeService.GetSelectedDevice();
        var status = isConnected ? "connected" : "disconnected";
        
        logger.LogInformation(
            "Registering TCode context for session {SessionId}: device {DeviceName} is {Status}",
            session.SessionId,
            selectedDevice.Name,
            status
        );
        
        var actions = GetConnectedStatusActions(isConnected, selectedDevice);
        
        return
        [
            new ClientUpdateContextMessage
            {
                ContextKey = TCodeConstants.ContextKey,
                SessionId = session.SessionId,
                Contexts = 
                [
                    new() 
                    { 
                        Name = status, 
                        Text = $"{{{{ user }}}}'s TCode device ({selectedDevice.Name}) is {status}." 
                    }
                ],
                Actions = actions
            }
        ];
    }
    
    /// <summary>
    /// Handle action inference calls from the AI
    /// </summary>
    public async ValueTask<bool> TryHandleActionInference(
        ChatMessageData? message,
        ServerActionMessage serverActionMessage,
        CancellationToken cancellationToken
    )
    {
        if (serverActionMessage.ContextKey != TCodeConstants.ContextKey)
            return false;
            
        logger.LogInformation(
            "Handling action inference '{Action}' for session {SessionId}",
            serverActionMessage.Value,
            session.SessionId
        );
        
        switch (serverActionMessage.Value)
        {
            case "connect":
                await tCodeService.Connect();
                await session.SendSecretAsync(
                    tCodeService.IsConnected()
                        ? $"Connected to TCode device via {tCodeService.GetSelectedDevice().ConnectionType}."
                        : $"Could not connect to the TCode device via {tCodeService.GetSelectedDevice().ConnectionType}.",
                    cancellationToken: cancellationToken
                );
                // Push the updated device state so the AI knows the real outcome.
                await PushContextAsync(cancellationToken);
                await session.TriggerReplyAsync(cancellationToken);
                return true;
                
            case "disconnect":
                await tCodeService.Disconnect();
                await session.SendSecretAsync(
                    "Disconnected from TCode device.",
                    cancellationToken: cancellationToken
                );
                await PushContextAsync(cancellationToken);
                await session.TriggerReplyAsync(cancellationToken);
                return true;
                
            case "wait":
                await session.SendSecretAsync(
                    "Waiting with current device state.",
                    cancellationToken: cancellationToken
                );
                await session.TriggerReplyAsync(cancellationToken);
                return true;
                
            default:
                logger.LogWarning("Unknown action: {Action}", serverActionMessage.Value);
                return false;
        }
    }
    
    /// <summary>
    /// Push the current device state (context + available actions) to the session,
    /// so the AI's view of the device stays in sync after connect/disconnect.
    /// </summary>
    private async Task PushContextAsync(CancellationToken cancellationToken)
    {
        var isConnected = tCodeService.IsConnected();
        var selectedDevice = tCodeService.GetSelectedDevice();
        var status = isConnected ? "connected" : "disconnected";

        try
        {
            await session.SetContexts(
                TCodeConstants.ContextKey,
                [
                    new()
                    {
                        Name = status,
                        Text = $"{{{{ user }}}}{{{{ char }}}} TCode device ({selectedDevice.Name}) is {status}."
                    }
                ],
                cancellationToken
            );
            await session.SetActions(
                TCodeConstants.ContextKey,
                GetConnectedStatusActions(isConnected, selectedDevice),
                cancellationToken
            );
            logger.LogInformation(
                "Pushed updated TCode context ({Status}) for session {SessionId}",
                status,
                session.SessionId
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to push updated TCode context for session {SessionId}", session.SessionId);
        }
    }

    /// <summary>
    /// Get available actions based on connection status
    /// This mirrors the Provider App's GetConnectedStatusActions method
    /// </summary>
    private ScenarioActionDefinition[] GetConnectedStatusActions(bool connected, Models.UserDevice device)
    {
        var actions = new List<ScenarioActionDefinition>();
        
        if(connected)
        {
            actions.AddRange(
            [
                new ScenarioActionDefinition
                {
                    Name = "stroke",
                    Layer = "_stroker",
                    Description = "When {{ char }} wants to physically interact with {{ user }}. Controls the TCode device for physical stimulation.",
                    Effect = new ActionEffect
                    {
                        Secret = "{{ char }} is physically stimulating {{ user }}."
                    },
                    Timing = FunctionTiming.AfterAssistantMessage,
                    Arguments = BuildChannelArguments()
                },
                new ScenarioActionDefinition
                {
                    Name = "stop",
                    Layer = "_stroker",
                    Description = "When {{ user }} or {{ char }} wants to stop all device stimulation.",
                    Effect = new ActionEffect
                    {
                        Secret = "{{ char }} has stopped physically stimulating {{ user }}."
                    },
                    Timing = FunctionTiming.AfterAssistantMessage,
                    FinalLayer = false,
                    Arguments = []
                },
                new ScenarioActionDefinition
                {
                    Name = "wait",
                    Layer = "_stroker",
                    Description = "When {{ char }} is waiting to keep the device in the current state.",
                    Effect = new ActionEffect
                    {
                        Secret = $"{{{{ char }}}} is holding the current device state."
                    },
                    Timing = FunctionTiming.AfterAssistantMessage,
                    FinalLayer = false,
                    Arguments = []
                },
                new ScenarioActionDefinition
                {
                    Name = "disconnect",
                    Layer = "_stroker",
                    Description = "When {{ user }} wants to disconnect the device.",
                    Effect = new ActionEffect
                    {
                        Secret = $"{{{{ char }}}} is disconnecting from {device.ConnectionType}."
                    },
                    Timing = FunctionTiming.AfterAssistantMessage,
                    FinalLayer = false,
                    Arguments = []
                }
            ]);
        }
        else
        {
            actions.AddRange(
            [
                new ScenarioActionDefinition
                {
                    Name = "connect",
                    Layer = "_stroker",
                    Description = "When {{ char }} connects to the device. Ask {{ user }} if they are ready before connecting.",
                    Effect = new ActionEffect
                    {
                        Secret = $"{{{{ char }}}} has attempted to connect to the device via {device.ConnectionType}."
                    },
                    Timing = FunctionTiming.AfterAssistantMessage,
                    FinalLayer = false,
                    Arguments = []
                },
                new ScenarioActionDefinition
                {
                    Name = "wait",
                    Layer = "_stroker",
                    Description = "When {{ char }} is waiting to connect.",
                    Effect = new ActionEffect
                    {
                        Secret = $"{{{{ char }}}} is waiting."
                    },
                    Timing = FunctionTiming.AfterAssistantMessage,
                    FinalLayer = false,
                    Arguments = []
                }
            ]);
        }
        
        return [.. actions];
    }
    
    /// <summary>
    /// Build channel arguments for the stroke action
    /// Dynamically includes all enabled channels based on device type
    /// </summary>
    private FunctionArgumentDefinition[] BuildChannelArguments()
    {
        var arguments = new List<FunctionArgumentDefinition>();
        var device = tCodeService.GetSelectedDevice();
        
        // Get the device's channel map based on device type
        var deviceModel = new Models.Device(device.DeviceType);
        
        foreach(var channelKV in deviceModel.ChannelsMap)
        {
            var channel = channelKV.Value;
            if(!channel.Enabled)
                continue;

            // Switch channels (vibe, lube) only need position
            if(channel.IsSwitch)
            {
                arguments.Add(new FunctionArgumentDefinition
                {
                    Name = channel.PositionName,
                    Type = FunctionArgumentType.Integer,
                    Required = true,
                    Description = channel.PositionDescription
                });
                continue;
            }

            // Regular channels need range, position, and speed
            arguments.Add(new FunctionArgumentDefinition
            {
                Name = channel.RangeName,
                Type = FunctionArgumentType.Integer,
                Required = true,
                Description = channel.RangeDescription
            });
            
            arguments.Add(new FunctionArgumentDefinition
            {
                Name = channel.PositionName,
                Type = FunctionArgumentType.Integer,
                Required = true,
                Description = channel.PositionDescription
            });
            
            arguments.Add(new FunctionArgumentDefinition
            {
                Name = channel.SpeedName,
                Type = FunctionArgumentType.Integer,
                Required = true,
                Description = channel.SpeedDescription
            });
        }
        
        return [.. arguments];
    }
    
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}