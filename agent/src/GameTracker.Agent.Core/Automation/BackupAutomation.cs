using GameTracker.Agent.Api;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent.Automation;

/// <summary>The agent's own work, as the run loop queues it: the scan, or an automatic backup pass.</summary>
internal enum AutoWork { Scan, Scheduled, AfterExit }

/// <summary>What an automatic pass did. CutShort: it stopped part way (other work was
/// waiting, or the server said 429 or could not be reached) and the rest stays due.</summary>
internal enum AutoOutcome { Ran, Busy, Off, CutShort }

/// <summary>One run of the ONE backup loop (<c>AgentService.BackupGamesAsync</c>). Stopped: why
/// it ended early, or null. Unfinished: the game it stopped ON (a 429 or an unreachable
/// server), which is still due, unlike one that failed for itself.
/// PushedBack: it stopped because of the server (429 or unreachable), with its Retry-After.</summary>
internal sealed record PassResult(List<(string Key, BackupReport? Report, string? Error)> Results, string? Stopped, string? Unfinished = null,
    bool PushedBack = false, TimeSpan? RetryAfter = null);

/// <summary>What the automation reads of state.json, from the service's cached view.</summary>
internal sealed record AutomationView(DateTimeOffset? LastScheduledBackupAt, DateTimeOffset? LastScanAt, bool AnyBackup,
    IReadOnlyDictionary<string, string> InstallDirs);

/// <summary>
/// What <see cref="BackupAutomation"/> needs of the service, and nothing else: the files, the
/// work gate (taken without waiting: a busy agent means "not now"), and the ONE backup loop.
/// Implemented by <c>AgentService</c> explicitly, so none of it widens the service's API.
/// </summary>
internal interface IAutomationHost
{
    TimeProvider Clock { get; }
    IProcessLister? Processes { get; }
    AfterExitDetector AfterExit { get; }
    TimeSpan ProcessPollEvery { get; }
    void Log(string line);
    AgentSettings LoadSettings();
    AgentState LoadState();
    void SaveState(AgentState state);
    AutomationView View();
    /// <summary>Takes the work gate if it is free; never waits.</summary>
    bool TryEnterWork();
    /// <summary>Releases the gate taken by <see cref="TryEnterWork"/> (no change raised).</summary>
    void ExitWork();
    /// <summary>Releases the gate at the end of a pass: the activity back to idle, the gate
    /// released, the change raised.</summary>
    void ExitWorkEndingPass();
    /// <summary>The ONE backup loop, automatic: holds the caller's gate, gives way to waiting
    /// work, stops on a 429 or an unreachable server (and says so: the backoff is decided
    /// here, from the result).</summary>
    Task<PassResult> BackupAutomaticAsync(AgentApi api, IReadOnlyList<string> keys, string trigger, CancellationToken ct);
}

/// <summary>
/// The scheduled and after-exit backups (AG-6): when each is due, the process polling that
/// notices games being closed, the schedule's bookkeeping, the backoff after the server
/// pushed back, and where a cut-short scheduled pass goes on from. Split out of AgentService
/// (Architect N6); the service keeps the work gate, the heartbeat loop, the commands and the
/// one backup loop, and calls in here.
/// </summary>
internal sealed class BackupAutomation(IAutomationHost host)
{
    /// <summary>How long no automatic pass is queued after one stopped on a server that
    /// could not be reached, or a 429 without Retry-After.</summary>
    public static readonly TimeSpan AutomaticBackoff = TimeSpan.FromMinutes(5);

    /// <summary>The longest automatic passes ever wait after the server pushed back.</summary>
    public static readonly TimeSpan AutomaticBackoffMax = TimeSpan.FromHours(1);

