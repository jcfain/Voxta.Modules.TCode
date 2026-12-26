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
using Voxta.Modules.TCode.Models;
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
    PatternMemoryStore patternMemory,
    PreferenceMemoryStore preferenceMemory,
    ILogger<TCodeChatAugmentationInstance> logger
) : IToolsChatAugmentation, IContextAugmentation, IChatInboundTextAugmentation, IChatScriptEventsAugmentation
{
    public ServiceTypes[] GetRequiredServiceTypes() => [];
    
    public IToolPermissionGrantWriter? GrantWriter => null;

    /// <summary>
    /// True if this chat's activation was the one that started the device
    /// runtime (the first chat with the TCode augmentation active). The
    /// runtime is reference-counted across chats: the first activation
    /// starts the update loop and connects the device, and the last
    /// deactivation stops the loop and resets the device state (see
    /// <see cref="TCodeService.ReleaseAsync"/>).
    /// </summary>
    private readonly bool _startedDeviceRuntime = tCodeService.Acquire();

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
        // A new story supersedes any pending deferred device stop from a
        // previous story, so cancel it before starting.
        Story.CancelDeferredDeviceStop();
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

        // Stop the story state immediately, but defer the device stop so the
        // final chunk's text can finish printing (or its speech finish) before
        // the motion cuts out. With speech disabled the device would otherwise
        // stop the instant the model finishes generating the ending.
        _ = Story.StopAndDeferDeviceStopAsync(() =>
        {
            tCodeService.HandleStop();
            return Task.CompletedTask;
        });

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

    /// <summary>
    /// Pause an active story because the device connection dropped (for any
    /// reason — unexpected link loss, or a deliberate disconnect). The story
    /// state (topic, chunk count) is kept so it can be resumed later, and the
    /// model is told to let {{ user }} know the story is on hold.
    /// </summary>
    private async Task PauseStoryForDisconnectAsync()
    {
        Story.Pause();
        tCodeService.HandleStop();
        await PushContextAsync();
        logger.LogInformation(
            "Story mode paused because the device disconnected (session {SessionId})",
            session.SessionId
        );

        try
        {
            await session.SendSecretAsync(
                "The TCode device disconnected, so the story has been paused and the device stopped. " +
                "Let {{ user }} know the story is on hold — they can continue it any time by asking " +
                "(you'll call tcode_story with action \"resume\"), but do NOT move the device for story " +
                "purposes while it is disconnected.",
                cancellationToken: session.Abort
            );
            await session.TriggerReplyAsync(session.Abort);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to announce story pause on disconnect");
        }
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
        // SpeechComplete must reach the engine even after the story has stopped so
        // a deferred device stop (waiting for the final message to finish printing)
        // can fire. Other events are only tracked while a story is actually
        // running; don't create the engine just because events arrived.
        if (e is not SpeechCompleteActionScriptEvent && _storyEngine is not { IsActive: true })
            return Task.CompletedTask;

        switch (e)
        {
            case SpeechStartActionScriptEvent:
                _storyEngine?.OnSpeechStart();
                break;

            case GeneratingCompleteActionScriptEvent:
                _storyEngine?.OnGeneratingComplete();
                break;

            case SpeechCompleteActionScriptEvent:
                _storyEngine?.OnSpeechComplete();
                break;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// This chat's saved patterns, loaded once from Voxta's memory store when
    /// the chat starts and kept in sync by save/delete. Null until the first
    /// load completes; BuildStates reads the cache so context building stays
    /// synchronous.
    /// </summary>
    private List<SavedPattern>? _savedPatterns;

    /// <summary>
    /// The one-shot load task, so concurrent callers (chat-start warm-up and
    /// an early device-state push) share a single read instead of racing.
    /// </summary>
    private Task? _patternsLoadTask;

    private Task EnsurePatternsLoadedAsync()
    {
        if (!tCodeService.PatternMemoryEnabled)
            return Task.CompletedTask;

        return _patternsLoadTask ??= LoadPatternsOnceAsync();
    }

    private async Task LoadPatternsOnceAsync()
    {
        var (userId, characterId) = MemoryScope;
        if (userId == Guid.Empty || characterId == Guid.Empty)
            return;

        var loaded = await patternMemory.LoadAsync(userId, characterId);

        // A save may have landed while this load was in flight; keep anything
        // the cache gained in the meantime (UpdatePatternCache) on top of the
        // loaded list instead of letting it be overwritten.
        if (_savedPatterns == null)
        {
            _savedPatterns = loaded;
            return;
        }

        foreach (var pattern in loaded)
        {
            if (!_savedPatterns.Any(p => p.Name.Equals(pattern.Name, StringComparison.OrdinalIgnoreCase)))
                _savedPatterns.Add(pattern);
        }
    }

    /// <summary>
    /// This user's saved preference notes (e.g. "likes twist and pitch"), loaded
    /// once from Voxta's memory store when the chat starts and kept in sync by
    /// save/delete. Unlike patterns, these are per user and shared across all
    /// characters, because physical preferences belong to the user. Null until
    /// the first load completes; BuildStates reads the cache so context building
    /// stays synchronous.
    /// </summary>
    private List<SavedPreference>? _savedPreferences;

    /// <summary>
    /// The one-shot load task, so concurrent callers share a single read instead
    /// of racing.
    /// </summary>
    private Task? _preferencesLoadTask;

    private Task EnsurePreferencesLoadedAsync()
    {
        if (!tCodeService.PatternMemoryEnabled)
            return Task.CompletedTask;

        return _preferencesLoadTask ??= LoadPreferencesOnceAsync();
    }

    private async Task LoadPreferencesOnceAsync()
    {
        var userId = AccountUserId;
        if (userId == Guid.Empty)
            return;

        var loaded = await preferenceMemory.LoadAsync(userId);

        // A save may have landed while this load was in flight; keep anything
        // the cache gained in the meantime on top of the loaded list.
        if (_savedPreferences == null)
        {
            _savedPreferences = loaded;
            return;
        }

        foreach (var note in loaded)
        {
            if (!_savedPreferences.Any(p => p.Name.Equals(note.Name, StringComparison.OrdinalIgnoreCase)))
                _savedPreferences.Add(note);
        }
    }

    /// <summary>
    /// Register the device state context at chat start and keep it in sync
    /// with connection changes for the rest of the chat.
    /// </summary>
    public IEnumerable<ClientUpdateContextMessage> RegisterChatContext()
    {
        _lastKnownConnected = tCodeService.IsConnected();
        tCodeService.StateChanged += OnDeviceStateChanged;

        // Patterns and preferences load from Voxta's memory store a little after
        // chat start; re-push the context once they arrive so tcode_patterns and
        // tcode_user_preferences show up.
        if (tCodeService.PatternMemoryEnabled)
            _ = WarmMemoryAsync();

        return [BuildContextMessage()];
    }

    private async Task WarmMemoryAsync()
    {
        try
        {
            await EnsurePatternsLoadedAsync();
            await EnsurePreferencesLoadedAsync();
            await PushContextAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to warm saved-pattern/preference memory");
        }
    }

    private bool _lastKnownConnected;

    private void OnDeviceStateChanged(object? sender, EventArgs e)
    {
        var isConnected = tCodeService.IsConnected();
        var wasConnected = _lastKnownConnected;
        _lastKnownConnected = isConnected;

        // Fire-and-forget: push the updated state so the model sees it on the next turn.
        _ = PushContextAsync();

        // A running story goes on hold whenever the device connection drops —
        // whether the link was lost unexpectedly or the disconnect was
        // deliberate (tcode_disconnect / 'tcode disconnect'). The story's whole
        // point is device movement, and it resumes when the connection is back.
        if (wasConnected && !isConnected)
        {
            if (_storyEngine is { IsActive: true, IsPaused: false })
            {
                _ = PauseStoryForDisconnectAsync();
            }
            else if (!tCodeService.DisconnectWasRequested)
            {
                // Unexpected disconnect with no story running: let the character
                // know right away and have it react, instead of waiting for the
                // user's next message.
                _ = ReactToUnexpectedDisconnectAsync();
            }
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
            // Make sure the pattern and preference caches are filled before
            // building states, so an early push (e.g. a device-state change
            // right after chat start) doesn't race the chat-start warm-up.
            await EnsurePatternsLoadedAsync();
            await EnsurePreferencesLoadedAsync();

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

        // Live view of the motion actually running right now, in stroke-tool value
        // space, so the model can evolve from the real current pattern instead of
        // replaying a transition it remembers from history.
        var motionText = tCodeService.DescribeCurrentMotion();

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
                    "- {{ user }} can also control the device directly with manual commands: tcode help, tcode stop, tcode connect [<name>], tcode disconnect, tcode devices, tcode pattern <range> <position> <speed> [phase], tcode pattern save <name>, tcode story on [interactive] [topic], tcode story pause, tcode story resume, tcode story off (they may be prefixed with / ! or #). 'tcode connect <name>' switches to another configured device and 'tcode devices' lists them; 'tcode help' shows the full command list — when the user asks for help, relay that list naturally. When one of these appears, react to it naturally in your reply."
            },
            new()
            {
                Name = "tcode_current_motion",
                Text =
                    $"**Current device motion (live):** {motionText}.\n" +
                    "- This is what the device is doing right now, in stroke-tool values. Evolve from THIS — never replay a transition you've already made or re-issue values that are already running.\n" +
                    "- If it says \"at rest\" or \"disconnected\", set a fresh pattern when the moment calls for motion; otherwise shift genuinely (speed/range/position/phase) rather than restating the same numbers."
            }
        };

        if (tCodeService.PatternMemoryEnabled)
        {
            // Teach the model the save/recall loop whenever memory is on, even
            // before any pattern exists. (states[1] is the protocol context.)
            states[1].Text +=
                "\n- Pattern memory is ON: when {{ user }} says they like a pattern or asks you to save/remember one, call tcode_save_pattern with a short name — the current motion is snapshotted automatically and the pattern comes back in the tcode_patterns context in future sessions. When {{ user }} asks for a saved pattern by name or description, apply it with tcode_stroke using the exact values listed there. Never mention the memory system itself; just use it naturally." +
                "\n- User preferences are ON: when {{ user }} tells you what they like or dislike about the device (e.g. \"I like twist and pitch\", \"I prefer slow strokes\", \"don't stroke the tip\"), call tcode_save_preference to record it as a short note. These notes apply across ALL characters and come back in the tcode_user_preferences context in every future session — factor them into how you move the device. When {{ user }} corrects or updates a preference, save it again under the same name to replace it; delete an outdated one with tcode_delete_preference. Never mention the memory system itself; just use it naturally.";

            var patterns = _savedPatterns ?? [];
            if (patterns.Count > 0)
            {
                states.Add(new ContextDefinition
                {
                    Name = "tcode_patterns",
                    Text = BuildPatternsContext(patterns)
                });
            }

            var preferences = _savedPreferences ?? [];
            if (preferences.Count > 0)
            {
                states.Add(new ContextDefinition
                {
                    Name = "tcode_user_preferences",
                    Text = BuildPreferencesContext(preferences)
                });
            }
        }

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
        var tools = new List<ChatTool>
        {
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
                "Start or stop story mode. Call this whenever {{ user }} asks for a story in any words ('tell me a story', 'story mode', 'something interactive', 'tell me a story about ...'). Asking for a story is {{ user }}'s consent to device movement during the story. In story mode you narrate in short chunks and call tcode_stroke to match the scene's rhythm — you can call it more than once as the story's texture evolves. A continuous story ends ONLY when you call this tool with action \"stop\" as the final tool call in your concluding reply.",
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
                        Name = "topic",
                        Description = "Optional story topic or premise from {{ user }} (e.g. \"a space adventure\"). Omit to invent one yourself.",
                        Type = FunctionArgumentType.String,
                        Required = false,
                    },
                    new FunctionArgumentDefinition
                    {
                        Name = "interactive",
                        Description = "Set true for an INTERACTIVE story: each chunk ends with a question or decision point and the story waits for {{ user }} to reply before continuing. Leave false (default) for a CONTINUOUS story that flows on its own, chunk after chunk, without waiting. Only set true if {{ user }} explicitly asks for an interactive / choose-your-own story.",
                        Type = FunctionArgumentType.Boolean,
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
        };

        // Pattern memory tools only exist when the user has enabled them in the
        // module settings — nothing is offered (or stored) when it is off.
        if (tCodeService.PatternMemoryEnabled)
        {
            tools.Add(new ChatTool(
                TCodeConstants.SavePatternToolName,
                "Save the device's CURRENT motion pattern to {{ user }}'s memory for this character, so it can be recalled in future sessions. " +
                "Call this when {{ user }} says they like or enjoy a pattern, or asks you to save/remember one — the pattern being applied (or last applied) is snapshotted automatically, you don't pass the values. " +
                "Give it a short memorable name and a few keywords that would bring it to mind later.",
                ChatToolSchema.FromArguments(
                [
                    new FunctionArgumentDefinition
                    {
                        Name = "name",
                        Description = "Short memorable name for the pattern, e.g. \"slow deep twist\" or \"teasing edges\".",
                        Type = FunctionArgumentType.String,
                        Required = true,
                    },
                    new FunctionArgumentDefinition
                    {
                        Name = "keywords",
                        Description = "Comma-separated words that should bring this pattern to mind, e.g. \"slow, deep, twist, teasing\". Optional.",
                        Type = FunctionArgumentType.String,
                        Required = false,
                    },
                    new FunctionArgumentDefinition
                    {
                        Name = "description",
                        Description = "One short line describing the feel of the pattern, e.g. \"long slow strokes with a counter-rotating twist\". Optional.",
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
            });

            tools.Add(new ChatTool(
                TCodeConstants.DeletePatternToolName,
                "Delete a saved motion pattern from {{ user }}'s memory for this character. Use when {{ user }} asks to forget a pattern, or no longer wants one kept.",
                ChatToolSchema.FromArguments(
                [
                    new FunctionArgumentDefinition
                    {
                        Name = "name",
                        Description = "The name of the saved pattern to delete, exactly as it was saved.",
                        Type = FunctionArgumentType.String,
                        Required = true,
                    },
                ]),
                TCodeConstants.ContextKey
            )
            {
                AugmentationKey = TCodeConstants.AugmentationKey,
                Permission = ToolPermissionClass.Act,
                Display = ToolDisplayMode.Pill,
            });

            tools.Add(new ChatTool(
                TCodeConstants.SavePreferenceToolName,
                "Save or update a free-form note about what {{ user }} likes or dislikes, so you remember it across ALL characters and future sessions. " +
                "Call this whenever {{ user }} expresses a preference about the device (e.g. \"I like twist and pitch\", \"I prefer slow strokes\", \"don't stroke the tip\"). " +
                "Give it a short name and a concise note. Saving again under the same name replaces the old note.",
                ChatToolSchema.FromArguments(
                [
                    new FunctionArgumentDefinition
                    {
                        Name = "name",
                        Description = "Short key for the preference, e.g. \"twist\" or \"stroking the tip\". Reuse the same name to update an existing note.",
                        Type = FunctionArgumentType.String,
                        Required = true,
                    },
                    new FunctionArgumentDefinition
                    {
                        Name = "note",
                        Description = "The preference in a concise sentence, e.g. \"{{ user }} likes twist and pitch combined with slow strokes.\"",
                        Type = FunctionArgumentType.String,
                        Required = true,
                    },
                ]),
                TCodeConstants.ContextKey
            )
            {
                AugmentationKey = TCodeConstants.AugmentationKey,
                Permission = ToolPermissionClass.Act,
                Display = ToolDisplayMode.Pill,
            });

            tools.Add(new ChatTool(
                TCodeConstants.DeletePreferenceToolName,
                "Delete a saved user preference note. Use when {{ user }} asks to forget a preference, or a note is no longer accurate.",
                ChatToolSchema.FromArguments(
                [
                    new FunctionArgumentDefinition
                    {
                        Name = "name",
                        Description = "The name of the preference note to delete, exactly as it was saved.",
                        Type = FunctionArgumentType.String,
                        Required = true,
                    },
                ]),
                TCodeConstants.ContextKey
            )
            {
                AugmentationKey = TCodeConstants.AugmentationKey,
                Permission = ToolPermissionClass.Act,
                Display = ToolDisplayMode.Pill,
            });
        }

        return ValueTask.FromResult<IReadOnlyList<ChatTool>>(tools);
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

                case TCodeConstants.SavePatternToolName:
                    return await HandleSavePattern(arguments);

                case TCodeConstants.DeletePatternToolName:
                    return await HandleDeletePattern(arguments);

                case TCodeConstants.SavePreferenceToolName:
                    return await HandleSavePreference(arguments);

                case TCodeConstants.DeletePreferenceToolName:
                    return await HandleDeletePreference(arguments);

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
    /// Handles all dynamic channel arguments of the selected device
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

        // Log the RAW tool-call arguments so it's possible to see exactly what
        // the model sent (e.g. whether it omitted position on secondary
        // channels, which the tool description explicitly allows).
        logger.LogInformation(
            "Stroke tool called with raw arguments: {Arguments}",
            args.GetRawText()
        );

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

            // Regular channels have range, position, speed, and phase.
            // Include the channel if ANY of these parameters is provided —
            // the service fills in sensible defaults (last range, center
            // position, etc.) for anything the model omits. Requiring both
            // range AND position (as before) prevented the model from
            // changing a channel's speed or phase without re-stating the
            // range, which meant non-primary channels never moved.
            bool hasAny = false;
            if (args.TryGetProperty(channel.RangeName, out var rangeProp)
                && int.TryParse(rangeProp.ToString(), out _))
            {
                strokeArgs[channel.RangeName] = rangeProp.ToString();
                hasAny = true;
            }
            if (args.TryGetProperty(channel.PositionName, out var positionProp)
                && int.TryParse(positionProp.ToString(), out _))
            {
                strokeArgs[channel.PositionName] = positionProp.ToString();
                hasAny = true;
            }
            if (args.TryGetProperty(channel.SpeedName, out var speedProp)
                && int.TryParse(speedProp.ToString(), out _))
            {
                strokeArgs[channel.SpeedName] = speedProp.ToString();
                hasAny = true;
            }
            if (args.TryGetProperty(channel.PhaseName, out var phaseProp)
                && int.TryParse(phaseProp.ToString(), out _))
            {
                strokeArgs[channel.PhaseName] = phaseProp.ToString();
                hasAny = true;
            }
            if (hasAny)
                moved.Add(channel.FullName);
        }

        logger.LogInformation(
            "Stroke parsed channel arguments: {Parsed} (channels moved: {Moved})",
            strokeArgs.Count > 0
                ? string.Join(", ", strokeArgs.Select(kv => $"{kv.Key}={kv.Value}"))
                : "(none)",
            moved.Count > 0 ? string.Join(", ", moved) : "(none)"
        );

        if (strokeArgs.Count == 0)
            return new ChatToolCallResult(
                "No valid channel parameters were provided for stroke. Provide range/position/speed for the channel you want to move (e.g. strokeRange, strokePosition, strokeSpeed).",
                IsError: true
            );

        tCodeService.HandleStroke(strokeArgs);

        // Refresh the live-motion context so the next generation sees the
        // end-state of this call (mid-generation pushes don't affect the running
        // generation, which is exactly what we want for evolving forward).
        _ = PushContextAsync();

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
                          "Begin now: tell the opening chunk (a beat or two, matched to the mood) and call tcode_stroke to set the motion for it. " +
                          "then end with a question or decision point for {{ user }} and wait for their reply. " +
                          "The story context now contains the full rules."
                        : $"Story mode started{(string.IsNullOrWhiteSpace(topic) ? "" : $" (topic: {topic})")}. " +
                          "Begin now: tell the opening chunk (a beat or two, matched to the mood) and call tcode_stroke to set the motion for it. " +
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
                    "Call tcode_stroke to set or shift the motion for this chunk as the scene calls for it."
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
    /// The account that owns this chat — the id Voxta's storage is keyed by
    /// (IUserContexts.ForUserAsync, memory books, memory items). NOT
    /// session.User.Id: that is the handle of the chat's user profile
    /// (ProfileSettings), a different id space, and ForUserAsync rejects it
    /// with "No user {id}".
    /// </summary>
    private Guid AccountUserId =>
        session.Chat.UserId != Guid.Empty
            ? session.Chat.UserId
            : session.Auth.UserId;

    /// <summary>
    /// This chat's memory scope: the account that owns the chat and the
    /// character the patterns are saved for. Patterns live per user per
    /// character.
    /// </summary>
    private (Guid UserId, Guid CharacterId) MemoryScope =>
        (AccountUserId, session.MainCharacter?.Id ?? Guid.Empty);

    /// <summary>
    /// Snapshot the currently applied pattern and save it under a name, so it
    /// can be recalled in future sessions with this character.
    /// </summary>
    private async ValueTask<ChatToolCallResult> HandleSavePattern(JsonElement? arguments)
    {
        if (!tCodeService.PatternMemoryEnabled)
            return new ChatToolCallResult(
                "Pattern memory is disabled in the TCode module settings; nothing was saved.",
                IsError: true);

        if (arguments is not { ValueKind: JsonValueKind.Object } args)
            return new ChatToolCallResult("Invalid arguments for save_pattern.", IsError: true);

        var name = args.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
            ? nameProp.GetString()?.Trim() ?? ""
            : "";
        if (name.Length == 0)
            return new ChatToolCallResult(
                "A name is required for the pattern (e.g. \"slow deep twist\").",
                IsError: true);

        var keywords = args.TryGetProperty("keywords", out var keywordsProp)
            && keywordsProp.ValueKind == JsonValueKind.String
            ? (keywordsProp.GetString() ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList()
            : [];

        var description = args.TryGetProperty("description", out var descProp)
            && descProp.ValueKind == JsonValueKind.String
            ? descProp.GetString()?.Trim() ?? ""
            : "";

        var snapshot = tCodeService.SnapshotPattern();
        if (snapshot.Count == 0)
            return new ChatToolCallResult(
                "No pattern is currently applied, so there is nothing to save. " +
                "Apply the pattern with tcode_stroke first, then save it.",
                IsError: true);

        var (userId, characterId) = MemoryScope;
        var pattern = new SavedPattern
        {
            Name = name,
            Keywords = keywords,
            Description = description,
            Channels = snapshot,
        };

        if (!await patternMemory.AddAsync(userId, characterId, pattern, session.SessionId))
            return new ChatToolCallResult(
                "Could not save the pattern (storage error — check the server log).",
                IsError: true);

        // Keep this chat's cache in sync and refresh the context, so the new
        // pattern shows up in tcode_patterns right away.
        UpdatePatternCache(pattern);
        await PushContextAsync();

        return new ChatToolCallResult(
            $"Saved pattern \"{name}\" ({RenderPattern(snapshot)}). " +
            "It will be listed in the tcode_patterns context in future sessions with this character."
        );
    }

    /// <summary>
    /// Delete a saved pattern by name.
    /// </summary>
    private async ValueTask<ChatToolCallResult> HandleDeletePattern(JsonElement? arguments)
    {
        if (!tCodeService.PatternMemoryEnabled)
            return new ChatToolCallResult(
                "Pattern memory is disabled in the TCode module settings.",
                IsError: true);

        if (arguments is not { ValueKind: JsonValueKind.Object } args)
            return new ChatToolCallResult("Invalid arguments for delete_pattern.", IsError: true);

        var name = args.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
            ? nameProp.GetString()?.Trim() ?? ""
            : "";
        if (name.Length == 0)
            return new ChatToolCallResult(
                "The name of the pattern to delete is required.",
                IsError: true);

        var (userId, characterId) = MemoryScope;
        if (!await patternMemory.DeleteAsync(userId, characterId, name))
            return new ChatToolCallResult(
                $"No saved pattern named \"{name}\" was found.",
                IsError: true);

        _savedPatterns?.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        await PushContextAsync();

        return new ChatToolCallResult($"Deleted saved pattern \"{name}\".");
    }

    /// <summary>
    /// Save or update a free-form preference note about the user. Notes are per
    /// user and shared across all characters, so they shape device motion no
    /// matter which character is active.
    /// </summary>
    private async ValueTask<ChatToolCallResult> HandleSavePreference(JsonElement? arguments)
    {
        if (!tCodeService.PatternMemoryEnabled)
            return new ChatToolCallResult(
                "Pattern memory is disabled in the TCode module settings; nothing was saved.",
                IsError: true);

        if (arguments is not { ValueKind: JsonValueKind.Object } args)
            return new ChatToolCallResult("Invalid arguments for save_preference.", IsError: true);

        var name = args.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
            ? nameProp.GetString()?.Trim() ?? ""
            : "";
        if (name.Length == 0)
            return new ChatToolCallResult(
                "A name is required for the preference (e.g. \"twist\" or \"stroking the tip\").",
                IsError: true);

        var note = args.TryGetProperty("note", out var noteProp) && noteProp.ValueKind == JsonValueKind.String
            ? noteProp.GetString()?.Trim() ?? ""
            : "";
        if (note.Length == 0)
            return new ChatToolCallResult(
                "A note is required describing the preference (e.g. \"likes twist and pitch\").",
                IsError: true);

        var userId = AccountUserId;
        if (userId == Guid.Empty)
            return new ChatToolCallResult(
                "Could not determine the current user, so the preference was not saved.",
                IsError: true);

        var preference = new SavedPreference
        {
            Name = name,
            Note = note,
        };

        if (!await preferenceMemory.AddAsync(userId, preference, session.SessionId))
            return new ChatToolCallResult(
                "Could not save the preference (storage error — check the server log).",
                IsError: true);

        // Keep this chat's cache in sync and refresh the context, so the note
        // shows up in tcode_user_preferences right away.
        UpdatePreferenceCache(preference);
        await PushContextAsync();

        return new ChatToolCallResult(
            $"Saved preference \"{name}\": {note}. " +
            "It will be listed in the tcode_user_preferences context in all future sessions and with every character."
        );
    }

    /// <summary>
    /// Delete a saved preference note by name.
    /// </summary>
    private async ValueTask<ChatToolCallResult> HandleDeletePreference(JsonElement? arguments)
    {
        if (!tCodeService.PatternMemoryEnabled)
            return new ChatToolCallResult(
                "Pattern memory is disabled in the TCode module settings.",
                IsError: true);

        if (arguments is not { ValueKind: JsonValueKind.Object } args)
            return new ChatToolCallResult("Invalid arguments for delete_preference.", IsError: true);

        var name = args.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
            ? nameProp.GetString()?.Trim() ?? ""
            : "";
        if (name.Length == 0)
            return new ChatToolCallResult(
                "The name of the preference to delete is required.",
                IsError: true);

        var userId = AccountUserId;
        if (userId == Guid.Empty || !await preferenceMemory.DeleteAsync(userId, name))
            return new ChatToolCallResult(
                $"No saved preference named \"{name}\" was found.",
                IsError: true);

        _savedPreferences?.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        await PushContextAsync();

        return new ChatToolCallResult($"Deleted saved preference \"{name}\".");
    }

    /// <summary>
    /// Keep this chat's preference cache in sync after a save: replace any
    /// existing entry with the same name (case-insensitive), then add.
    /// </summary>
    private void UpdatePreferenceCache(SavedPreference note)
    {
        _savedPreferences ??= [];
        _savedPreferences.RemoveAll(p => p.Name.Equals(note.Name, StringComparison.OrdinalIgnoreCase));
        _savedPreferences.Add(note);
    }

    /// <summary>
    /// The tcode_user_preferences context: every saved preference note about the
    /// user, so the model can factor them into how it moves the device in every
    /// session and with every character.
    /// </summary>
    private string BuildPreferencesContext(List<SavedPreference> preferences)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(
            "**{{ user }}'s preferences (memory)** — free-form notes about what {{ user }} likes or dislikes, kept for this user across all characters and sessions. " +
            "Factor these into how you move the device whenever it fits the moment. When {{ user }} states or changes a preference, save it with tcode_save_preference (reuse the name to update).\n"
        );

        foreach (var note in preferences)
        {
            sb.Append("- \"");
            sb.Append(note.Name);
            sb.Append("\": ");
            sb.Append(note.Note);
            sb.Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// Render a snapshot as the exact stroke-tool argument values, so the model
    /// can re-apply it verbatim (e.g. "strokeRange 60, strokePosition 70, ...").
    /// Channels that are no longer enabled on the device are skipped.
    /// </summary>
    private string RenderPattern(Dictionary<string, SavedChannelPattern> channels)
    {
        var byName = new Dictionary<string, Channel>(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in tCodeService.GetChannels().Values)
            if (channel.Enabled)
                byName[channel.FullName] = channel;

        var parts = new List<string>();
        foreach (var (name, values) in channels)
        {
            if (!byName.TryGetValue(name, out var channel))
                continue;

            var part = $"{channel.RangeName} {values.Range}, {channel.PositionName} {values.Position}, {channel.SpeedName} {values.Speed}";
            if (values.Phase != 0)
                part += $", {channel.PhaseName} {values.Phase}";
            parts.Add(part);
        }

        return string.Join(" | ", parts);
    }

    /// <summary>
    /// Keep this chat's pattern cache in sync after a save: replace any
    /// existing entry with the same name (case-insensitive), then add.
    /// </summary>
    private void UpdatePatternCache(SavedPattern pattern)
    {
        _savedPatterns ??= [];
        _savedPatterns.RemoveAll(p => p.Name.Equals(pattern.Name, StringComparison.OrdinalIgnoreCase));
        _savedPatterns.Add(pattern);
    }

    /// <summary>
    /// The tcode_patterns context: every saved pattern with the exact stroke
    /// tool values needed to re-apply it, so the model can recall patterns
    /// the user liked in earlier sessions.
    /// </summary>
    private string BuildPatternsContext(List<SavedPattern> patterns)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(
            "**Saved motion patterns (memory)** — patterns {{ user }} liked or asked you to remember, kept for this character across sessions. " +
            "When {{ user }} asks for one by name or describes it (\"do that slow deep thing again\"), apply it with tcode_stroke using the exact values listed. " +
            "When {{ user }} likes a pattern, offer to save it with tcode_save_pattern.\n"
        );

        foreach (var pattern in patterns)
        {
            sb.Append("- \"");
            sb.Append(pattern.Name);
            sb.Append('"');
            if (!string.IsNullOrWhiteSpace(pattern.Description))
            {
                sb.Append(" (");
                sb.Append(pattern.Description);
                sb.Append(')');
            }
            sb.Append(": ");
            sb.Append(RenderPattern(pattern.Channels));
            sb.Append('\n');
        }

        return sb.ToString();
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
            "To HOLD a channel at a specific spot instead of oscillating it, set its range to 0 and choose the position — e.g. strokeRange 0 with a high strokePosition holds the stroke at the top while pitch/twist/roll keep moving. " +
            "Position is OPTIONAL for motion channels: if you give a channel a range and speed but leave position out, it keeps oscillating around wherever it last was (or the center, 50, if it has never moved) — so you only need to pass position when you actually want to shift a channel's center. You can drive a channel with just range + speed.";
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
                    Description = $"{channel.PositionDescription} (0-100). Optional: omit it to keep oscillating around the channel's last position (or the center, 50, if it has never moved).",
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

        // A real user message means an interactive story is NOT stalled (the
        // user is actively participating), so reset the stall watchdog. This is
        // a no-op unless an interactive story is active.
        _storyEngine?.NotifyUserInput();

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
            // MAINTENANCE: the command list is duplicated in three places that
            // must be kept in sync when adding, changing, or removing a command:
            //   1. this switch (the command itself),
            //   2. BuildHelpText() below (shown by "/tcode help" and after an
            //      unknown command), and
            //   3. the "Chat commands" section of README.md.
            // The tcode_protocol context in BuildStates() also enumerates the
            // manual commands for the model — update it too.
            switch (command)
            {
                case "stop":
                    tCodeService.HandleStop();
                    outcome = "the user manually stopped the device";
                    break;

                case "connect":
                    if (parts.Length >= 3)
                    {
                        // "/tcode connect <name>" — switch to another configured
                        // device. Names may contain spaces, so everything after
                        // the command is taken as the name.
                        var targetName = string.Join(' ', parts[2..]).Trim();
                        var switched = await tCodeService.SwitchDevice(targetName);
                        outcome = switched
                            ? $"the user manually switched to the device \"{targetName}\" and reconnected"
                            : $"the user tried to switch to a device named \"{targetName}\" but no device with that name is configured (see /tcode devices)";
                    }
                    else
                    {
                        await tCodeService.Connect();
                        outcome = tCodeService.IsConnected()
                            ? "the user manually connected to the device"
                            : "the user tried to connect but the device is not reachable";
                    }
                    break;

                case "devices":
                case "list":
                    var deviceNames = tCodeService.GetDeviceNames();
                    var currentDeviceName = tCodeService.GetSelectedDevice().Name;
                    var joinedDeviceNames = string.Join(", ", deviceNames);
                    outcome = deviceNames.Count > 0
                        ? $"the configured TCode devices are: {joinedDeviceNames}; the active device is \"{currentDeviceName}\". Use /tcode connect <name> to switch."
                        : "no TCode devices are configured yet (add them in the TCode module settings)";
                    break;

                case "help":
                    // The user wants the command list itself, so the note hands
                    // the full text to the model to relay verbatim.
                    outcome = $"the user asked for the TCode command list — relay it to them exactly as follows:\n{BuildHelpText()}";
                    break;

                case "disconnect":
                    await tCodeService.Disconnect();
                    outcome = "the user manually disconnected from the device";
                    break;

                case "pattern" when parts.Length >= 4
                    && parts[2].Equals("save", StringComparison.OrdinalIgnoreCase):
                {
                    // "tcode pattern save <name...>" — snapshot the current
                    // motion under a user-chosen name.
                    var patternName = string.Join(' ', parts[3..]).Trim();
                    if (!tCodeService.PatternMemoryEnabled || patternName.Length == 0)
                    {
                        outcome = tCodeService.PatternMemoryEnabled
                            ? "the user tried to save a pattern without naming it (usage: tcode pattern save <name>)"
                            : "the user tried to save a pattern but pattern memory is disabled in the TCode module settings";
                        break;
                    }

                    var snapshot = tCodeService.SnapshotPattern();
                    if (snapshot.Count == 0)
                    {
                        outcome = "the user tried to save a pattern but no motion is currently applied";
                        break;
                    }

                    var (saveUserId, saveCharacterId) = MemoryScope;
                    var savedPattern = new SavedPattern
                    {
                        Name = patternName,
                        Channels = snapshot,
                    };
                    var saved = await patternMemory.AddAsync(
                        saveUserId, saveCharacterId, savedPattern, session.SessionId
                    );
                    if (saved)
                        UpdatePatternCache(savedPattern);
                    outcome = saved
                        ? $"the user manually saved the current motion pattern as \"{patternName}\" ({RenderPattern(snapshot)}) — acknowledge it naturally and keep it in mind for later"
                        : "the user tried to save a pattern but saving failed (check the server log)";
                    break;
                }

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
                    // Like a Linux command: report the unknown command, then
                    // print the usage (the full help text) right after it.
                    outcome = $"the user typed an unknown /tcode command.\n{BuildHelpText()}";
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

    /// <summary>
    /// The full command list shown by "/tcode help": the manual commands the
    /// user can type, plus the AI tools the character can call on their behalf
    /// (so the user knows what to ask for in natural words). Memory tools are
    /// only listed when pattern memory is enabled, matching what the AI is
    /// actually offered.
    /// Keep in sync with the command switch in ProcessInboundTextAsync and the
    /// "Chat commands" section of README.md (see the MAINTENANCE note there).
    /// </summary>
    private string BuildHelpText()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("**TCode commands**\n");

        sb.Append(
            "Manual commands (type them in chat; the / ! # prefix is optional):\n" +
            "- `tcode help` — show this list\n" +
            "- `tcode stop` — stop all movement immediately\n" +
            "- `tcode connect` — connect to the active device\n" +
            "- `tcode connect <name>` — switch to another configured device and connect\n" +
            "- `tcode disconnect` — disconnect from the device\n" +
            "- `tcode devices` — list the configured devices and the active one\n" +
            "- `tcode pattern <range> <position> <speed> [phase]` — set the motion directly (values 0-100)\n" +
            "- `tcode pattern save <name>` — save the current motion as a named pattern\n" +
            "- `tcode story on [interactive] [topic]` — start story mode (interactive adds questions/decision points)\n" +
            "- `tcode story pause` / `tcode story resume` — pause or continue a story\n" +
            "- `tcode story off` — end story mode\n"
        );

        sb.Append(
            "AI commands — just ask in natural words and the character will act:\n" +
            "- \"move/teasing/slow down...\" — the character drives the device (tcode_stroke)\n" +
            "- \"stop/pause\" — stops everything immediately (tcode_stop)\n" +
            "- \"connect/disconnect\" — the character connects or disconnects (tcode_connect / tcode_disconnect)\n" +
            "- \"tell me a story\" — story mode (tcode_story)\n"
        );

        if (tCodeService.PatternMemoryEnabled)
        {
            sb.Append(
                "- \"I like this, remember it\" — save the current motion as a pattern (tcode_save_pattern)\n" +
                "- \"forget that pattern\" — delete a saved pattern (tcode_delete_pattern)\n" +
                "- \"I like/dislike ...\" — remember a preference across all characters (tcode_save_preference)\n" +
                "- \"forget that preference\" — delete a preference note (tcode_delete_preference)\n"
            );
        }

        return sb.ToString();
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

        // Release this chat's lease on the device runtime. When this was the
        // last chat using the module, the service stops its update loop and
        // resets all channel state, so the module consumes no resources in
        // the background and the next chat starts from a clean device
        // (disconnected, at its default position).
        logger.LogDebug(
            "Releasing TCode device lease (session {SessionId}, runtime started by this chat: {Started})",
            session.SessionId,
            _startedDeviceRuntime
        );
        await tCodeService.ReleaseAsync();
    }
}