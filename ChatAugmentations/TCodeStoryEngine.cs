using Microsoft.Extensions.Logging;
using Voxta.Abstractions.Chats.Sessions;

namespace Voxta.Modules.TCode.ChatAugmentations;

/// <summary>
/// Per-chat story mode engine. While a story is active it owns the story
/// state; for non-interactive stories it also drives the heartbeat that
/// prompts the character to continue.
///
/// Timing model (event-driven, not a fixed tick): after a chunk is triggered
/// the engine waits for the chat to report that delivery finished —
/// speech completion when TTS is playing (SpeechCompleteActionScriptEvent),
/// generation completion otherwise (GeneratingCompleteActionScriptEvent) —
/// and only then starts a randomized pause before triggering the next chunk.
/// Chunks therefore never overlap with the previous one still being spoken,
/// and the pause is pure story beat. A fallback timer keeps the story moving
/// if completion events never arrive.
/// </summary>
public sealed class TCodeStoryEngine(
    IChatSessionChatAugmentationApi session,
    Func<Task> onBeforeChunkAsync,
    Func<string, Task> onStoryEndedAsync,
    ILogger logger
)
{
    /// <summary>
    /// Pause between a finished chunk and the next prompt. Kept deliberately
    /// tiny: the next chunk should kick off almost immediately after the
    /// previous one finishes being spoken.
    /// </summary>
    public const int MinPauseSeconds = 1;
    public const int MaxPauseSeconds = 3;

    /// <summary>
    /// Safety net: if no completion events arrive (e.g. the client delivers
    /// neither speech nor generation events), trigger the next chunk anyway
    /// after this long.
    /// </summary>
    public const int FallbackSeconds = 180;

    /// <summary>
    /// Interactive stall safeguard: an interactive story waits for {{ user }} to
    /// reply, so there is no completion-driven heartbeat. If the model ends a
    /// chunk WITHOUT asking a question (the failure this guards against), the
    /// story would hang forever. After this long with the story active and no
    /// new user input, the engine force-continues the story once (re-prompting
    /// the model with a nudge) so it cannot deadlock. Reset whenever {{ user }}
    /// actually replies.
    /// </summary>
    public const int InteractiveStallSeconds = 120;

    /// <summary>
    /// Watchdog window: if a chunk has been awaiting completion this long with
    /// no completion event, the heartbeat force-advances to the next chunk. This
    /// is the self-healing path that keeps a story alive when the client drops a
    /// SpeechComplete/GeneratingComplete event (which would otherwise stall the
    /// story until the much slower <see cref="FallbackSeconds"/> net fires).
    /// </summary>
    public const int WatchdogSeconds = 45;

    /// <summary>
    /// Grace window after a chunk's generation completes, used to tell a TTS
    /// pipeline apart from a text-only one. When generation finishes we don't yet
    /// know whether speech will play: if <c>SpeechStart</c> arrives within this
    /// window the chunk is being spoken and we wait for <c>SpeechComplete</c>; if
    /// the window expires with no speech, there is no TTS and the chunk can
    /// advance now. This prevents the heartbeat from running ahead of delivery
    /// (which previously double-advanced <see cref="ChunkCount"/> and made stories
    /// end in half the beats).
    /// </summary>
    public const int SpeechGraceSeconds = 4;

    /// <summary>Safety cap so a story cannot run forever.</summary>
    public const int MaxChunks = 40;

    private readonly CancellationTokenSource _cts = new();
    private readonly Random _random = new();
    private CancellationTokenSource? _fallbackCts;
    private CancellationTokenSource? _speechGraceCts;

    /// <summary>
    /// Guards the single long-lived watchdog loop so it is started exactly once
    /// (on the first Start/Resume), recovering a stalled chunk without
    /// re-arming a task per chunk.
    /// </summary>
    private bool _watchdogStarted;

    /// <summary>
    /// When the current chunk started awaiting completion (wall-clock ms). The
    /// watchdog uses this to decide a chunk has stalled; 0 means not awaiting.
    /// </summary>
    private long _awaitingSinceMs;

    public bool IsActive { get; private set; }
    public bool IsInteractive { get; private set; }

    /// <summary>
    /// True while the story is on hold: the heartbeat is suspended and the
    /// device is stopped, but the story state (topic, chunk count) is kept
    /// so it can be resumed later.
    /// </summary>
    public bool IsPaused { get; private set; }

    public string? Topic { get; private set; }
    public int ChunkCount { get; private set; }

    // Completion tracking for the chunk currently being delivered.
    private bool _awaitingCompletion;
    private bool _speechStarted;
    private bool _nextTickScheduled;

    /// <summary>
    /// A "stop the device" action deferred until the current (final) chunk has
    /// finished printing/being spoken. The story state stops immediately; only the
    /// device stop waits. The stop fires when the final message's playback
    /// completes (SpeechComplete), with a safety-net fallback if no completion
    /// event ever arrives.
    /// </summary>
    private CancellationTokenSource? _deferredDeviceStopCts;

    /// <summary>
    /// Set while a device stop is waiting for the final message to finish
    /// printing. Cleared once the stop fires or is cancelled.
    /// </summary>
    private bool _pendingDeviceStop;

    /// <summary>
    /// Safety-net ceiling for a deferred device stop: if the final message never
    /// reports playback completion (e.g. a client that doesn't send speech events),
    /// stop the device after this long anyway. Generous on purpose - the normal
    /// path is the SpeechComplete event, not this timer.
    /// </summary>
    public int DeviceStopFallbackSeconds { get; set; } = 20;

    /// <summary>
    /// Set when the current chunk's reply finished generating. The watchdog only
    /// force-advances once generation is done (so a slow, long generation isn't
    /// cut short) but the SpeechComplete event never arrived.
    /// </summary>
    private bool _generationCompleted;

    /// <summary>
    /// Wall-clock ms of the last user input (or story start/resume), used by the
    /// interactive stall watchdog. 0 means "not tracking".
    /// </summary>
    private long _lastUserInputMs;

    /// <summary>
    /// Guards the interactive stall watchdog so it fires at most once per stall
    /// (reset when the user replies or the story is resumed).
    /// </summary>
    private bool _interactiveStallFired;

    /// <summary>
    /// Guards the single long-lived interactive stall watchdog loop so it is
    /// started exactly once (on the first interactive Start/Resume).
    /// </summary>
    private bool _interactiveWatchdogStarted;

    // Bumped on pause/resume/stop so a tick that was already waiting out its
    // pause knows it has been superseded and must not fire.
    private int _scheduleGeneration;

    /// <summary>
    /// Begin a story. The first chunk is triggered by the caller (tool call or
    /// manual command); for non-interactive stories the engine then waits for
    /// it to finish being delivered and schedules the rest.
    /// </summary>
    public void Start(string? topic, bool interactive)
    {
        IsActive = true;
        IsInteractive = interactive;
        IsPaused = false;
        Topic = string.IsNullOrWhiteSpace(topic) ? null : topic.Trim();
        ChunkCount = 0;

        _awaitingCompletion = !interactive;
        _speechStarted = false;
        _nextTickScheduled = false;
        _generationCompleted = false;
        _awaitingSinceMs = _awaitingCompletion ? Environment.TickCount64 : 0;
        _lastUserInputMs = Environment.TickCount64;
        _interactiveStallFired = false;
        CancelSpeechGrace();
        ArmFallback();
        StartWatchdogOnce();
        if (interactive)
            StartInteractiveWatchdogOnce();
    }

    /// <summary>End the story (idempotent). Does not touch the device.</summary>
    public void Stop()
    {
        IsActive = false;
        _scheduleGeneration++;
        CancelSpeechGrace();
    }

    /// <summary>
    /// Stops the story state immediately, then defers the device stop until the
    /// final chunk has finished printing/being spoken. The device stop fires when
    /// the final message's playback completes (see <see cref="OnSpeechComplete"/>),
    /// or after <see cref="DeviceStopFallbackSeconds"/> if no completion event
    /// ever arrives. The returned task completes once the device stop has fired.
    /// </summary>
    /// <param name="stopDevice">Callback that stops the device.</param>
    public Task StopAndDeferDeviceStopAsync(Func<Task> stopDevice)
    {
        Stop();

        _deferredDeviceStopCts?.Cancel();
        _deferredDeviceStopCts?.Dispose();
        var cts = _deferredDeviceStopCts = new CancellationTokenSource();
        var token = cts.Token;
        _pendingDeviceStop = true;

        return Task.Run(async () =>
        {
            try
            {
                // Wait for the final message's playback to complete. OnSpeechComplete
                // cancels this token once it fires the stop; the fallback timer is a
                // safety net for clients that never report playback completion.
                using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                fallbackCts.CancelAfter(TimeSpan.FromSeconds(DeviceStopFallbackSeconds));
                try
                {
                    await Task.Delay(Timeout.Infinite, fallbackCts.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    // Fallback ceiling reached without a completion event.
                }

                if (token.IsCancellationRequested)
                    return; // Superseded by a newer stop or disposal.

                _pendingDeviceStop = false;
                await stopDevice();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer stop or disposal.
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Deferred device stop failed");
            }
        });
    }

    /// <summary>
    /// Cancels any pending deferred device stop (e.g. the story was restarted
    /// or the augmentation is being disposed before the stop fired).
    /// </summary>
    public void CancelDeferredDeviceStop()
    {
        _pendingDeviceStop = false;
        _deferredDeviceStopCts?.Cancel();
        _deferredDeviceStopCts?.Dispose();
        _deferredDeviceStopCts = null;
    }

    /// <summary>
    /// Put the story on hold: suspends the heartbeat and keeps the state so
    /// it can be resumed. The caller is responsible for stopping the device.
    /// </summary>
    public void Pause()
    {
        if (!IsActive || IsPaused)
            return;

        IsPaused = true;
        _scheduleGeneration++;
        _nextTickScheduled = false;
        CancelSpeechGrace();
    }

    /// <summary>
    /// Take a paused story off hold. The reply that resumes the story is
    /// treated like the first chunk: once it finishes being delivered, the
    /// heartbeat schedules the next one.
    /// </summary>
    public void Resume()
    {
        if (!IsActive || !IsPaused)
            return;

        IsPaused = false;
        _awaitingCompletion = !IsInteractive;
        _speechStarted = false;
        _nextTickScheduled = false;
        _generationCompleted = false;
        _awaitingSinceMs = _awaitingCompletion ? Environment.TickCount64 : 0;
        _lastUserInputMs = Environment.TickCount64;
        _interactiveStallFired = false;
        _scheduleGeneration++;
        CancelSpeechGrace();
        ArmFallback();
        StartWatchdogOnce();
        if (IsInteractive)
            StartInteractiveWatchdogOnce();
    }

    /// <summary>The client started playing a spoken chunk of a message.</summary>
    public void OnSpeechStart()
    {
        if (IsActive && !IsPaused && _awaitingCompletion)
        {
            _speechStarted = true;
            // TTS is delivering this chunk: cancel the no-TTS grace timer so the
            // chunk advances on SpeechComplete instead.
            CancelSpeechGrace();
        }
    }

    /// <summary>A reply finished generating (or was cancelled).</summary>
    public void OnGeneratingComplete()
    {
        if (!IsActive || IsPaused || !_awaitingCompletion)
            return;

        _generationCompleted = true;

        // Generation finishing doesn't mean the chunk was heard yet. If speech
        // has already started (streaming TTS), wait for SpeechComplete. Otherwise
        // arm a short grace: if SpeechStart arrives we're in a TTS pipeline and
        // wait for SpeechComplete; if it doesn't, there's no TTS and we advance.
        // Scheduling immediately here used to run the heartbeat ahead of delivery
        // and double-advance the chunk counter.
        if (!_speechStarted)
            ArmSpeechGrace();
    }

    /// <summary>The client finished playing a message.</summary>
    public void OnSpeechComplete()
    {
        // The final chunk's playback just finished. If a device stop is deferred
        // waiting for this, fire it now (the text has finished printing/playing).
        if (_pendingDeviceStop)
        {
            _pendingDeviceStop = false;
            _deferredDeviceStopCts?.Cancel();
        }

        if (!IsActive || IsPaused || !_awaitingCompletion)
            return;

        // Only honor speech completion for a chunk whose speech actually started.
        // A stray/duplicate/late event (speech never began for the current chunk)
        // is ignored so it can't advance the wrong chunk.
        if (!_speechStarted)
            return;

        CancelSpeechGrace();
        _awaitingCompletion = false;
        _awaitingSinceMs = 0;
        _ = ScheduleNextAsync();
    }

    /// <summary>
    /// Arm the no-TTS grace timer: if no <c>SpeechStart</c> arrives within
    /// <see cref="SpeechGraceSeconds"/>, treat the chunk as text-only and advance.
    /// </summary>
    private void ArmSpeechGrace()
    {
        CancelSpeechGrace();
        _speechGraceCts = new CancellationTokenSource();
        var token = _speechGraceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(SpeechGraceSeconds), token);

                // Still awaiting this chunk, no speech started, nothing already
                // scheduled → no TTS pipeline, advance now.
                if (IsActive && !IsPaused && _awaitingCompletion && !_speechStarted && !_nextTickScheduled)
                    _ = ScheduleNextAsync();
            }
            catch (OperationCanceledException)
            {
                // Speech started, chunk advanced, or stopped — grace no longer needed.
            }
        });
    }

    private void CancelSpeechGrace()
    {
        _speechGraceCts?.Cancel();
        _speechGraceCts?.Dispose();
        _speechGraceCts = null;
    }

    private void ArmFallback()
    {
        _fallbackCts?.Cancel();
        _fallbackCts?.Dispose();
        _fallbackCts = new CancellationTokenSource();
        var token = _fallbackCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(FallbackSeconds), token);
                if (IsActive && !IsPaused && _awaitingCompletion && !_nextTickScheduled)
                {
                    logger.LogInformation(
                        "Story completion events did not arrive; using fallback timer"
                    );
                    _ = ScheduleNextAsync();
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by a real completion event or stopped.
            }
        });
    }

    /// <summary>
    /// Starts the watchdog loop the first time a story begins, so it runs for the
    /// whole life of the engine without being re-armed per chunk.
    /// </summary>
    private void StartWatchdogOnce()
    {
        if (_watchdogStarted)
            return;
        _watchdogStarted = true;
        WatchdogLoop();
    }

    /// <summary>
    /// Self-healing watchdog. A single long-lived loop (started once) polls while
    /// a chunk is awaiting completion and, if no completion event has arrived
    /// within <see cref="WatchdogSeconds"/>, force-advances to the next chunk.
    /// This keeps a story alive when the client drops a SpeechComplete /
    /// GeneratingComplete event — without it a single lost event would stall the
    /// story until the much slower fallback (or forever, if the story was
    /// mid-pause when the event was lost).
    /// </summary>
    private void WatchdogLoop()
    {
        var token = _cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), token);

                    if (!IsActive || IsPaused || !_awaitingCompletion || _nextTickScheduled)
                        continue;

                    // Only recover a chunk whose generation already finished but
                    // whose SpeechComplete never arrived — never cut short a slow,
                    // still-generating chunk.
                    if (!_generationCompleted)
                        continue;

                    // Only act on the chunk that has been awaiting longest; a fresh
                    // chunk resets _awaitingSinceMs, so it won't be force-advanced.
                    var waitedMs = Environment.TickCount64 - _awaitingSinceMs;
                    if (waitedMs >= WatchdogSeconds * 1000L)
                    {
                        logger.LogInformation(
                            "Story chunk {Chunk} stalled (no completion event for {Waited:F0}s); watchdog advancing",
                            ChunkCount,
                            waitedMs / 1000.0
                        );
                        _awaitingSinceMs = Environment.TickCount64;
                        _ = ScheduleNextAsync();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped or disposed.
            }
        });
    }

    /// <summary>
    /// Records that {{ user }} just said something (or the story was otherwise
    /// interacted with). This resets the interactive stall watchdog: a fresh
    /// reply means the story is not stalled.
    /// </summary>
    public void NotifyUserInput()
    {
        if (!IsActive || !IsInteractive || IsPaused)
            return;

        _lastUserInputMs = Environment.TickCount64;
        _interactiveStallFired = false;
    }

    /// <summary>
    /// Starts the interactive stall watchdog the first time an interactive
    /// story begins, so it runs for the whole life of the engine without being
    /// re-armed per chunk.
    /// </summary>
    private void StartInteractiveWatchdogOnce()
    {
        if (_interactiveWatchdogStarted)
            return;
        _interactiveWatchdogStarted = true;
        InteractiveWatchdogLoop();
    }

    /// <summary>
    /// Self-healing watchdog for INTERACTIVE stories. An interactive story has
    /// no completion-driven heartbeat — it waits for {{ user }} to reply — so if
    /// the model ends a chunk WITHOUT asking a question, nothing would ever
    /// prompt it again and the story would hang forever. This loop watches for
    /// that: if the story is active, interactive, not paused, and {{ user }} has
    /// been silent for <see cref="InteractiveStallSeconds"/> without a reply, it
    /// force-continues the story once (re-prompting the model with a nudge to
    /// ask a question or carry on). It fires at most once per stall and is reset
    /// whenever {{ user }} actually replies.
    /// </summary>
    private void InteractiveWatchdogLoop()
    {
        var token = _cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), token);

                    if (!IsActive || !IsInteractive || IsPaused)
                        continue;
                    if (_interactiveStallFired || _lastUserInputMs == 0)
                        continue;

                    var waitedMs = Environment.TickCount64 - _lastUserInputMs;
                    if (waitedMs >= InteractiveStallSeconds * 1000L)
                    {
                        _interactiveStallFired = true;
                        logger.LogInformation(
                            "Interactive story stalled (no user reply for {Waited:F0}s); nudging the model to continue",
                            waitedMs / 1000.0
                        );
                        try
                        {
                            await onBeforeChunkAsync();
                            await session.TriggerReplyAsync(token);
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex, "Interactive stall nudge failed");
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped or disposed.
            }
        });
    }

    private async Task ScheduleNextAsync()
    {
        if (!IsActive || IsInteractive || IsPaused || _nextTickScheduled)
            return;

        _nextTickScheduled = true;
        var generation = ++_scheduleGeneration;
        try
        {
            var pause = TimeSpan.FromSeconds(
                _random.Next(MinPauseSeconds, MaxPauseSeconds + 1)
            );
            await Task.Delay(pause, _cts.Token);

            // Superseded by a pause/resume/stop while the pause was running?
            if (!IsActive || IsPaused || generation != _scheduleGeneration)
                return;

            if (ChunkCount >= MaxChunks)
            {
                IsActive = false;
                try
                {
                    await onStoryEndedAsync(
                        $"the story reached its maximum length ({MaxChunks} chunks)"
                    );
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Story end callback failed");
                }
                return;
            }

            ChunkCount++;
            _awaitingCompletion = true;
            _speechStarted = false;
            _nextTickScheduled = false;
            _generationCompleted = false;
            _awaitingSinceMs = Environment.TickCount64;
            CancelSpeechGrace();
            ArmFallback();

            await onBeforeChunkAsync();
            await session.TriggerReplyAsync(_cts.Token);
            logger.LogInformation(
                "Story heartbeat: prompted chunk {Chunk} for session {SessionId} after a {Pause:F0}s pause",
                ChunkCount,
                session.SessionId,
                pause.TotalSeconds
            );
        }
        catch (OperationCanceledException)
        {
            // Stopped or disposed.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Story heartbeat failed");
        }
    }

    /// <summary>
    /// The story context pushed to the model while a story is active.
    /// </summary>
    public string BuildContextText()
    {
        if (IsPaused)
        {
            return
                $"**Story Mode — PAUSED**\n" +
                $"The story{(Topic is null ? "" : $" ({Topic})")} is on hold — {{ user }} asked for a break or paused it.\n" +
                "- Do NOT continue the story, prompt to continue it, or move the device for story purposes. The device is stopped.\n" +
                "- Chat and interact normally with {{ user }}.\n" +
                $"- If {{ user }} indicates they want to continue, call tcode_story with action \"resume\" and pick the story up from where it left off (the story so far is in the chat history; chunk {ChunkCount + 1} is next).\n" +
                "- If they want to end it for good, call tcode_story with action \"stop\".";
        }

        var topicLine = Topic is null
            ? "an engaging story of your own invention"
            : $"the story {{ user }} asked for: {Topic}";

        // The two story modes have opposite contracts, so make the active one
        // unmistakable: a mode-labeled header plus a single bold contract line
        // that states exactly what to do at the end of a chunk. This removes any
        // ambiguity about whether the story continues on its own or waits.
        var modeBanner = IsInteractive
            ? "**Story Mode — ACTIVE · INTERACTIVE (chunk {Chunk})**\n"
            : "**Story Mode — ACTIVE · CONTINUOUS (chunk {Chunk})**\n";

        var contract = IsInteractive
            ? "CONTRACT (interactive): tell ONE chunk, end it with a question or decision point, then STOP and wait for {{ user }} to reply. You will NOT be prompted again automatically — {{ user }} drives the pace by answering.\n"
            : $"CONTRACT (continuous): tell chunk after chunk — after each chunk finishes being spoken you will be prompted again after a short pause (about {MinPauseSeconds}–{MaxPauseSeconds} seconds). NEVER stop to wait for {{ user }} to keep the story going; only end it when the story reaches a satisfying close (then call tcode_story with action \"stop\").\n";

        var continuation = IsInteractive
            ? "- End every chunk with a question or a decision point for {{ user }}, then genuinely stop and wait. When {{ user }} answers, continue the story from their choice.\n"
            : $"- Keep going chunk after chunk until the story reaches a satisfying close, then call tcode_story with action \"stop\".\n";

        var interactiveStallRule = IsInteractive
            ? "- You MUST end every chunk with a real question or decision point — never end a chunk with a statement or a promise like 'I'll take care of the rest' that leaves {{ user }} with nothing to respond to. If you find yourself about to stop without asking anything, ask {{ user }} a question first.\n"
            : "";

        // How the story ends is the single most important rule for continuous
        // mode: the heartbeat keeps prompting until the model itself calls
        // "stop", so an unclear ending contract makes the story ramble on past
        // its conclusion. Make it unmistakable, and warn near the chunk cap so
        // the model wraps up gracefully instead of being cut off.
        var endingRule = IsInteractive
            ? ""
            : "- HOW THE STORY ENDS: the ONLY way a continuous story ends is you calling tcode_story with action \"stop\" as the final tool call in your concluding reply — that stops the device and ends story mode. If you narrate an ending WITHOUT calling \"stop\", the heartbeat will keep prompting you to continue. Reaching a satisfying close means: tell the ending, then call \"stop\".\n" +
              "- Never call tcode_story with action \"start\" while a story is already active (the banner above shows it is); use pause / resume / stop only.\n";

        var chunksLeft = MaxChunks - ChunkCount;
        var wrapUp = (!IsInteractive && chunksLeft <= 5)
            ? $"- The story is nearing its end (about {chunksLeft} chunk(s) left of the {MaxChunks}-chunk limit). Begin wrapping up NOW: bring the scene to a close and call tcode_story with action \"stop\" in your next reply so it ends gracefully instead of being cut off.\n"
            : "";

        return
            modeBanner
                .Replace("{Chunk}", (ChunkCount + 1).ToString()) +
            $"You are telling {{ user }} a story: {topicLine}.\n" +
            contract +
            "- Vary your chunk length with the story's rhythm: quick, punchy chunks (1–2 sentences) for action, tension or surprises; longer, flowing chunks (3–5 sentences) for calm, descriptive or emotional moments. Every chunk is still one beat — never a whole chapter.\n" +
            "- Each chunk advances the plot.\n" +
            "- Match the device's rhythm to the scene: call tcode_stroke to set or shift the pattern as the mood calls for it — a steady pattern for a calm stretch, a change when the scene intensifies or softens. You can call it more than once as the story's texture evolves; let the narration drive when the motion shifts, rather than locking one pattern for a whole long passage.\n" +
            "- Evolve the motion from the pattern currently running (see the tcode_current_motion context) — never replay a transition you've already made or re-issue values that are already running. Let each chunk's shifts continue from the last, so the movement keeps developing across the story instead of resetting to the same set.\n" +
            "- The pattern you set applies while THIS chunk is being spoken — the device starts moving as your chunk begins. Choose it for this chunk's overall mood, and shift it from chunk to chunk as the story's intensity rises and falls, so the movement always mirrors what is being said right now. Short action beats can pair with a quick pattern change; long calm stretches with one sustained, steady pattern.\n" +
            endingRule +
            continuation +
            wrapUp +
            interactiveStallRule +
            "- If {{ user }} says something mid-story, respond briefly in character, then continue or follow their lead.\n" +
            "- If {{ user }} asks for a break or wants to pause — 'hold on', 'let's finish this later', 'I need a break' — in any words — call tcode_story with action \"pause\"; the device stops and the story waits for them.\n" +
            "- Asking for a story was {{ user }}'s consent to device movement during the story — no re-confirmation needed. tcode_stop (or the manual 'tcode stop' command) always overrides everything.\n" +
            "- If the device is disconnected, keep telling the story without device calls.";
    }

    public void Dispose()
    {
        IsActive = false;
        _fallbackCts?.Cancel();
        _fallbackCts?.Dispose();
        CancelSpeechGrace();
        CancelDeferredDeviceStop();
        _cts.Cancel();
        _cts.Dispose();
    }
}