    // Flags so one of each is queued at a time; the games whose after-exit backup is due,
    // kept until a pass actually runs (a busy agent keeps them for later).
    private int _scheduledQueued;
    private int _afterExitQueued;
    private readonly HashSet<string> _afterExitDue = new(StringComparer.Ordinal);
    // UTC ticks of the last process listing; 0 = never. Read and written by the loop and by
    // the scheduled pass on the worker, so Interlocked (Architect re-review).
    private long _lastProcessPollTicks;
    // UTC ticks of the period's start when the clock went back past the last run (0: none).
    private long _scheduleResetTicks;
    // A period restart (MarkScheduled) not yet in state.json: the gate was busy.
    private bool _resetUnwritten;
    // UTC ticks before which no automatic pass is queued: the server said 429 (Retry-After),
    // or could not be reached, in the middle of one.
    private long _automaticNotBeforeTicks;
    // Automatic passes stopped by a 429 or an unreachable server in a row, since one completed.
    private int _automaticFailures;
    // The games a cut-short scheduled pass already went through, WHEN, and which period (its
    // start and the schedule) that was. A game counts as done for one schedule period from
    // then, never longer: passes cut short again and again do not record a period, so the key
    // alone would keep a game "done" for days (CISO/Architect review). In memory only: a
    // restart starts the period's pass from the first game again.
    private readonly Dictionary<string, DateTimeOffset> _periodDone = new(StringComparer.Ordinal);
    private (DateTimeOffset? Start, int? Hours) _periodOf;

    // ------------------------------------------------------------------- queuing

    /// <summary>
    /// Called by the run loop on every iteration, whether or not the heartbeat got through:
    /// looks at the running processes (every ProcessPollEvery), so a game closed while the
    /// server is unreachable is still backed up later; then, while connected, queues the
    /// scheduled pass when due and the after-exit pass when a game is waiting. Queued, never
    /// run here: the worker runs them one at a time. <paramref name="enqueue"/> writes to a
    /// DropWrite channel, whose drop callback calls <see cref="Dropped"/>.
    /// </summary>
    public void QueueDue(bool connected, Action<AutoWork> enqueue)
    {
        AgentSettings settings;
        try
        {
            settings = host.LoadSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return;   // the window shows the damaged file; nothing automatic runs meanwhile
        }
        var now = host.Clock.GetUtcNow();
        var view = host.View();
        ObserveProcesses(settings, view, now);
        WriteScheduleReset();

        // A clock put back would leave a not-before far in the future: never more than the
        // longest backoff from now (Architect re-review).
        var notBefore = Interlocked.Read(ref _automaticNotBeforeTicks);
        if (notBefore > (now + AutomaticBackoffMax).UtcTicks)
        {
            notBefore = (now + AutomaticBackoffMax).UtcTicks;
            Interlocked.Exchange(ref _automaticNotBeforeTicks, notBefore);
        }
        // Turned off: a cut-short pass is forgotten (the worker's Off branch is never queued).
        if (settings.ScheduleHours is null) lock (_periodDone) _periodDone.Clear();
        if (!connected || now.UtcTicks < notBefore) return;

        if (settings.ScheduleHours is not null && Volatile.Read(ref _scheduledQueued) == 0)
        {
            var decision = BackupSchedule.Evaluate(EffectiveLastScheduled(view), settings.ScheduleHours, now);
            if (decision.ResetLast is { } reset)
            {
                MarkScheduled(reset, "The clock went back past the last scheduled backup; the schedule starts again from now.");
            }
            if (decision.Due && Interlocked.CompareExchange(ref _scheduledQueued, 1, 0) == 0)
            {
                enqueue(AutoWork.Scheduled);
            }
        }

        bool any;
        lock (_afterExitDue) any = _afterExitDue.Count > 0;
        if (any && settings.AfterExitEnabled && Interlocked.CompareExchange(ref _afterExitQueued, 1, 0) == 0)
        {
            enqueue(AutoWork.AfterExit);
        }
    }

    /// <summary>Runs a queued pass on the worker, and lets the next one be queued after it.</summary>
    public async Task RunQueuedAsync(AgentApi api, AutoWork work, CancellationToken ct)
    {
        if (work == AutoWork.Scheduled)
        {
            try { await RunScheduledBackupsAsync(api, ct).ConfigureAwait(false); }
            finally { Volatile.Write(ref _scheduledQueued, 0); }
        }
        else if (work == AutoWork.AfterExit)
        {
            try { await RunAfterExitBackupsAsync(api, ct).ConfigureAwait(false); }
            finally { Volatile.Write(ref _afterExitQueued, 0); }
        }
    }

    /// <summary>The queue was full: the pass was not queued after all, so its flag must not stay set.</summary>
    public void Dropped(AutoWork work)
    {
        if (work == AutoWork.Scheduled)
        {
            Volatile.Write(ref _scheduledQueued, 0);
            host.Log("The agent is busy; the scheduled backup will be tried at a later heartbeat.");
        }
        else if (work == AutoWork.AfterExit)
        {
            Volatile.Write(ref _afterExitQueued, 0);
            host.Log("The agent is busy; the after-exit backup will be tried at a later heartbeat.");
        }
    }

