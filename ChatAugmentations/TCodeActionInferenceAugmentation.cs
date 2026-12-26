using Microsoft.Extensions.Logging;
using Voxta.Abstractions.Chats.Sessions;
using Voxta.Abstractions.Model;
using Voxta.Abstractions.Services.ChatAugmentations;
using Voxta.Model.Shared;
using Voxta.Model.WebsocketMessages.ClientMessages;
using Voxta.Model.WebsocketMessages.ServerMessages;
using Voxta.Modules.TCode.Helper;
using Voxta.Modules.TCode.Services;

namespace Voxta.Modules.TCode.ChatAugmentations;

/// <summary>
/// Action-inference fallback for chats whose model cannot call tools. It offers
/// the same device control the tool path does — connect, disconnect, stroke,
/// stop, wait — as scenario actions, and acts on them when the action-inference
/// pass picks one.
/// </summary>
/// <remarks>
/// This path exists only for models that cannot do native tool calling; the
/// module activates it instead of the tool path when
/// <c>ITextGenService.SupportsToolCalling</c> is false (see
/// <see cref="Services.TCodeChatAugmentationsService"/>). The two invocation
/// modes are mutually exclusive by design, so the two never run for the same
/// chat.
/// <para>
/// The channel schema is built by <see cref="TCodeChannelSchema"/> — the same
/// builder the tool path uses — so the two cannot drift apart. Because action
/// inference has no tool-permission system, the consent gate the tools get
/// from <c>ToolPermissionClass.Act</c> is enforced here in the handler instead:
/// a stroke is refused unless the user has signalled readiness.
/// </para>
/// </remarks>
public class TCodeActionInferenceAugmentation(
    IChatSessionChatAugmentationApi session,
    TCodeService tCodeService,
    ILogger<TCodeActionInferenceAugmentation> logger
) : IActionInferenceAugmentation, IChatInboundTextAugmentation
{
    public ServiceTypes[] GetRequiredServiceTypes() => [ServiceTypes.ActionInference];

    /// <summary>
    /// True if this chat's activation started the device runtime (the first
    /// chat with the TCode augmentation active). The runtime is reference-counted
    /// across chats, exactly like the tool path's instance.
    /// </summary>
    private readonly bool _startedDeviceRuntime = tCodeService.Acquire();

    /// <summary>
    /// Whether the user has signalled they are ready for the device to move.
    /// Action inference has no permission system, so this is the fallback's
    /// consent gate: a stroke is refused until the user says they are ready.
    /// Set from the user's message text in <see cref="TryHandleActionInference"/>.
    /// </summary>
    private volatile bool _userReady;

    private bool _lastKnownConnected;

    /// <summary>
    /// Register the device context and available actions. Called once at chat start.
    /// </summary>
    public IEnumerable<ClientUpdateContextMessage> RegisterChatContext()
    {
        _lastKnownConnected = tCodeService.IsConnected();
        tCodeService.StateChanged += OnDeviceStateChanged;

        var isConnected = tCodeService.IsConnected();
        var selectedDevice = tCodeService.GetSelectedDevice();
        var status = isConnected ? "connected" : "disconnected";

        logger.LogInformation(
            "Registering TCode action-inference context for session {SessionId}: device {DeviceName} is {Status}",
            session.SessionId,
            selectedDevice.Name,
            status
        );

        return
        [
            new ClientUpdateContextMessage
            {
                ContextKey = TCodeConstants.ActionContextKey,
                SessionId = session.SessionId,
                Contexts = BuildContexts(isConnected, selectedDevice),
                Actions = GetConnectedStatusActions(isConnected, selectedDevice)
            }
        ];
    }

    /// <summary>
    /// Handle action inference calls from the AI.
    /// </summary>
    public async ValueTask<bool> TryHandleActionInference(
        ChatMessageData? message,
        ServerActionMessage serverActionMessage,
        CancellationToken cancellationToken
    )
    {
        if (serverActionMessage.ContextKey != TCodeConstants.ActionContextKey)
            return false;

        // NOTE: readiness is tracked in ProcessInboundTextAsync, not here. The
        // message handed to this handler may be the assistant's (actions run on
        // AfterAssistantMessage timing), and scanning it for consent words would
        // let the model open its own gate. The inbound-text hook only ever sees
        // user/client/script messages, never the model's own.

        logger.LogInformation(
            "Handling action inference '{Action}' for session {SessionId}",
            serverActionMessage.Value,
            session.SessionId
        );

        switch (serverActionMessage.Value)
        {
            case TCodeConstants.ConnectActionName:
                await HandleConnectAsync(cancellationToken);
                return true;

            case TCodeConstants.DisconnectActionName:
                await HandleDisconnectAsync(cancellationToken);
                return true;

            case TCodeConstants.StopActionName:
                await HandleStopAsync(cancellationToken);
                return true;

            case TCodeConstants.StrokeActionName:
                await HandleStrokeAsync(serverActionMessage, cancellationToken);
                return true;

            case TCodeConstants.WaitActionName:
                await session.SendSecretAsync(
                    "Waiting with the current device state — nothing changed.",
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
    /// Scan the user's message for a readiness signal. The gate starts closed
    /// and only opens on a clear positive signal, so the device never moves
    /// without the user agreeing. Negations are checked first and take
    /// precedence, because "I'm not ready" contains "ready" and "I'm not sure"
    /// contains "sure" — a naive positive match would wrongly open the gate.
    /// </summary>
    private void UpdateReadiness(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        // Normalise apostrophes so "don't" / "I'm" match regardless of which
        // quote character the user's keyboard produced.
        var lower = text.ToLowerInvariant().Replace('\u2019', '\'');

        // Any sign the user is NOT ready revokes the gate and short-circuits.
        var notReadySignals = new[]
        {
            "not ready", "not sure", "not yet", "not now", "not comfortable",
            "hold on", "hold up", "wait", "pause", "stop", "don't", "do not",
            "too fast", "slow down", "back off", "careful", "nope", "later",
        };
        if (notReadySignals.Any(signal => lower.Contains(signal)) || IsStandaloneNo(lower))
        {
            if (_userReady)
                logger.LogInformation("User signalled they are NOT ready; revoking device movement permission.");
            _userReady = false;
            return;
        }

        var readinessSignals = new[]
        {
            "i'm ready", "im ready", "i am ready", "i'm good", "ready", "go ahead",
            "go for it", "do it", "let's go", "lets go", "start", "begin",
            "yes", "yeah", "yep", "yup", "ok", "okay", "sure", "please",
        };

        if (readinessSignals.Any(signal => lower.Contains(signal)))
        {
            if (!_userReady)
                logger.LogInformation("User signalled readiness; device movement now permitted.");
            _userReady = true;
        }
    }

    /// <summary>
    /// True when the message is (or contains) a standalone "no" — the common
    /// one-word way to decline. Matched as a whole word so it doesn't fire on
    /// "know", "cannot", or similar, which would wrongly revoke the gate.
    /// </summary>
    private static bool IsStandaloneNo(string lowerText)
    {
        var padded = " " + lowerText + " ";
        foreach (var punctuation in new[] { ' ', ',', '.', '!', '?' })
        {
            if (padded.Contains($" no{punctuation}"))
                return true;
        }
        return false;
    }
    /// <summary>
    /// Track the user's readiness from every inbound message. This is the only
    /// place readiness is set: the hook sees user/client/script messages but
    /// never the model's own, so the character cannot grant consent on the
    /// user's behalf. The text is returned unchanged — this only observes it.
    /// </summary>
    public ValueTask<string> ProcessInboundTextAsync(
        InboundTextSource source,
        string text,
        CancellationToken cancellationToken
    )
    {
        if (source.Kind == InboundTextKind.Message)
            UpdateReadiness(text);

        return ValueTask.FromResult(text);
    }

    private async Task HandleConnectAsync(CancellationToken cancellationToken)
    {
        await tCodeService.Connect();
        var connected = tCodeService.IsConnected();
        await session.SendSecretAsync(
            connected
                ? $"Connected to the TCode device via {tCodeService.GetSelectedDevice().ConnectionType}. {tCodeService.DescribeDeviceState()}"
                : $"Could not connect to the TCode device via {tCodeService.GetSelectedDevice().ConnectionType}. {tCodeService.DescribeDeviceState()}",
            cancellationToken: cancellationToken
        );
        await PushContextAsync(cancellationToken);
        await session.TriggerReplyAsync(cancellationToken);
    }

    private async Task HandleDisconnectAsync(CancellationToken cancellationToken)
    {
        await tCodeService.Disconnect();
        _userReady = false;
        await session.SendSecretAsync(
            $"Disconnected from the TCode device. {tCodeService.DescribeDeviceState()}",
            cancellationToken: cancellationToken
        );
        await PushContextAsync(cancellationToken);
        await session.TriggerReplyAsync(cancellationToken);
    }

    private async Task HandleStopAsync(CancellationToken cancellationToken)
    {
        tCodeService.HandleStop();
        await session.SendSecretAsync(
            $"All device movement stopped. {tCodeService.DescribeDeviceState()}",
            cancellationToken: cancellationToken
        );
        await PushContextAsync(cancellationToken);
        await session.TriggerReplyAsync(cancellationToken);
    }
    /// <summary>
    /// Handle a stroke action. Reads the channel values the inference pass
    /// carried on the action, enforces the consent gate, and reports the real
    /// outcome as a secret so the character's narration stays grounded.
    /// </summary>
    private async Task HandleStrokeAsync(
        ServerActionMessage serverActionMessage,
        CancellationToken cancellationToken
    )
    {
        if (!tCodeService.IsConnected())
        {
            await session.SendSecretAsync(
                $"Cannot move the device: it is not connected. {tCodeService.DescribeDeviceState()}",
                cancellationToken: cancellationToken
            );
            await PushContextAsync(cancellationToken);
            await session.TriggerReplyAsync(cancellationToken);
            return;
        }

        // Consent gate: action inference has no permission system, so enforce
        // readiness here. Refuse to move until the user has signalled ready.
        if (!_userReady)
        {
            await session.SendSecretAsync(
                "The device has not moved: {{ user }} has not indicated they are ready yet. " +
                "Naturally check in with them before moving the device.",
                cancellationToken: cancellationToken
            );
            await session.TriggerReplyAsync(cancellationToken);
            return;
        }

        // Parse the channel values with the shared parser so this fallback and
        // the tool path apply the exact same rule for which channels move. The
        // getter reads this action's flat Name/Value carrier (not JSON) via
        // TryGetArgument, which is the only difference between the two paths.
        var strokeArgs = TCodeStrokeArguments.ParseStrokeArguments(
            tCodeService,
            name => serverActionMessage.TryGetArgument(name, out var value) && int.TryParse(value, out _)
                ? value
                : null,
            out var moved
        );

        logger.LogInformation(
            "Stroke action parsed channel arguments: {Parsed} (channels moved: {Moved})",
            strokeArgs.Count > 0
                ? string.Join(", ", strokeArgs.Select(kv => $"{kv.Key}={kv.Value}"))
                : "(none)",
            moved.Count > 0 ? string.Join(", ", moved) : "(none)"
        );

        if (strokeArgs.Count == 0)
        {
            await session.SendSecretAsync(
                "The stroke action carried no valid channel parameters. Provide range/position/speed " +
                "for the channel you want to move (e.g. strokeRange, strokePosition, strokeSpeed).",
                cancellationToken: cancellationToken
            );
            await session.TriggerReplyAsync(cancellationToken);
            return;
        }

        tCodeService.HandleStroke(strokeArgs);
        await PushContextAsync(cancellationToken);

        // The update loop only sends a TCode line when a channel has Speed > 0;
        // report that honestly instead of always claiming success.
        var moving = tCodeService.GetChannels()
            .Values.Where(c => c.Enabled && c.Target.Speed > 0)
            .Select(c => c.FullName)
            .ToList();

        if (moving.Count == 0)
        {
            await session.SendSecretAsync(
                $"Stroke parameters received but no channel is moving (speed is 0 — the device will hold " +
                $"position, not oscillate). Set a speed above 0 to make it move. {tCodeService.DescribeDeviceState()}",
                cancellationToken: cancellationToken
            );
        }
        else
        {
            await session.SendSecretAsync(
                $"Device is now moving: {string.Join(", ", moving)}. Last TCode sent: {tCodeService.LastSentTCode}. " +
                $"{tCodeService.DescribeDeviceState()}",
                cancellationToken: cancellationToken
            );
        }

        await session.TriggerReplyAsync(cancellationToken);
    }
    private void OnDeviceStateChanged(object? sender, EventArgs e)
    {
        var isConnected = tCodeService.IsConnected();
        _lastKnownConnected = isConnected;

        // A disconnect drops readiness: the user must re-confirm before the
        // device moves again.
        if (!isConnected)
            _userReady = false;

        // Fire-and-forget: push the updated state so the model sees it next turn.
        _ = PushContextAsync(session.Abort);
    }

    /// <summary>
    /// Push the current device state (context + available actions) to the session,
    /// so the AI's view of the device stays in sync after connect/disconnect.
    /// </summary>
    private async Task PushContextAsync(CancellationToken cancellationToken)
    {
        var isConnected = tCodeService.IsConnected();
        var selectedDevice = tCodeService.GetSelectedDevice();

        try
        {
            await session.SetContexts(
                TCodeConstants.ActionContextKey,
                BuildContexts(isConnected, selectedDevice),
                cancellationToken
            );
            await session.SetActions(
                TCodeConstants.ActionContextKey,
                GetConnectedStatusActions(isConnected, selectedDevice),
                cancellationToken
            );
            logger.LogInformation(
                "Pushed updated TCode action-inference context for session {SessionId}",
                session.SessionId
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to push updated TCode context for session {SessionId}", session.SessionId);
        }
    }

    /// <summary>
    /// Build the device-state context text. Mirrors the tool path's core state
    /// (device state + live motion) without the tool-specific protocol text,
    /// which references tool names this path does not have.
    /// </summary>
    private ContextDefinition[] BuildContexts(bool isConnected, Models.UserDevice device)
    {
        var stateText = isConnected
            ? $"TCode device ({device.Name}) is connected."
            : $"TCode device ({device.Name}) is currently DISCONNECTED.";

        var motionText = tCodeService.DescribeCurrentMotion();

        return
        [
            new ContextDefinition
            {
                Name = "tcode_device_state",
                Text = stateText
            },
            new ContextDefinition
            {
                Name = "tcode_current_motion",
                Text =
                    $"**Current device motion (live):** {motionText}.\n" +
                    "- This is what the device is doing right now. If it says \"at rest\" or \"disconnected\", " +
                    "set a fresh pattern when the moment calls for motion; otherwise shift genuinely rather than " +
                    "restating the same values."
            }
        ];
    }
    /// <summary>
    /// Get available actions based on connection status.
    /// </summary>
    private ScenarioActionDefinition[] GetConnectedStatusActions(bool connected, Models.UserDevice device)
    {
        var actions = new List<ScenarioActionDefinition>();

        if (connected)
        {
            actions.AddRange(
            [
                new ScenarioActionDefinition
                {
                    Name = TCodeConstants.StrokeActionName,
                    Layer = "_stroker",
                    Description = "When {{ char }} wants to physically interact with {{ user }}. Controls the TCode device for physical stimulation. ONLY use this after {{ user }} has clearly indicated they are ready AND the device is connected.",
                    Effect = new ActionEffect
                    {
                        Secret = "{{ char }} is physically stimulating {{ user }}."
                    },
                    Timing = FunctionTiming.AfterAssistantMessage,
                    Arguments = TCodeChannelSchema.BuildChannelArguments(tCodeService, logger)
                },
                new ScenarioActionDefinition
                {
                    Name = TCodeConstants.StopActionName,
                    Layer = "_stroker",
                    Description = "When {{ user }} or {{ char }} wants to stop all device stimulation. Stopping never requires confirmation.",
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
                    Name = TCodeConstants.WaitActionName,
                    Layer = "_stroker",
                    Description = "When {{ char }} is waiting to keep the device in the current state.",
                    Effect = new ActionEffect
                    {
                        Secret = "{{ char }} is holding the current device state."
                    },
                    Timing = FunctionTiming.AfterAssistantMessage,
                    FinalLayer = false,
                    Arguments = []
                },
                new ScenarioActionDefinition
                {
                    Name = TCodeConstants.DisconnectActionName,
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
                    Name = TCodeConstants.ConnectActionName,
                    Layer = "_stroker",
                    Description = "When {{ char }} connects to the device. Connecting moves nothing and is safe. Ask {{ user }} if they are ready before moving the device.",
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
                    Name = TCodeConstants.WaitActionName,
                    Layer = "_stroker",
                    Description = "When {{ char }} is waiting to connect.",
                    Effect = new ActionEffect
                    {
                        Secret = "{{ char }} is waiting."
                    },
                    Timing = FunctionTiming.AfterAssistantMessage,
                    FinalLayer = false,
                    Arguments = []
                }
            ]);
        }

        return [.. actions];
    }

    public async ValueTask DisposeAsync()
    {
        tCodeService.StateChanged -= OnDeviceStateChanged;

        // Stop any movement and release the device lease, mirroring the tool
        // path's cleanup so the fallback leaves the device in a clean state.
        try
        {
            tCodeService.HandleStop();
            await tCodeService.Disconnect();
            logger.LogInformation(
                "Stopped TCode device and disconnected on chat end (session {SessionId})",
                session.SessionId
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to stop/disconnect TCode device on chat end");
        }

        // Release this chat's lease on the device runtime. When this was the
        // last chat using the module, the service stops its update loop and
        // resets channel state, mirroring the tool path's cleanup.
        logger.LogDebug(
            "Releasing TCode device lease (session {SessionId}, runtime started by this chat: {Started})",
            session.SessionId,
            _startedDeviceRuntime
        );
        await tCodeService.ReleaseAsync();
    }
}