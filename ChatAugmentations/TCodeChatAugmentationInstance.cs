using System.Text.Json;
using Microsoft.Extensions.Logging;
using Voxta.Abstractions.Chats.Sessions;
using Voxta.Abstractions.Services.Agents;
using Voxta.Abstractions.Services.ChatAugmentations;
using Voxta.Model.Shared;
using Voxta.Model.WebsocketMessages.ClientMessages;
using Voxta.Modules.TCode.Services;

namespace Voxta.Modules.TCode.ChatAugmentations;

/// <summary>
/// Handles tool calls for TCode device control and keeps the AI informed
/// of the real device state (context is registered at chat start and pushed
/// again whenever the connection state changes).
/// </summary>
public sealed class TCodeChatAugmentationInstance(
    IChatSessionChatAugmentationApi session,
    TCodeService tCodeService,
    ILogger<TCodeChatAugmentationInstance> logger
) : IToolsChatAugmentation, IContextAugmentation
{
    public ServiceTypes[] GetRequiredServiceTypes() => [];
    
    public IToolPermissionGrantWriter? GrantWriter => null;

    /// <summary>
    /// Register the device state context at chat start and keep it in sync
    /// with connection changes for the rest of the chat.
    /// </summary>
    public IEnumerable<ClientUpdateContextMessage> RegisterChatContext()
    {
        _lastKnownConnected = tCodeService.IsConnected();
        tCodeService.StateChanged += OnDeviceStateChanged;
        return [BuildContextMessage()];
    }

    private bool _lastKnownConnected;

    private void OnDeviceStateChanged(object? sender, EventArgs e)
    {
        var isConnected = tCodeService.IsConnected();
        var wasConnected = _lastKnownConnected;
        _lastKnownConnected = isConnected;

        // Fire-and-forget: push the updated state so the model sees it on the next turn.
        _ = PushContextAsync();

        // Unexpected disconnect (device powered off or link dropped, not a
        // deliberate tcode_disconnect): let the character know right away and
        // have it react, instead of waiting for the user's next message.
        if (wasConnected && !isConnected && !tCodeService.DisconnectWasRequested)
        {
            _ = ReactToUnexpectedDisconnectAsync();
        }
    }

    private async Task ReactToUnexpectedDisconnectAsync()
    {
        try
        {
            await session.SendSecretAsync(
                "The TCode device has unexpectedly disconnected (it may have been powered off or lost its connection). The device is no longer responding to commands.",
                cancellationToken: session.Abort
            );
            await session.TriggerReplyAsync(session.Abort);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to react to unexpected TCode disconnect");
        }
    }

    private async Task PushContextAsync()
    {
        try
        {
            await session.SetContexts(
                TCodeConstants.ContextKey,
                BuildStates(),
                session.Abort
            );
            logger.LogInformation(
                "Pushed updated TCode device state to session {SessionId}",
                session.SessionId
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to push updated TCode device state");
        }
    }

    private ClientUpdateContextMessage BuildContextMessage()
    {
        return new ClientUpdateContextMessage
        {
            ContextKey = TCodeConstants.ContextKey,
            SessionId = session.SessionId,
            Contexts = BuildStates()
        };
    }

    private ContextDefinition[] BuildStates()
    {
        var isConnected = tCodeService.IsConnected();
        var device = tCodeService.GetSelectedDevice();

        var stateText = isConnected
            ? $"TCode device ({device.Name}) is connected. The device is ready and {{{{ char }}}} can control it with the tcode tools."
            : $"TCode device ({device.Name}) is currently DISCONNECTED. {{{{ char }}}} must call the tcode_connect tool before the device can be controlled; it cannot move until connected.";

        return
        [
            new()
            {
                Name = "tcode_device_state",
                Text = stateText
            }
        ];
    }

    /// <summary>
    /// Define the tools available to the AI
    /// </summary>
    public ValueTask<IReadOnlyList<ChatTool>> GetToolsAsync(CancellationToken cancellationToken)
    {
        return ValueTask.FromResult<IReadOnlyList<ChatTool>>(
        [
            new ChatTool(
                TCodeConstants.StrokeToolName,
                "Move the TCode device. Provide range/position/speed percentages for each enabled channel.",
                ChatToolSchema.FromArguments(BuildChannelArguments()),
                TCodeConstants.ContextKey
            )
            {
                AugmentationKey = TCodeConstants.AugmentationKey,
                Permission = ToolPermissionClass.Act,
                Display = ToolDisplayMode.Pill,
            },

            new ChatTool(
                TCodeConstants.StopToolName,
                "Stop all TCode device movement immediately.",
                ChatToolSchema.FromArguments([]),
                TCodeConstants.ContextKey
            )
            {
                AugmentationKey = TCodeConstants.AugmentationKey,
                Permission = ToolPermissionClass.Act,
                Display = ToolDisplayMode.Pill,
            },

            new ChatTool(
                TCodeConstants.ConnectToolName,
                "Connect to the TCode device.",
                ChatToolSchema.FromArguments([]),
                TCodeConstants.ContextKey
            )
            {
                AugmentationKey = TCodeConstants.AugmentationKey,
                Permission = ToolPermissionClass.Act,
                Display = ToolDisplayMode.Pill,
            },

            new ChatTool(
                TCodeConstants.DisconnectToolName,
                "Disconnect from the TCode device.",
                ChatToolSchema.FromArguments([]),
                TCodeConstants.ContextKey
            )
            {
                AugmentationKey = TCodeConstants.AugmentationKey,
                Permission = ToolPermissionClass.Act,
                Display = ToolDisplayMode.Pill,
            },
        ]);
    }

    /// <summary>
    /// Handle tool calls from the AI
    /// </summary>
    public async ValueTask<ChatToolCallResult> CallToolAsync(
        string toolName,
        JsonElement? arguments,
        CancellationToken cancellationToken
    )
    {
        logger.LogInformation("Tool called: {ToolName}", toolName);
        
        try
        {
            switch (toolName)
            {
                case TCodeConstants.StrokeToolName:
                    return await HandleStroke(arguments);
                    
                case TCodeConstants.StopToolName:
                    tCodeService.HandleStop();
                    return new ChatToolCallResult($"All channels stopped. {tCodeService.DescribeDeviceState()}");
                    
                case TCodeConstants.ConnectToolName:
                    await tCodeService.Connect();
                    if (tCodeService.IsConnected())
                        return new ChatToolCallResult($"Device connected. {tCodeService.DescribeDeviceState()}");
                    return new ChatToolCallResult(
                        $"Could not connect to the device. {tCodeService.DescribeDeviceState()}",
                        IsError: true
                    );
                    
                case TCodeConstants.DisconnectToolName:
                    await tCodeService.Disconnect();
                    return new ChatToolCallResult($"Device disconnected. {tCodeService.DescribeDeviceState()}");
                    
                default:
                    return new ChatToolCallResult($"Unknown tool: {toolName}", IsError: true);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error handling tool {ToolName}", toolName);
            return new ChatToolCallResult($"Device error: {ex.Message}", IsError: true);
        }
    }

    /// <summary>
    /// Parse arguments and handle stroke action
    /// Handles all dynamic channel arguments based on device type
    /// </summary>
    private async ValueTask<ChatToolCallResult> HandleStroke(JsonElement? arguments)
    {
        if (!tCodeService.IsConnected())
            return new ChatToolCallResult(
                $"Cannot stroke: the device is not connected. {tCodeService.DescribeDeviceState()}",
                IsError: true
            );

        if (arguments is not { ValueKind: JsonValueKind.Object } args)
            return new ChatToolCallResult("Invalid arguments for stroke.", IsError: true);

        var strokeArgs = new Dictionary<string, string>();
        var moved = new List<string>();

        // Use the LIVE channel map (settings applied) so parsing and the tool
        // schema agree with what HandleStroke/UpdateTCode actually use.
        foreach (var channelKV in tCodeService.GetChannels())
        {
            var channel = channelKV.Value;
            if (!channel.Enabled)
                continue;

            // Switch channels only have position
            if (channel.IsSwitch)
            {
                if (args.TryGetProperty(channel.PositionName, out var switchPosProp)
                    && int.TryParse(switchPosProp.ToString(), out _))
                {
                    strokeArgs[channel.PositionName] = switchPosProp.ToString();
                    moved.Add(channel.FullName);
                }
                continue;
            }

            // Regular channels have range, position, and speed
            if (args.TryGetProperty(channel.RangeName, out var rangeProp)
                && args.TryGetProperty(channel.PositionName, out var positionProp)
                && int.TryParse(rangeProp.ToString(), out _)
                && int.TryParse(positionProp.ToString(), out _))
            {
                strokeArgs[channel.RangeName] = rangeProp.ToString();
                strokeArgs[channel.PositionName] = positionProp.ToString();
                if (args.TryGetProperty(channel.SpeedName, out var speedProp)
                    && int.TryParse(speedProp.ToString(), out _))
                    strokeArgs[channel.SpeedName] = speedProp.ToString();
                moved.Add(channel.FullName);
            }
        }

        if (strokeArgs.Count == 0)
            return new ChatToolCallResult(
                "No valid channel parameters were provided for stroke. Provide range/position/speed for the channel you want to move (e.g. strokeRange, strokePosition, strokeSpeed).",
                IsError: true
            );

        tCodeService.HandleStroke(strokeArgs);

        // The update loop only sends a TCode line when a channel has Speed > 0;
        // report that honestly instead of always claiming success.
        var moving = tCodeService.GetChannels()
            .Values.Where(c => c.Enabled && c.Target.Speed > 0)
            .Select(c => c.FullName)
            .ToList();

        if (moving.Count == 0)
            return new ChatToolCallResult(
                $"Stroke parameters received but no channel is moving (speed is 0 — the device will hold position, not oscillate). Set a speed above 0 to make it move. {tCodeService.DescribeDeviceState()}",
                IsError: true
            );

        return new ChatToolCallResult(
            $"Stroke started for: {string.Join(", ", moving)}. Last TCode sent: {tCodeService.LastSentTCode}. {tCodeService.DescribeDeviceState()}"
        );
    }

    /// <summary>
    /// Build the stroke tool's argument schema dynamically from the selected device's channels.
    /// Emits Range/Position/Speed for non-switch channels and Position only for switch channels,
    /// using the exact same key names that <see cref="TCodeService.HandleStroke"/> looks up.
    /// </summary>
    private FunctionArgumentDefinition[] BuildChannelArguments()
    {
        var arguments = new List<FunctionArgumentDefinition>();

        try
        {
            // Use the LIVE channel map so the schema matches the settings that
            // HandleStroke/UpdateTCode actually apply (a throwaway Device copy
            // would default every channel to Enabled and offer phantom channels).
            foreach (var channelKV in tCodeService.GetChannels())
            {
                var channel = channelKV.Value;
                if (!channel.Enabled)
                    continue;

                // Switch channels only have position
                if (channel.IsSwitch)
                {
                    arguments.Add(new FunctionArgumentDefinition
                    {
                        Name = channel.PositionName,
                        Description = $"{channel.PositionDescription} (0-100).",
                        Type = FunctionArgumentType.Integer,
                        Required = false,
                    });
                    continue;
                }

                // Regular channels have range, position, and speed
                arguments.Add(new FunctionArgumentDefinition
                {
                    Name = channel.RangeName,
                    Description = $"{channel.RangeDescription} (0-100).",
                    Type = FunctionArgumentType.Integer,
                    Required = false,
                });

                arguments.Add(new FunctionArgumentDefinition
                {
                    Name = channel.PositionName,
                    Description = $"{channel.PositionDescription} (0-100).",
                    Type = FunctionArgumentType.Integer,
                    Required = false,
                });

                arguments.Add(new FunctionArgumentDefinition
                {
                    Name = channel.SpeedName,
                    Description = $"{channel.SpeedDescription} (0-100).",
                    Type = FunctionArgumentType.Integer,
                    Required = false,
                });
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not build dynamic channel arguments; using empty schema.");
        }

        return [.. arguments];
    }

    public ValueTask DisposeAsync()
    {
        tCodeService.StateChanged -= OnDeviceStateChanged;
        return ValueTask.CompletedTask;
    }
}