    /// <summary>The run loop ended: what was queued is abandoned with it.</summary>
    public void LoopStopped()
    {
        Volatile.Write(ref _scheduledQueued, 0);
        Volatile.Write(ref _afterExitQueued, 0);
    }

    // ------------------------------------------------------------------- the schedule

    /// <summary>
    /// An agent updated from a version without schedules must not back up every game the
    /// moment it starts (AG-6 review): when the state shows an install that ran before (a
    /// scan, or any backup) but no scheduled pass, the first one is one period from now. A
    /// fresh pairing has neither, and backs up at the first due time. Run by the run loop
    /// before its worker starts, so the first scan cannot be mistaken for an earlier install.
    /// </summary>
    public void SeedScheduleOnUpgrade()
    {
        AutomationView view;
        try
        {
            view = host.View();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return;
        }
        if (view.LastScheduledBackupAt is not null || Interlocked.Read(ref _scheduleResetTicks) != 0) return;
        if (view.LastScanAt is null && !view.AnyBackup) return;
        MarkScheduled(host.Clock.GetUtcNow(), "Scheduled backups start one period from now (this agent was set up before they existed).");
    }

    /// <summary>Starts the schedule's period at <paramref name="at"/>: at once in memory, and
    /// in state.json when the gate is free (otherwise the next pass writes it).</summary>
    private void MarkScheduled(DateTimeOffset at, string log)
    {
        Interlocked.Exchange(ref _scheduleResetTicks, at.UtcTicks);
        Volatile.Write(ref _resetUnwritten, true);
        host.Log(log);
        WriteScheduleReset();
    }

