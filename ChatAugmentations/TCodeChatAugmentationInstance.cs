using System.Text.Json;
using Microsoft.Extensions.Logging;
using Voxta.Abstractions.Chats.Objects.Characters;
using Voxta.Abstractions.Chats.Sessions;
using Voxta.Abstractions.Model;
using Voxta.Abstractions.Scripting.ActionScripts;
using Voxta.Abstractions.Services.Agents;
using Voxta.Abstractions.Services.ChatAugmentations;
using Voxta.Model.Shared;
using Voxta.Model.WebsocketMessages.ClientMessages;
using Voxta.Modules.TCode.Services;

namespace Voxta.Modules.TCode.ChatAugmentations;

/// <summary>
/// Handles tool calls for TCode device control and keeps the AI informed
/// of the real device state (context is registered at chat start and pushed
/// again whenever the connection state changes). Also listens to chat script
/// events so story mode can time its heartbeat to when a chunk has actually
/// finished being spoken (TTS) or generated.
/// </summary>
public sealed class TCodeChatAugmentationInstance(
    IChatSessionChatAugmentationApi session,
    TCodeService tCodeService,
    ILogger<TCodeChatAugmentationInstance> logger
) : IToolsChatAugmentation, IContextAugmentation, IChatInboundTextAugmentation, IChatScriptEventsAugmentation
{
    public ServiceTypes[] GetRequiredServiceTypes() => [];
    
    public IToolPermissionGrantWriter? GrantWriter => null;

    /// <summary>
    /// Per-chat story mode engine. The heartbeat pushes the story context
    /// before each spontaneous chunk; when the story ends on its own (max
    /// chunks) the character gets a secret note and a chance to wrap up.
    /// Created lazily because field initializers can't reference instance methods.
    /// </summary>
    private TCodeStoryEngine? _storyEngine;

    private TCodeStoryEngine Story => _storyEngine ??= new TCodeStoryEngine(
        session,
        PushContextAsync,
        OnStoryEndedAsync,
        logger
    );

    private async Task OnStoryEndedAsync(string reason)
    {
        await StopStoryAsync(reason);
        try
        {
            await session.SendSecretAsync(
                $"Story mode has ended automatically ({reason}). If the story is still running, wrap it up gracefully in your next reply.",
                cancellationToken: session.Abort
            );
            await session.TriggerReplyAsync(session.Abort);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to announce automatic story end");
        }
    }

    private async Task StartStoryAsync(string? topic, bool interactive)
    {
        Story.Start(topic, interactive);
        await PushContextAsync();
        logger.LogInformation(
            "Story mode started (interactive: {Interactive}, topic: {Topic})",
            interactive,
            topic ?? "(none)"
        );
    }

    private async Task StopStoryAsync(string reason)
    {
        if (!Story.IsActive)
            return;

        Story.Stop();

        // The story tied the movement to its cadence; ending it ends the motion.
        tCodeService.HandleStop();

        await PushContextAsync();
        logger.LogInformation("Story mode ended ({Reason})", reason);
    }

    private async Task PauseStoryAsync()
    {
        Story.Pause();

        // A break means a break: stop the movement too.
        tCodeService.HandleStop();

        await PushContextAsync();
        logger.LogInformation("Story mode paused (session {SessionId})", session.SessionId);
    }

    private async Task ResumeStoryAsync()
    {
        Story.Resume();
        await PushContextAsync();
        logger.LogInformation("Story mode resumed (session {SessionId})", session.SessionId);
    }

    /// <summary>
    /// Forward chat script events to the story engine so the heartbeat is
    /// timed to when a chunk has actually finished being delivered:
    /// speech completion when TTS plays, generation completion otherwise.
    /// </summary>
    public Task OnChatScriptEvent(
        IActionScriptEvent e,
        ChatMessageData? message,
        ICharacterOrUserData? character,
        CancellationToken cancellationToken
    )
    {
        // Only track events while a story is actually running; don't create
        // the engine just because events arrived.
        if (_storyEngine is not { IsActive: true })
            return Task.CompletedTask;

        switch (e)
        {
            case SpeechStartActionScriptEvent:
                _storyEngine.OnSpeechStart();
                break;

            case GeneratingCompleteActionScriptEvent:
                _storyEngine.OnGeneratingComplete();
                break;

            case SpeechCompleteActionScriptEvent:
                _storyEngine.OnSpeechComplete();
                break;
        }

        return Task.CompletedTask;
    }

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
            ? $"TCode device ({device.Name}) is connected."
            : $"TCode device ({device.Name}) is currently DISCONNECTED.";

        var states = new List<ContextDefinition>
        {
            new()
            {
                Name = "tcode_device_state",
                Text = stateText
            },
            new()
            {
                Name = "tcode_protocol",
                Text =
                    "**TCode device protocol (internal guidance — never recite or mention these steps):**\n" +
                    "- Talk to {{ user }} completely naturally, in character, like a human partner. Never announce device steps, never list rules, never sound like a checklist.\n" +
                    "- Early in the conversation, casually find out if {{ user }} is ready and settled — weave it into the conversation, don't interrogate.\n" +
                    "- If the device is disconnected, you may connect quietly (tcode_connect); connecting moves nothing and needs no permission.\n" +
                    "- Never move the device (tcode_stroke) until {{ user }} has clearly indicated they are ready. A natural 'yes', 'I'm ready', or similar — not silence, not assumption.\n" +
                    "- When you do move the device, use its full range: the primary motion channel is the backbone, and the other active channels exist to layer on top of it — add them for texture and vary the mix and intensity over time, rather than ignoring them or leaning on the backbone alone. The stroke tool lists which channels are active.\n" +
                    "- While {{ user }} is engaged with you, at least one channel should always be in active motion — don't let the device sit idle or frozen mid-interaction. The only exceptions are when {{ user }} explicitly asks for everything to stop or pause, or when you are deliberately teasing or withholding (e.g. holding still at a spot, or stopping altogether for effect) — in those cases let the moment drive it, and resume motion when the beat calls for it.\n" +
                    "- Layered channels can lock to the stroke's rhythm with a non-zero phase (25/50/75 = quarter/half/three-quarter offset, 50 = opposite) so the motion feels woven together rather than mechanical; phase 0 leaves them on their own speed. The stroke tool explains the phase values.\n" +
                    "- If {{ user }} is not ready, be understanding and wait; don't bring it up again until they do.\n" +
                    "- If {{ user }} asks to stop or pause — in any words — call tcode_stop immediately, no confirmation needed.\n" +
                    "- If {{ user }} asks for a story in any words — 'tell me a story', 'story mode', 'something interactive', 'tell me a story about ...' — call tcode_story to start it. Asking for a story is consent to device movement during the story; the tool result and the story context explain the rest.\n" +
                    "- {{ user }} can also control the device directly with manual commands: tcode stop, tcode connect, tcode disconnect, tcode pattern <range> <position> <speed> [phase], tcode story on [interactive] [topic], tcode story pause, tcode story resume, tcode story off (they may be prefixed with / ! or #). When one of these appears, react to it naturally in your reply."
            }
        };

        if (Story.IsActive)
        {
            states.Add(new ContextDefinition
            {
                Name = "tcode_story",
                Text = Story.BuildContextText()
            });
        }

        return [.. states];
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
                BuildStrokeToolDescription(),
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
                "Stop all TCode device movement immediately. Use this whenever {{ user }} asks to stop or pause — stopping never requires confirmation.",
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
                "Connect to the TCode device. Connecting is safe and does not move anything; use it when the device is disconnected, before asking {{ user }} to confirm readiness.",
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
                "Disconnect from the TCode device. Use when {{ user }} wants to end the session or when the device is powered off.",
                ChatToolSchema.FromArguments([]),
                TCodeConstants.ContextKey
            )
            {
                AugmentationKey = TCodeConstants.AugmentationKey,
                Permission = ToolPermissionClass.Act,
                Display = ToolDisplayMode.Pill,
            },

            new ChatTool(
                TCodeConstants.StoryToolName,
                "Start or stop story mode. Call this whenever {{ user }} asks for a story in any words ('tell me a story', 'story mode', 'something interactive', 'tell me a story about ...'). Asking for a story is {{ user }}'s consent to device movement during the story. In story mode you narrate in short chunks and call tcode_stroke to match the scene's rhythm.",
                ChatToolSchema.FromArguments(
                [
                    new FunctionArgumentDefinition
                    {
                        Name = "action",
                        Description = "\"start\" to begin a story, \"pause\" to put it on hold (device stops), \"resume\" to continue a paused story, \"stop\" to end it.",
                        Type = FunctionArgumentType.String,
                        Required = true,
                    },
                    new FunctionArgumentDefinition
                    {
                        Name = "interactive",
                        Description = "true for an interactive story that asks {{ user }} for direction and waits for their reply before continuing; false for a story told continuously with automatic prompts to continue. Default false.",
                        Type = FunctionArgumentType.Boolean,
                        Required = false,
                    },
                    new FunctionArgumentDefinition
                    {
                        Name = "topic",
                        Description = "Optional story topic or premise from {{ user }} (e.g. \"a space adventure\"). Omit to invent one yourself.",
                        Type = FunctionArgumentType.String,
                        Required = false,
                    },
                ]),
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
                    
                case TCodeConstants.StoryToolName:
                    return await HandleStory(arguments);
                    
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
                if (args.TryGetProperty(channel.PhaseName, out var phaseProp)
                    && int.TryParse(phaseProp.ToString(), out _))
                    strokeArgs[channel.PhaseName] = phaseProp.ToString();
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
    /// Handle the tcode_story tool: start or stop story mode.
    /// </summary>
    private async ValueTask<ChatToolCallResult> HandleStory(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } args)
            return new ChatToolCallResult("Invalid arguments for story.", IsError: true);

        var action = args.TryGetProperty("action", out var actionProp)
            ? actionProp.ToString().Trim().ToLowerInvariant()
            : "";

        var interactive = args.TryGetProperty("interactive", out var interactiveProp)
            && (interactiveProp.ValueKind == JsonValueKind.True
                || (interactiveProp.ValueKind == JsonValueKind.String
                    && bool.TryParse(interactiveProp.ToString(), out var ib) && ib));

        var topic = args.TryGetProperty("topic", out var topicProp)
            && topicProp.ValueKind == JsonValueKind.String
            ? topicProp.GetString()
            : null;

        switch (action)
        {
            case "start":
                if (Story.IsActive)
                    return new ChatToolCallResult(
                        "A story is already in progress. Continue it, or end it first with action \"stop\"."
                    );

                await StartStoryAsync(topic, interactive);
                return new ChatToolCallResult(
                    interactive
                        ? $"Interactive story mode started{(string.IsNullOrWhiteSpace(topic) ? "" : $" (topic: {topic})")}. " +
                          "Begin now: tell the opening chunk (a beat or two, matched to the mood), call tcode_stroke with a pattern matching the mood, " +
                          "then end with a question or decision point for {{ user }} and wait for their reply. " +
                          "The story context now contains the full rules."
                        : $"Story mode started{(string.IsNullOrWhiteSpace(topic) ? "" : $" (topic: {topic})")}. " +
                          "Begin now: tell the opening chunk (a beat or two, matched to the mood) and call tcode_stroke with a pattern matching the mood. " +
                          "After each chunk finishes being spoken you will be prompted again after a short pause - keep going until the story concludes, then call tcode_story with action \"stop\". " +
                          "The story context now contains the full rules."
                );

            case "pause":
                if (!Story.IsActive)
                    return new ChatToolCallResult("No story is currently in progress.");
                if (Story.IsPaused)
                    return new ChatToolCallResult("The story is already paused.");

                await PauseStoryAsync();
                return new ChatToolCallResult(
                    "Story paused and the device stopped. When {{ user }} indicates they want to continue, " +
                    "call tcode_story with action \"resume\" and pick the story up from where it left off."
                );

            case "resume":
                if (!Story.IsActive)
                    return new ChatToolCallResult("No story to resume.");
                if (!Story.IsPaused)
                    return new ChatToolCallResult("The story is already running.");

                await ResumeStoryAsync();
                return new ChatToolCallResult(
                    "Story resumed. Continue the story now from where it left off — the story so far is in the chat history. " +
                    "Call tcode_stroke with a pattern matching the current scene mood."
                );

            case "stop":
                if (!Story.IsActive)
                    return new ChatToolCallResult("No story is currently in progress.");

                await StopStoryAsync("the model ended the story");
                return new ChatToolCallResult($"Story mode ended. {tCodeService.DescribeDeviceState()}");

            default:
                return new ChatToolCallResult(
                    $"Unknown story action '{action}'. Use \"start\" or \"stop\".",
                    IsError: true
                );
        }
    }

    /// <summary>
    /// Stroke tool description, including the live list of enabled channels so
    /// the model knows the full range of motion available and is nudged to use
    /// more than one channel instead of defaulting to stroke alone.
    /// </summary>
    private string BuildStrokeToolDescription()
    {
        var motion = new List<string>();
        var switches = new List<string>();

        try
        {
            foreach (var channelKV in tCodeService.GetChannels())
            {
                var channel = channelKV.Value;
                if (!channel.Enabled)
                    continue;

                if (channel.IsSwitch)
                    switches.Add(channel.FullName);
                else
                    motion.Add(channel.FullName);
            }
        }
        catch
        {
            // Fall through with whatever we collected; the description stays usable.
        }

        var channelsText = "";
        if (motion.Count > 0)
            channelsText +=
                $"Motion channels (range/position/speed/phase): {string.Join(", ", motion)}.";
        if (switches.Count > 0)
            channelsText +=
                (channelsText.Length > 0 ? " " : "") +
                $"Switch channels (position only, 0 = off / 100 = on): {string.Join(", ", switches)}.";

        return
            "Move the TCode device. ONLY use this after {{ user }} has clearly indicated they are ready AND the device is connected. " +
            (channelsText.Length > 0 ? $"This device has {channelsText} " : "") +
            "The primary motion channel is the backbone; the other active channels exist to layer on top of it for texture. Combine them when it fits the moment and vary the mix and intensity over time — don't ignore them, and don't lean on the backbone alone. " +
            "Each motion channel also takes a phase (0-100): 0 = the channel runs on its own speed, independent of the stroke (its Speed applies). Any other value locks the channel to the stroke's rhythm — its Speed is then ignored — and sets where its oscillation sits relative to the stroke's cycle: 25 = a quarter cycle behind, 50 = exactly opposite (peaks when the stroke is at its middle), 75 = three quarters behind. Use a non-zero phase to make layered channels interlock with the stroke instead of moving in lockstep — e.g. a twist at phase 50 counter-rotates as the stroke thrusts. " +
            "To HOLD a channel at a specific spot instead of oscillating it, set its range to 0 and choose the position — e.g. strokeRange 0 with a high strokePosition holds the stroke at the top while pitch/twist/roll keep moving.";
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

                arguments.Add(new FunctionArgumentDefinition
                {
                    Name = channel.PhaseName,
                    Description = $"{channel.PhaseDescription} (0-100).",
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

    /// <summary>
    /// Manual user commands. The user can type commands like "/tcode stop" directly
    /// in the chat; they are executed on the device immediately and replaced with a
    /// short note the character can read and react to naturally.
    /// </summary>
    public async ValueTask<string> ProcessInboundTextAsync(
        InboundTextSource source,
        string text,
        CancellationToken cancellationToken
    )
    {
        if (source.Kind != InboundTextKind.Message)
            return text;

        var trimmed = text.Trim();

        // Accept several prefixes in case the client intercepts "/" as a command:
        // "/tcode stop", "!tcode stop", "#tcode stop" or even bare "tcode stop".
        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return text;

        var first = parts[0].TrimStart('/', '!', '#').ToLowerInvariant();
        if (first != "tcode")
            return text;

        var command = parts.Length > 1 ? parts[1].ToLowerInvariant() : "";

        string outcome;
        try
        {
            switch (command)
            {
                case "stop":
                    tCodeService.HandleStop();
                    outcome = "the user manually stopped the device";
                    break;

                case "connect":
                    await tCodeService.Connect();
                    outcome = tCodeService.IsConnected()
                        ? "the user manually connected to the device"
                        : "the user tried to connect but the device is not reachable";
                    break;

                case "disconnect":
                    await tCodeService.Disconnect();
                    outcome = "the user manually disconnected from the device";
                    break;

                case "pattern" when parts.Length >= 5
                    && int.TryParse(parts[2], out var range)
                    && int.TryParse(parts[3], out var position)
                    && int.TryParse(parts[4], out var speed):
                {
                    // Optional 4th argument: phase offset (0-100), default 0.
                    var phase = 0;
                    if (parts.Length >= 6)
                        int.TryParse(parts[5], out phase);
                    tCodeService.HandlePattern(range, position, speed, phase);
                    outcome = phase != 0
                        ? $"the user manually changed the stroke pattern (range {range}, position {position}, speed {speed}, phase {phase})"
                        : $"the user manually changed the stroke pattern (range {range}, position {position}, speed {speed})";
                    break;
                }

                case "story" when parts.Length >= 3:
                    outcome = await HandleStoryCommand(parts[2..]);
                    break;

                default:
                    outcome = "the user typed an unknown /tcode command. Valid commands: stop, connect, disconnect, pattern <range> <position> <speed> [phase], story on [interactive] [topic], story off";
                    break;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Manual /tcode command failed");
            outcome = "the user's manual device command failed";
        }

        logger.LogInformation("Manual command '{Command}': {Outcome}", command, outcome);

        // Replace the raw command with a note the model sees as the user's message,
        // so it can react naturally instead of reading "/tcode stop".
        return $"({outcome}.)";
    }

    /// <summary>
    /// Handle the "tcode story on/off/pause/resume" manual command. Tokens after
    /// the command: on|start [interactive] [topic...] | pause | resume | off|stop|end.
    /// </summary>
    private async Task<string> HandleStoryCommand(string[] tokens)
    {
        var verb = tokens[0].ToLowerInvariant();

        if (verb is "on" or "start")
        {
            // "on" while a story is paused resumes it instead of starting over.
            if (Story.IsActive && Story.IsPaused)
            {
                await ResumeStoryAsync();
                return "the user manually resumed the paused story - continue it now from where it left off";
            }

            if (Story.IsActive)
                return "a story is already in progress";

            var interactive = tokens.Any(t => t.Equals("interactive", StringComparison.OrdinalIgnoreCase));
            var topicTokens = tokens.Where(t => !t.Equals("interactive", StringComparison.OrdinalIgnoreCase));
            var topic = string.Join(' ', topicTokens);

            await StartStoryAsync(string.IsNullOrWhiteSpace(topic) ? null : topic, interactive);

            return interactive
                ? "the user manually started an interactive story - begin it now, ending each chunk with a question or decision point and waiting for their reply"
                : $"the user manually started a story{(string.IsNullOrWhiteSpace(topic) ? "" : $" about: {topic}")} - begin it now";
        }

        if (verb is "pause")
        {
            if (!Story.IsActive)
                return "there was no story in progress";
            if (Story.IsPaused)
                return "the story is already paused";

            await PauseStoryAsync();
            return "the user manually paused the story - acknowledge the break naturally and wait; do not continue the story until it is resumed";
        }

        if (verb is "resume")
        {
            if (!Story.IsActive)
                return "there was no story to resume";
            if (!Story.IsPaused)
                return "the story is already running";

            await ResumeStoryAsync();
            return "the user manually resumed the story - continue it now from where it left off";
        }

        if (verb is "off" or "stop" or "end")
        {
            if (!Story.IsActive)
                return "there was no story in progress";

            await StopStoryAsync("the user ended the story manually");
            return "the user manually ended story mode";
        }

        return "usage: tcode story on [interactive] [topic] | pause | resume | off";
    }

    public async ValueTask DisposeAsync()
    {
        tCodeService.StateChanged -= OnDeviceStateChanged;

        // Stop the story heartbeat before tearing the device down.
        _storyEngine?.Dispose();

        // Chat is ending: stop any movement and release the device so it
        // doesn't keep running (or stay connected) after the conversation.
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
    }
}