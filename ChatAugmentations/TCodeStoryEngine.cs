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

    /// <summary>Safety cap so a story cannot run forever.</summary>
    public const int MaxChunks = 40;

    private readonly CancellationTokenSource _cts = new();
    private readonly Random _random = new();
    private CancellationTokenSource? _fallbackCts;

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
        ArmFallback();
        StartWatchdogOnce();
        if (IsInteractive)
            StartInteractiveWatchdogOnce();
    }

    /// <summary>The client started playing a spoken chunk of a message.</summary>
    public void OnSpeechStart()
    {
        if (IsActive && !IsPaused && _awaitingCompletion)
            _speechStarted = true;
    }

    /// <summary>A reply finished generating (or was cancelled).</summary>
    public void OnGeneratingComplete()
    {
        if (!IsActive || IsPaused || !_awaitingCompletion)
            return;

        _generationCompleted = true;

        // With TTS, generation finishing doesn't mean the chunk was heard yet;
        // wait for SpeechComplete. Without speech events the fallback covers it.
        if (!_speechStarted)
            _ = ScheduleNextAsync();
    }

    /// <summary>The client finished playing a message.</summary>
    public void OnSpeechComplete()
    {
        if (!IsActive || IsPaused || !_awaitingCompletion)
            return;

        _awaitingCompletion = false;
        _awaitingSinceMs = 0;
        _ = ScheduleNextAsync();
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

        return
            modeBanner
                .Replace("{Chunk}", (ChunkCount + 1).ToString()) +
            $"You are telling {{ user }} a story: {topicLine}.\n" +
            contract +
            "- Vary your chunk length with the story's rhythm: quick, punchy chunks (1–2 sentences) for action, tension or surprises; longer, flowing chunks (3–5 sentences) for calm, descriptive or emotional moments. Every chunk is still one beat — never a whole chapter.\n" +
            "- Each chunk advances the plot.\n" +
            "- Set the device's rhythm ONCE per chunk: call tcode_stroke at most one time for this whole chunk — pick the pattern that matches the scene's mood (slow, soft and gentle for calm moments; faster, deeper and stronger for intense or exciting ones) — then narrate the chunk. Do NOT call tcode_stroke again mid-chunk or after the first call; one call per chunk is enough. Carrying the pattern across chunks is fine — you only need a new call when the mood genuinely changes.\n" +
            "- The pattern you set applies while THIS chunk is being spoken — the device starts moving as your chunk begins. Choose it for this chunk's overall mood, and shift it from chunk to chunk as the story's intensity rises and falls, so the movement always mirrors what is being said right now. Short action beats can pair with a quick pattern change; long calm stretches with one sustained, steady pattern.\n" +
            continuation +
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
        _cts.Cancel();
        _cts.Dispose();
    }
}