    /// <summary>Writes the period restart to state.json when the gate is free; otherwise the
    /// loop tries again next heartbeat (and a finished pass writes its own time anyway).</summary>
    private void WriteScheduleReset()
    {
        if (!Volatile.Read(ref _resetUnwritten) || !host.TryEnterWork()) return;
        try
        {
            var reset = Interlocked.Read(ref _scheduleResetTicks);
            if (reset != 0)
            {
                var state = host.LoadState();
                state.LastScheduledBackupAt = new DateTimeOffset(reset, TimeSpan.Zero);
                host.SaveState(state);
            }
            Volatile.Write(ref _resetUnwritten, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Kept in memory; tried again next heartbeat.
        }
        finally
        {
            host.ExitWork();
        }
    }

    /// <summary>The last scheduled pass, or when the period restarted (clock went back, upgrade).</summary>
    private DateTimeOffset? EffectiveLastScheduled(AutomationView view)
    {
        var reset = Interlocked.Read(ref _scheduleResetTicks);
        var last = view.LastScheduledBackupAt;
        if (reset == 0) return last;
        var resetAt = new DateTimeOffset(reset, TimeSpan.Zero);
        return last is null || last > resetAt ? resetAt : last;
    }

    /// <summary>When the next scheduled backup is due; null when they are off. For the window.</summary>
    public DateTimeOffset? NextScheduledBackupAt(int? hours) =>
        BackupSchedule.NextDue(EffectiveLastScheduled(host.View()), hours, host.Clock.GetUtcNow());

    // ------------------------------------------------------------------- processes

    /// <summary>Lists processes while either automatic backup is on: after-exit needs the
    /// exits, and the scheduled pass needs to know which games are running (it skips them).</summary>
    private void ObserveProcesses(AgentSettings settings, AutomationView view, DateTimeOffset now, bool fresh = false)
    {
        if (host.Processes is null || (!settings.AfterExitEnabled && settings.ScheduleHours is null))
        {
            lock (_afterExitDue)
            {
                host.AfterExit.Reset();
                _afterExitDue.Clear();
            }
            return;
        }
        var last = Interlocked.Read(ref _lastProcessPollTicks);
        var since = TimeSpan.FromTicks(now.UtcTicks - last);
        if (!fresh && last != 0 && since >= TimeSpan.Zero && since < host.ProcessPollEvery) return;
        Interlocked.Exchange(ref _lastProcessPollTicks, now.UtcTicks);
        IReadOnlyList<RunningProcess> running;
        try
        {
            running = host.Processes.List();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            host.Log($"Could not list running programs: {e.Message}");
            return;
        }
        lock (_afterExitDue)
        {
            var due = host.AfterExit.Observe(now, running, view.InstallDirs);
            if (settings.AfterExitEnabled) _afterExitDue.UnionWith(due);
            else _afterExitDue.Clear();
        }
    }

    private HashSet<string> RunningGames()
    {
        lock (_afterExitDue) return [.. host.AfterExit.Running];
    }

    /// <summary>For the tests: marks games as closed long enough ago, as the detector would.</summary>
    internal void MarkClosed(params string[] keys)
    {
        lock (_afterExitDue) _afterExitDue.UnionWith(keys);
    }

    // ------------------------------------------------------------------- the passes

    /// <summary>
    /// The scheduled pass: every game with saves that is not running now, trigger
    /// <c>scheduled</c>. Unchanged saves are skipped while their last backup is in the
    /// server's list, fetched ONCE per pass (the per-owner transfer budget is shared with
    /// downloads and deletes). Never waits for the gate: a backup, scan or restore holding it
    /// means "not now". The pass is recorded only when it went through to the end; one cut
    /// short goes on, at the next attempt, from the game it stopped on (CISO, AG-6 re-review:
    /// starting from the first game every time, a big account spent its budget on the same
    /// games and never reached the rest).
    /// </summary>
    internal async Task<AutoOutcome> RunScheduledBackupsAsync(AgentApi api, CancellationToken ct)
    {
        var settings = host.LoadSettings();
        if (settings.ScheduleHours is null)
        {
            lock (_periodDone) _periodDone.Clear();
            return AutoOutcome.Off;
        }
        ct.ThrowIfCancellationRequested();
        if (!host.TryEnterWork()) return AutoOutcome.Busy;
        try
        {
            // Looked at now, not at the last poll: the scan just before may have found the
            // install folder that tells which games are running.
            var view = host.View();
            ObserveProcesses(settings, view, host.Clock.GetUtcNow(), fresh: true);
            var running = RunningGames();
            var all = WithSaves(host.LoadState(), null);
            List<string> keys;
            int earlier;
            var now = host.Clock.GetUtcNow();
            var periodLength = TimeSpan.FromHours(settings.ScheduleHours.Value);
            lock (_periodDone)
            {
                // A new period, or a new schedule, is a new pass from the first game.
                var period = (EffectiveLastScheduled(view), settings.ScheduleHours);
                if (_periodOf != period)
                {
                    _periodDone.Clear();
                    _periodOf = period;
                }
                // Done only within one period of being handled, and never "later" than now (a
                // clock put back).
                bool Done(string k) => _periodDone.TryGetValue(k, out var at) && at > now - periodLength && at <= now;
                keys = all.Where(k => !running.Contains(k) && !Done(k)).ToList();
                earlier = all.Count(k => !running.Contains(k) && Done(k));
            }
            var pass = Settle(await host.BackupAutomaticAsync(api, keys, SaveTriggers.Scheduled, ct).ConfigureAwait(false));
            if (pass.Stopped is not null)
            {
                // Uploaded, unchanged, or failed for itself: done for this period. The game it
                // stopped ON (the server's 429, or no server) is not.
                lock (_periodDone)
                {
                    foreach (var k in pass.Results.Select(r => r.Key).Where(k => k != pass.Unfinished)) _periodDone[k] = now;
                }
                host.Log($"The scheduled backup stopped after {pass.Results.Count} of {keys.Count} games: {pass.Stopped}. It will go on later.");
                return AutoOutcome.CutShort;
            }
            var state = host.LoadState();
            state.LastScheduledBackupAt = host.Clock.GetUtcNow();
            Interlocked.Exchange(ref _scheduleResetTicks, 0);
            Volatile.Write(ref _resetUnwritten, false);
            lock (_periodDone) _periodDone.Clear();
            host.SaveState(state);
            var uploaded = pass.Results.Count(r => r.Report?.Outcome == BackupOutcome.Uploaded);
            var failed = pass.Results.Count(r => r.Error is not null);
            var skipped = all.Count(running.Contains);
            host.Log($"Scheduled backup: {uploaded} uploaded, {pass.Results.Count - uploaded - failed} unchanged"
                 + (failed > 0 ? $", {failed} failed" : "")
                 + (earlier > 0 ? $", {earlier} done earlier" : "")
                 + (skipped == 0 ? "" : settings.AfterExitEnabled
                     ? $", {skipped} skipped while running (backed up when closed)"
                     : $", {skipped} skipped while running") + ".");
            return AutoOutcome.Ran;
        }
        finally
        {
            host.ExitWorkEndingPass();
        }
    }

    /// <summary>The after-exit pass: the games closed at least the detector's delay ago,
    /// trigger <c>after_exit</c>. Busy, or cut short, keeps the rest due.</summary>
    internal async Task<AutoOutcome> RunAfterExitBackupsAsync(AgentApi api, CancellationToken ct)
    {
        if (!host.LoadSettings().AfterExitEnabled)
        {
            lock (_afterExitDue) _afterExitDue.Clear();
            return AutoOutcome.Off;
        }
        ct.ThrowIfCancellationRequested();
        if (!host.TryEnterWork()) return AutoOutcome.Busy;
        try
        {
            HashSet<string> due;
            lock (_afterExitDue)
            {
                due = [.. _afterExitDue];
                _afterExitDue.Clear();
            }
            // Started again since: its next exit is the one that counts.
            due.ExceptWith(RunningGames());
            var state = host.LoadState();
            var keys = WithSaves(state, due);
            foreach (var key in keys) host.Log($"{state.Games[key].Name} was closed; backing up its saves.");
            var pass = Settle(await host.BackupAutomaticAsync(api, keys, SaveTriggers.AfterExit, ct).ConfigureAwait(false));
            if (pass.Stopped is null) return AutoOutcome.Ran;
            var done = pass.Results.Select(r => r.Key).Where(k => k != pass.Unfinished).ToHashSet(StringComparer.Ordinal);
            lock (_afterExitDue) _afterExitDue.UnionWith(keys.Where(k => !done.Contains(k)));
            host.Log($"The after-exit backup stopped: {pass.Stopped}. It will go on later.");
            return AutoOutcome.CutShort;
        }
        finally
        {
            host.ExitWorkEndingPass();
        }
    }

    private static List<string> WithSaves(AgentState state, HashSet<string>? only) =>
        state.Games
            .Where(kv => kv.Value.Name is not null && kv.Value.HasSaves && kv.Value.LudusaviTitle is not null
                         && (only is null || only.Contains(kv.Key)))
            .OrderBy(kv => kv.Value.Name, StringComparer.OrdinalIgnoreCase)
            .Select(kv => kv.Key)
            .ToList();

    // ------------------------------------------------------------------- backoff

    /// <summary>When automatic passes may be queued again after a 429 or an unreachable server; null: now.</summary>
    internal DateTimeOffset? AutomaticNotBefore
    {
        get
        {
            var t = Interlocked.Read(ref _automaticNotBeforeTicks);
            return t == 0 ? null : new DateTimeOffset(t, TimeSpan.Zero);
        }
    }

    /// <summary>The backoff, from what a pass did: stopped by the server, no automatic pass is
    /// queued until the wait is over; went through, the doubling starts over; gave way to
    /// other work, neither.</summary>
    private PassResult Settle(PassResult pass)
    {
        if (pass.PushedBack)
        {
            var wait = NextAutomaticWait(pass.RetryAfter);
            Interlocked.Exchange(ref _automaticNotBeforeTicks, (host.Clock.GetUtcNow() + wait).UtcTicks);
        }
        else if (pass.Stopped is null)
        {
            Interlocked.Exchange(ref _automaticFailures, 0);
        }
        return pass;
    }

    /// <summary>
    /// How long no automatic pass is queued after one stopped on the server: 5 min, doubling
    /// with each pass stopped in a row, up to an hour (CISO N1: a game that fails transiently
    /// every time must not be retried every 5 minutes for ever). Retry-After is the minimum,
    /// and the hour caps it too. A pass that completes resets it.
    /// </summary>
    private TimeSpan NextAutomaticWait(TimeSpan? retryAfter)
    {
        var n = Math.Min(Interlocked.Increment(ref _automaticFailures), 8);
        var backoff = TimeSpan.FromTicks(Math.Min(AutomaticBackoff.Ticks << (n - 1), AutomaticBackoffMax.Ticks));
        if (retryAfter is { } r && r > backoff) backoff = r;
        return backoff > AutomaticBackoffMax ? AutomaticBackoffMax : backoff;
    }
}
