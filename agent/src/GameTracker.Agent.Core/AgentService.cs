using System.Globalization;
using System.Text;
using System.Threading.Channels;
using GameTracker.Agent.Api;
using GameTracker.Agent.Automation;
using GameTracker.Agent.Backup;
using GameTracker.Agent.Games;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Restore;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent;

/// <summary>The connection as the window's top bar shows it (PLAN: the agent window).</summary>
public enum ConnectionState
{
    NotPaired,
    Connecting,
    Connected,
    CannotReachServer,
    TokenRevoked,
}

/// <summary>The outcome of backing up one game.</summary>
public enum BackupOutcome
{
    Uploaded,
    Unchanged,
    NoSaves,
}

public sealed record BackupReport(string GameKey, BackupOutcome Outcome, SaveBackup? Backup);

/// <summary>How a restore ended when it did not fail.</summary>
public enum RestoreOutcome
{
    /// <summary>The backup's files were written.</summary>
    Restored,
    /// <summary>The web app no longer had the request open (cancelled, timed out) when the
    /// restore asked to start: nothing was replaced. The safety backup was still made.</summary>
    NoLongerOpen,
}

/// <param name="SafetyBackup">What the before-restore backup did: uploaded, unchanged since
/// the last upload (that backup is on the server), or no saves to keep.</param>
public sealed record RestoreReport(string GameKey, string GameName, RestoreOutcome Outcome, BackupOutcome SafetyBackup, int Files);

/// <summary>A game the last scan found, as reported to the server.</summary>
public sealed record DiscoveredGame(InstalledGame Game, string? LudusaviTitle, bool HasSaves, long SaveBytes, string? Change, string? SaveFolder = null);

/// <summary>What the agent is doing right now.</summary>
public enum ActivityKind
{
    Idle,
    Scanning,
    BackingUp,
    Restoring,
}

/// <summary>The current activity. <see cref="Progress"/> is 0..1 while an upload is under
/// way and null when there is nothing to measure.</summary>
public sealed record AgentActivity(ActivityKind Kind, string? GameName, double? Progress)
{
    public static readonly AgentActivity Idle = new(ActivityKind.Idle, null, null);
}

/// <summary>How one game stands, worst first: one rule for the window's table and the counts.</summary>
public enum GameStatus
{
    Failed,
    Changed,
    NeverBackedUp,
    UpToDate,
    NoSaves,
}

/// <summary>One game as the window lists it.</summary>
public sealed record GameView(
    string Key, string Name, string Source, bool HasSaves, long SaveBytes,
    DateTimeOffset? LastBackupAt, GameStatus Status, string? LastError, string? SaveFolder = null);

/// <summary>
/// Everything a host shows, as one immutable value: the window re-renders from it, and no
/// two of its fields can come from different moments (Architect, AG-3 part 1).
/// </summary>
public sealed record AgentSnapshot(
    ConnectionState Connection,
    string? LastError,
    DateTimeOffset? LastHeartbeatAt,
    TimeSpan? LastLatency,
    HeartbeatSummary Summary,
    IReadOnlyList<GameView> Games,
    DateTimeOffset? LastScanAt,
    IReadOnlyList<string> LastScanProblems,
    AgentActivity Activity,
    string? LudusaviVersion,
    DateTimeOffset? NextScanAt = null,
    string? LastScanError = null);

/// <summary>
/// Everything the agent does, with no UI: scan, back up, and the heartbeat loop that
/// carries the web app's commands. The CLI and the window (AG-3 part 2) are two hosts over
/// this one class.
/// </summary>
public sealed class AgentService : IDisposable
{
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ScanInterval = TimeSpan.FromHours(6);

    /// <summary>One heartbeat may take this long. With the 30 s interval it keeps a slow
    /// server from pushing the computer past the web app's 90 s online window.</summary>
    public static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(20);

    // The server delivers at most one open command per computer; the margin is for the
    // scheduled scans queued beside it. A full queue drops, and the server times it out.
    private const int QueueCapacity = 16;

    private readonly AgentFiles _files;
    private readonly ILudusavi _ludusavi;
    private readonly IRegistryReader? _registry;
    private readonly string? _epicManifests;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _work = new(1, 1);
    private volatile string? _ludusaviVersion;

    // What the heartbeat and the window show of state.json, recomputed whenever it is
    // written, so neither ever reads the file while a scan or backup is replacing it.
    private volatile StateView? _view;
    private volatile AgentActivity _activity = AgentActivity.Idle;

    // Released to send the next heartbeat now instead of at the end of the interval.
    private readonly SemaphoreSlim _wake = new(0, 1);

    private sealed record StateView(HeartbeatSummary Summary, IReadOnlyList<GameView> Games, DateTimeOffset? LastScanAt,
        IReadOnlyList<string> Problems, string? ScanError, IReadOnlyDictionary<string, string> InstallDirs,
        DateTimeOffset? LastScheduledBackupAt);

    // UTC ticks of the next scheduled scan, 0 when no run loop is scheduling one. A long, so
    // the loop and Snapshot() on another thread never see half of it.
    private long _nextScanTicks;

    private DateTimeOffset? NextScanAt
    {
        get
        {
            var t = Interlocked.Read(ref _nextScanTicks);
            return t == 0 ? null : new DateTimeOffset(t, TimeSpan.Zero);
        }
    }

    /// <summary>This user's folders, for a restore's allow-list (tests use their own).</summary>
    public KnownFolders? Folders { get; init; }

    /// <summary>Follows junctions and links on a restore target (tests stand in for it).</summary>
    public IPathResolver PathResolver { get; init; } = new FileSystemPathResolver();

    /// <summary>The restore rules (agent/manifest-rules.json).</summary>
    public ManifestRules Rules { get; init; } = ManifestRules.Embedded;

    /// <summary>Raised for what the user should see outside the window too (the tray's
    /// balloon): a restore the web app asked for, done or failed. Title, then text.</summary>
    public event Action<string, string>? Notice;

    /// <summary>Lists running processes for after-exit backups; null turns them off (not
    /// Windows). Tests stand in for it.</summary>
    public IProcessLister? Processes { get; init; } = OperatingSystem.IsWindows() ? new WindowsProcessLister() : null;

    /// <summary>Notices games being closed (AG-6); tests shorten its delay.</summary>
    public AfterExitDetector AfterExit { get; init; } = new();

    /// <summary>How often the running processes are looked at (at most once a heartbeat).</summary>
    public static readonly TimeSpan ProcessPollInterval = TimeSpan.FromSeconds(30);

    /// <summary><see cref="ProcessPollInterval"/>, shortened by the tests.</summary>
    public TimeSpan ProcessPollEvery { get; init; } = ProcessPollInterval;

    /// <summary>The clock the automatic backups read (tests move it).</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    // Automatic work (AG-6). Flags so one is queued at a time; the games whose after-exit
    // backup is due, kept until a pass actually runs (a busy agent keeps them for later).
    private int _scheduledQueued;
    private int _afterExitQueued;
    private readonly HashSet<string> _afterExitDue = new(StringComparer.Ordinal);
    // UTC ticks of the last process listing; 0 = never. Read and written by the loop and by
    // the scheduled pass on the worker, so Interlocked (Architect re-review).
    private long _lastProcessPollTicks;
    // UTC ticks of the period's start when the clock went back past the last run (0: none).
    private long _scheduleResetTicks;

    /// <summary>How often <see cref="RunAsync"/> sends a heartbeat (tests shorten it).</summary>
    public TimeSpan HeartbeatEvery { get; init; } = HeartbeatInterval;

    public ConnectionState Connection { get; private set; } = ConnectionState.NotPaired;
    public DateTimeOffset? LastHeartbeatAt { get; private set; }
    public TimeSpan? LastLatency { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Raised, on whatever thread made the change, with the state after it.</summary>
    public event Action<AgentSnapshot>? Changed;

    public AgentActivity Activity => _activity;

    public AgentService(AgentFiles files, ILudusavi ludusavi, IRegistryReader? registry, string? epicManifests, Action<string>? log = null)
    {
        _files = files;
        _ludusavi = ludusavi;
        _registry = registry;
        _epicManifests = epicManifests;
        _log = log ?? (_ => { });
    }

    /// <summary>The wait between retries of a transient failure; tests make it instant.</summary>
    internal Func<TimeSpan, CancellationToken, Task> RetryDelay { get; set; } = Task.Delay;

    public void Dispose()
    {
        _work.Dispose();
        _wake.Dispose();
    }

    /// <summary>The whole state at this moment.</summary>
    public AgentSnapshot Snapshot()
    {
        var view = View();
        ConnectionState connection;
        string? error;
        lock (_connectionLock)
        {
            connection = Connection;
            error = LastError;
        }
        return new AgentSnapshot(connection, error, LastHeartbeatAt, LastLatency, view.Summary, view.Games,
            view.LastScanAt, view.Problems, _activity, _ludusaviVersion, NextScanAt, view.ScanError);
    }

    private void Raise() => Changed?.Invoke(Snapshot());

    private void SetActivity(AgentActivity activity)
    {
        _activity = activity;
        Raise();
    }

    /// <summary>Sends the next heartbeat now (the window's "Try again").</summary>
    public void WakeHeartbeat()
    {
        try
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already woken.
        }
    }

    /// <summary>For a host that deleted the token: nothing is paired any more.</summary>
    public void MarkNotPaired() => SetConnection(ConnectionState.NotPaired, null);

    // ---------------------------------------------------------------- scanning

    /// <summary>Every installed game the launchers and the user's folders know, plus the
    /// custom games. One key once: the first source to name it wins.</summary>
    public IReadOnlyList<InstalledGame> FindInstalledGames(AgentSettings settings, List<string> problems)
    {
        var found = new List<InstalledGame>();
        if (_registry is not null)
        {
            var steam = Launchers.SteamRoot(_registry);
            if (steam is not null) found.AddRange(Launchers.SteamGames(Launchers.SteamLibraries(steam, problems), problems));
            found.AddRange(Launchers.GogGames(_registry));
            found.AddRange(Launchers.UbisoftGames(_registry));
        }
        if (_epicManifests is not null) found.AddRange(Launchers.EpicGames(_epicManifests, problems));
        found.AddRange(Launchers.FolderGames(settings.GameFolders, problems));
        foreach (var custom in settings.CustomGames)
        {
            var g = InstalledGame.Create(GameSources.Custom, custom.Name, custom.Name, null, custom.SaveFolder);
            if (g is not null) found.Add(g);
        }
        return found.GroupBy(g => g.Key, StringComparer.Ordinal).Select(g => g.First()).ToList();
    }

    /// <summary>The roots Ludusavi looks for installed games under.</summary>
    private List<LudusaviRoot> Roots(AgentSettings settings)
    {
        var roots = new List<LudusaviRoot>();
        var steam = _registry is null ? null : Launchers.SteamRoot(_registry);
        if (steam is not null && Directory.Exists(steam)) roots.Add(new LudusaviRoot(steam, "steam"));
        roots.AddRange(settings.GameFolders.Where(Directory.Exists).Select(f => new LudusaviRoot(f, "other")));
        return roots;
    }

    public void WriteLudusaviConfig(AgentSettings settings) =>
        LudusaviConfig.Write(_files.LudusaviConfigDir, _files.BackupWorkDir, Roots(settings),
            settings.CustomGames.Select(c => new LudusaviCustomGame(c.Name, c.SaveFolder)));

    /// <summary>EVERY Ludusavi run starts here: no secondary manifest under the roots it will
    /// be given (CISO B1), its config, and the pinned manifest, held unchanged until the
    /// returned lease is disposed (CISO N1). Throws <see cref="LudusaviException"/>.</summary>
    private async Task<IDisposable> PrepareLudusaviAsync(AgentSettings settings, CancellationToken ct)
    {
        SecondaryManifests.Refuse(Roots(settings));
        WriteLudusaviConfig(settings);
        return await _ludusavi.PrepareAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Scans, records the result in state.json, and (when paired) reports it.</summary>
    public async Task<IReadOnlyList<DiscoveredGame>> ScanAsync(AgentApi? api, CancellationToken ct = default)
    {
        await EnterWorkAsync(ct).ConfigureAwait(false);
        try
        {
            SetActivity(new AgentActivity(ActivityKind.Scanning, null, null));
            return await ScanLockedAsync(api, ct).ConfigureAwait(false);
        }
        finally
        {
            _activity = AgentActivity.Idle;
            _work.Release();
            Raise();
        }
    }

    private async Task<IReadOnlyList<DiscoveredGame>> ScanLockedAsync(AgentApi? api, CancellationToken ct)
    {
        var settings = _files.LoadSettings();
        var problems = new List<string>();
        var installed = FindInstalledGames(settings, problems);
        // The launchers' list does not depend on Ludusavi: when it is missing, its game list
        // cannot be had, or it fails, the games are still reported, without saves, and the
        // reason is kept for the window and the log.
        LudusaviResult preview;
        string? scanError = null;
        IDisposable? lease = null;
        try
        {
            lease = await PrepareLudusaviAsync(settings, ct).ConfigureAwait(false);
            preview = await _ludusavi.PreviewBackupAsync(ct).ConfigureAwait(false);
        }
        catch (LudusaviException e)
        {
            lease?.Dispose();
            lease = null;
            scanError = ApiException.Sanitize(e.Message) ?? "Ludusavi failed.";
            preview = new LudusaviResult(new Dictionary<string, LudusaviGame>(StringComparer.Ordinal), false, []);
            _log($"Saves were not checked: {scanError}");
            if (e.Reason == LudusaviFailure.UntrustedManifest) problems.Add(scanError);
        }
        try
        {
            return await ScanWithPreviewAsync(api, settings, installed, problems, preview, scanError, ct).ConfigureAwait(false);
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private async Task<IReadOnlyList<DiscoveredGame>> ScanWithPreviewAsync(
        AgentApi? api, AgentSettings settings, IReadOnlyList<InstalledGame> installed, List<string> problems,
        LudusaviResult preview, string? scanError, CancellationToken ct)
    {
        var state = _files.LoadState();
        // What an earlier scan found for a game. When Ludusavi could not be asked this time,
        // or could not answer for one game, "unknown" must not become "none": the game keeps
        // what was known (Architect B1); only a game never checked reads as having no saves.
        DiscoveredGame Known(InstalledGame game)
        {
            var before = state.Games.GetValueOrDefault(game.Key);
            return before is null
                ? new DiscoveredGame(game, null, false, 0, null, null)
                : new DiscoveredGame(game, before.LudusaviTitle, before.HasSaves, before.SaveBytes, null, before.SaveFolder);
        }
        var manifestStamp = _ludusavi.ManifestId;
        if (state.SteamTitlesManifest != manifestStamp)
        {
            state.SteamTitles = new Dictionary<string, string?>(StringComparer.Ordinal);
            state.SteamTitlesManifest = manifestStamp;
        }
        var steamTitles = state.SteamTitles;

        var byNormalised = new Dictionary<string, LudusaviGame>(StringComparer.Ordinal);
        foreach (var g in preview.Games.Values) byNormalised.TryAdd(Normalise(g.Title), g);

        var discovered = new List<DiscoveredGame>();
        foreach (var game in installed)
        {
            if (scanError is not null)
            {
                discovered.Add(Known(game));
                continue;
            }
            LudusaviGame? match = null;
            if (game.Source == GameSources.Custom)
            {
                preview.Games.TryGetValue(game.Name, out match);
            }
            else
            {
                byNormalised.TryGetValue(Normalise(game.Name), out match);
                if (match is null && game.SteamAppId is not null && preview.Games.Count > 0)
                {
                    // One Ludusavi run per lookup, so the answer is kept until the manifest
                    // changes: a large library is not re-asked every six hours.
                    if (!steamTitles.TryGetValue(game.SteamAppId, out var title))
                    {
                        try
                        {
                            title = await _ludusavi.FindBySteamIdAsync(game.SteamAppId, ct).ConfigureAwait(false);
                        }
                        catch (LudusaviException)
                        {
                            // Not remembered: the next scan asks again.
                            discovered.Add(Known(game));
                            continue;
                        }
                        steamTitles[game.SteamAppId] = title;
                    }
                    if (title is not null) preview.Games.TryGetValue(title, out match);
                }
            }
            var folder = game.Source == GameSources.Custom
                ? settings.CustomGames.FirstOrDefault(c => c.Name == game.Name)?.SaveFolder ?? match?.SaveFolder
                : match?.SaveFolder;
            discovered.Add(new DiscoveredGame(game, match?.Title, match is { Files: > 0 }, match?.Bytes ?? 0, match?.Change, folder));
        }

        var keep = new Dictionary<string, GameState>(StringComparer.Ordinal);
        foreach (var d in discovered)
        {
            var s = state.Games.GetValueOrDefault(d.Game.Key) ?? new GameState();
            s.Name = d.Game.Name;
            s.Source = d.Game.Source;
            s.LudusaviTitle = d.LudusaviTitle;
            s.HasSaves = d.HasSaves;
            s.SaveBytes = d.SaveBytes;
            s.Change = d.Change;
            s.SaveFolder = d.SaveFolder;
            s.InstallDir = d.Game.Source == GameSources.Custom ? null : d.Game.InstallDir;
            keep[d.Game.Key] = s;
        }
        state.Games = keep;
        state.LastScanAt = DateTimeOffset.UtcNow;
        state.LastScanProblems = problems.Take(50).ToList();
        state.LastScanError = scanError;
        SaveState(state);
        _log($"Scan: {discovered.Count} games, " +
             (scanError is null ? $"{discovered.Count(d => d.HasSaves)} with saves" : "saves not checked") +
             (problems.Count > 0 ? $", {problems.Count} problem(s)" : "") + ".");

        if (api is not null)
        {
            await api.ReportGamesAsync(discovered.Select(d => new ReportedGame(
                d.Game.Key, d.Game.Name, d.Game.Source, d.Game.SteamAppId, Truncate(d.LudusaviTitle, 200), d.HasSaves,
                d.HasSaves ? d.SaveBytes : null)).ToList(), ct).ConfigureAwait(false);
        }
        return discovered;
    }

    /// <summary>Lowercase letters and digits only: "DOOM Eternal™" and "Doom Eternal" match.</summary>
    internal static string Normalise(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.Normalize(NormalizationForm.FormKD))
        {
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];

    // ---------------------------------------------------------------- backing up

    /// <summary>Backs up one game (by this agent's key) and uploads it when it changed.</summary>
    public async Task<BackupReport> BackupAsync(AgentApi api, string gameKey, string trigger, CancellationToken ct = default)
    {
        await EnterWorkAsync(ct).ConfigureAwait(false);
        try
        {
            return await BackupLockedAsync(api, gameKey, trigger, ct).ConfigureAwait(false);
        }
        finally
        {
            _activity = AgentActivity.Idle;
            _work.Release();
            Raise();
        }
    }

    private async Task<BackupReport> BackupLockedAsync(AgentApi api, string gameKey, string trigger, CancellationToken ct, StoredBackups? stored = null)
    {
        var state = _files.LoadState();
        if (!state.Games.TryGetValue(gameKey, out var game) || game.Name is null)
        {
            throw new UnknownGameException(gameKey);
        }
        if (game.LudusaviTitle is null)
        {
            return new BackupReport(gameKey, BackupOutcome.NoSaves, null);
        }
        SetActivity(new AgentActivity(ActivityKind.BackingUp, game.Name, null));
        try
        {
            LudusaviResult result;
            using (await PrepareLudusaviAsync(_files.LoadSettings(), ct).ConfigureAwait(false))
            {
                result = await _ludusavi.BackupAsync(_files.BackupWorkDir, [game.LudusaviTitle], ct).ConfigureAwait(false);
            }
            if (!result.Games.TryGetValue(game.LudusaviTitle, out var g) || g.Files == 0)
            {
                return Record(state, gameKey, game, new BackupReport(gameKey, BackupOutcome.NoSaves, null), null);
            }
            if (g.Bytes > BackupPacker.MaxUploadBytes)
            {
                throw new InvalidOperationException("This game's saves are larger than the 1 GB a backup may be.");
            }
            if (g.Failed || result.SomeGamesFailed)
            {
                throw new LudusaviException("Ludusavi could not read some of this game's save files. Is the game running?");
            }
            var folder = BackupPacker.FindGameFolder(_files.BackupWorkDir, game.LudusaviTitle)
                ?? throw new LudusaviException("Ludusavi's backup folder for this game was not found.");
            var zip = BackupPacker.NewestZip(folder) ?? throw new LudusaviException("Ludusavi made no backup file.");
            var zipSha = BackupPacker.Sha256(zip);
            game.LastLocalZipSha256 = zipSha;
            // The local backup now matches the saves, so "changed since the last backup" is
            // over for this game until the next scan says otherwise.
            // Before a restore, "the same as the last upload" is enough only while that upload
            // is still ON THE SERVER (CISO review of AG-5): the owner may have deleted it, and
            // the restore is about to overwrite the only other copy.
            // Automatic backups (AG-6) ask the same: a scheduled pass must not keep calling a
            // game "unchanged" for months after its only backup was deleted.
            if (zipSha == game.LastUploadedZipSha256
                && (trigger == SaveTriggers.Manual
                    || await (stored is null ? StillStoredAsync(api, gameKey, game, ct) : stored.ContainsAsync(gameKey, game.LastBackupId, ct)).ConfigureAwait(false)))
            {
                game.Change = "Same";
                return Record(state, gameKey, game, new BackupReport(gameKey, BackupOutcome.Unchanged, null), null);
            }
            var packed = BackupPacker.Pack(folder, Path.Combine(_files.PackDir, Guid.NewGuid().ToString("N") + ".gtsave"));
            try
            {
                // The last upload of exactly these bytes was never confirmed. Its "complete"
                // may have reached the server and only the answer been lost: ask before
                // sending it again, or the server keeps the same backup twice.
                if (game.PendingUploadSha256 == packed.Sha256)
                {
                    var already = (await api.ListBackupsAsync(gameKey, ct).ConfigureAwait(false))
                        .FirstOrDefault(b => b.Sha256 == packed.Sha256 && b.GameKey == gameKey);
                    if (already is not null)
                    {
                        Uploaded(game, zipSha, already);
                        _log($"{game.Name} was already on the server (the answer to its last upload was lost); nothing was sent again.");
                        return Record(state, gameKey, game, new BackupReport(gameKey, BackupOutcome.Uploaded, already), null);
                    }
                }
                game.PendingUploadSha256 = packed.Sha256;
                SaveState(state);
                // Inline, not Progress<T>: that posts to whatever SynchronizationContext built
                // it, and the window's Changed handler marshals for itself.
                var progress = new InlineProgress<(int Done, int Total)>(p =>
                    SetActivity(new AgentActivity(ActivityKind.BackingUp, game.Name, p.Total == 0 ? null : (double)p.Done / p.Total)));
                var saved = await new Uploader(api).UploadAsync(packed, gameKey, game.Name, trigger,
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), progress, ct).ConfigureAwait(false);
                Uploaded(game, zipSha, saved);
                _log($"Backed up {game.Name} ({FormatBytes(saved.SizeBytes)}).");
                return Record(state, gameKey, game, new BackupReport(gameKey, BackupOutcome.Uploaded, saved), null);
            }
            finally
            {
                File.Delete(packed.Path);
            }
        }
        catch (Exception e) when (stored is not null && Uploader.IsTransient(e) && !ct.IsCancellationRequested)
        {
            // An automatic pass stopped by the SERVER (429, unreachable): that says nothing
            // about this game's saves, so its state is left as it was, not marked failed
            // (Architect re-review). The pass stops and tries again later.
            _log($"Backup of {game.Name} was put off: {ApiException.Sanitize(e.Message)}");
            throw;
        }
        catch (Exception e) when (e is not TokenRejectedException and not OutOfMemoryException
                                       && !(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            Record(state, gameKey, game, null, ApiException.Sanitize(e is OperationCanceledException ? "The server did not answer in time." : e.Message));
            _log($"Backup of {game.Name} failed: {e.Message}");
            throw;
        }
    }

    private static void Uploaded(GameState game, string zipSha, SaveBackup saved)
    {
        game.LastUploadedZipSha256 = zipSha;
        game.LastBackupId = saved.Id;
        game.LastBackupAt = saved.CreatedAt;
        game.PendingUploadSha256 = null;
        game.Change = "Same";
    }

    private BackupReport Record(AgentState state, string key, GameState game, BackupReport? report, string? error)
    {
        game.LastError = error;
        state.Games[key] = game;
        SaveState(state);
        return report!;
    }

    private void SaveState(AgentState state)
    {
        _files.SaveState(state);
        _view = ComputeView(state);
        Raise();
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        < 1024L * 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024:0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024 / 1024:0.##} GB"),
    };


    // ---------------------------------------------------------------- restoring

    /// <summary>
    /// Restores one stored backup on this computer (ROADMAP AG-5). ONE implementation for a
    /// request from the web app (<paramref name="commandId"/> set) and a restore started here
    /// (null; the window and `gt-agent restore`). In order, and nothing is replaced until the
    /// last two steps:
    /// <list type="number">
    /// <item>the backup is downloaded into a folder only this user can open, no larger than
    /// the server recorded, and its SHA-256 checked;</item>
    /// <item>the archive is unpacked with its own checks (<see cref="RestoreArchive"/>), and
    /// its mapping.yaml must name the game this backup's key is on this computer;</item>
    /// <item>Ludusavi previews the restore, with a redirect from the profile the backup was
    /// made in to this one, and EVERY target is checked (<see cref="RestoreGuard"/>);</item>
    /// <item>the game's current saves are backed up and STORED on the server first
    /// (trigger before_restore);</item>
    /// <item>for a web request, the server is told it starts (a cancelled request stops here);</item>
    /// <item>Ludusavi restores, with the same config and the same staging folder as the
    /// preview that was checked.</item>
    /// </list>
    /// Throws <see cref="RestoreFailedException"/> with the closed error code.
    /// </summary>
    public async Task<RestoreReport> RestoreAsync(AgentApi api, long backupId, string? gameKey, long? commandId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        await EnterWorkAsync(ct).ConfigureAwait(false);
        try
        {
            return await RestoreLockedAsync(api, backupId, gameKey, commandId, ct).ConfigureAwait(false);
        }
        finally
        {
            _activity = AgentActivity.Idle;
            _work.Release();
            Raise();
        }
    }

    private async Task<RestoreReport> RestoreLockedAsync(AgentApi api, long backupId, string? gameKey, long? commandId, CancellationToken ct)
    {
        var backup = (await api.ListBackupsAsync(gameKey, ct).ConfigureAwait(false)).FirstOrDefault(b => b.Id == backupId)
            ?? throw new RestoreFailedException(CommandErrors.DownloadFailed, "That backup is no longer on the server.");
        if (gameKey is not null && backup.GameKey != gameKey)
        {
            throw new RestoreFailedException(CommandErrors.UnknownGame, "The backup is not of the game the request named.");
        }
        var state = _files.LoadState();
        if (!state.Games.TryGetValue(backup.GameKey, out var game) || game.Name is null || game.LudusaviTitle is null)
        {
            throw new RestoreFailedException(CommandErrors.UnknownGame,
                $"{backup.GameName} was not found with saves by the last scan on this computer, so it cannot be restored here. Scan, then try again.");
        }
        var title = game.LudusaviTitle;
        SetActivity(new AgentActivity(ActivityKind.Restoring, game.Name, null));
        _log($"Restoring {game.Name} from the backup of {backup.CreatedAt.ToLocalTime():g}{(backup.AgentName is null ? "" : " made on " + backup.AgentName)}.");

        // A restore killed mid-way (a crash, a shutdown) leaves its folder behind: up to the
        // downloaded backup plus its unpacked copy. Only one restore runs at a time (_work, and
        // AgentLock across processes), so every folder here is a leftover.
        SweepRestoreWork();
        var work = UserOnlyDirectory.Create(_files.RestoreWorkDir);
        try
        {
            // 1. Download, bounded and hashed.
            var download = Path.Combine(work, "backup.bin");
            try
            {
                await using var file = new FileStream(download, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var (sha, header) = await api.DownloadBackupAsync(backup.Id, backup.SizeBytes, file, ct).ConfigureAwait(false);
                if (!string.Equals(sha, backup.Sha256, StringComparison.Ordinal) || (header is not null && !string.Equals(header, backup.Sha256, StringComparison.Ordinal)))
                {
                    throw new RestoreFailedException(CommandErrors.HashMismatch, "The downloaded backup is not the one the server recorded (its SHA-256 differs).");
                }
            }
            catch (Exception e) when (e is not TokenRejectedException && !ct.IsCancellationRequested
                                      && e is ApiException or HttpRequestException or IOException or OperationCanceledException)
            {
                throw new RestoreFailedException(CommandErrors.DownloadFailed, $"The backup could not be downloaded: {ApiException.Sanitize(e.Message)}", e);
            }

            // 2. Unpack, and the game must be this one.
            var staging = Path.Combine(work, "staging");
            var staged = RestoreArchive.Unpack(download, Path.Combine(staging, "game"), backup.SizeBytes);
            File.Delete(download);
            if (!string.Equals(staged.GameName, title, StringComparison.Ordinal))
            {
                throw new RestoreFailedException(CommandErrors.UnknownGame,
                    $"The backup holds saves of \"{ApiException.Sanitize(staged.GameName)}\", not of {game.Name} as this computer knows it.");
            }

            // 3. Preview with the redirect, then check every target.
            var settings = _files.LoadSettings();
            var guard = await BuildGuardAsync(settings, title, ct).ConfigureAwait(false);
            var configDir = Path.Combine(work, "ludusavi");
            var redirects = Redirect(backup.SourceRoot);
            LudusaviConfig.Write(configDir, staging, [], [], redirects, staging);
            var preview = await _ludusavi.PreviewRestoreAsync(configDir, staging, title, ct).ConfigureAwait(false);
            var targets = guard.Check(preview, title);
            if (targets.Count == 0)
            {
                throw new RestoreFailedException(CommandErrors.RestoreFailed, "Ludusavi found nothing to restore in this backup.");
            }

            // 4. The current saves, stored on the server before anything is replaced.
            BackupOutcome safety;
            try
            {
                safety = (await BackupLockedAsync(api, backup.GameKey, SaveTriggers.BeforeRestore, ct).ConfigureAwait(false)).Outcome;
            }
            catch (Exception e) when (e is not TokenRejectedException and not OutOfMemoryException
                                           && !(e is OperationCanceledException && ct.IsCancellationRequested))
            {
                throw new RestoreFailedException(CommandErrors.BackupFailed,
                    $"Nothing was restored: the current saves could not be backed up first ({ApiException.Sanitize(e.Message)}).", e);
            }
            SetActivity(new AgentActivity(ActivityKind.Restoring, game.Name, null));
            _log(safety switch
            {
                BackupOutcome.Uploaded => $"The current saves of {game.Name} were backed up first.",
                BackupOutcome.Unchanged => $"The current saves of {game.Name} are the same as its last backup on the server; that backup is kept.",
                _ => $"{game.Name} has no current saves to back up first.",
            });

            // 5. A web request: past this point it can no longer be cancelled.
            if (commandId is { } id)
            {
                // Retried like the report: the server grants a repeated start the same answer,
                // so a lost response is not a reason to abandon the restore.
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        await api.StartCommandAsync(id, ct).ConfigureAwait(false);
                        break;
                    }
                    catch (ApiException e) when (IsNoLongerOpen(e))
                    {
                        _log(NotStartedOnTheWeb);
                        return new RestoreReport(backup.GameKey, game.Name, RestoreOutcome.NoLongerOpen, safety, 0);
                    }
                    catch (Exception e) when (attempt < 3 && Uploader.IsTransient(e) && !ct.IsCancellationRequested)
                    {
                        await RetryDelay(TimeSpan.FromSeconds(5 * attempt), ct).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is not TokenRejectedException && e is ApiException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                    {
                        throw new RestoreFailedException(CommandErrors.RestoreFailed,
                            $"The server could not be asked to start the restore, so nothing was replaced: {ApiException.Sanitize(e.Message)}", e);
                    }
                }
            }

            // 6. Checked AGAIN, every target re-resolved, right before the write: the safety
            //    backup and /start took time, and a folder on the way may have been swapped for
            //    a junction meanwhile (CISO review). Narrows that window to the moment between
            //    this check and Ludusavi's own write; it cannot close it.
            var again = guard.Check(preview, title);
            if (!again.SetEquals(targets))
            {
                throw new RestoreFailedException(CommandErrors.UnsafeArchive,
                    "This backup was refused, and nothing was restored: the save folders changed while the restore was being prepared.");
            }

            // 7. The restore: the same config and staging folder the checked preview used.
            var result = await _ludusavi.RestoreAsync(configDir, staging, title, ct).ConfigureAwait(false);
            if (!result.Games.TryGetValue(title, out var restored))
            {
                throw new RestoreFailedException(CommandErrors.RestoreFailed, "Ludusavi did not restore this game.");
            }
            var unexpected = (restored.Paths ?? []).Where(p => !WinPath.TryNormalise(p, out var n, out _) || !targets.Contains(n)).ToList();
            if (unexpected.Count > 0)
            {
                // Cannot happen with the same config and folder; said loudly if it ever does.
                throw new RestoreFailedException(CommandErrors.RestoreFailed,
                    $"Ludusavi restored {unexpected.Count} file(s) its preview did not list, e.g. {ApiException.Sanitize(unexpected[0])}.");
            }
            if (restored.Failed || result.SomeGamesFailed)
            {
                throw new RestoreFailedException(CommandErrors.RestoreFailed,
                    $"Some of {game.Name}'s save files could not be written. Is the game running? The saves from before the restore are on the server.");
            }
            // state.json is left as it is: the next scan says how the restored saves compare.
            _log($"Restored {game.Name} ({restored.Files} file(s)).");
            return new RestoreReport(backup.GameKey, game.Name, RestoreOutcome.Restored, safety, restored.Files);
        }
        catch (LudusaviException e) when (e.Reason != LudusaviFailure.Missing)
        {
            throw new RestoreFailedException(CommandErrors.RestoreFailed, $"Ludusavi failed: {ApiException.Sanitize(e.Message)}", e);
        }
        finally
        {
            TryDeleteFolder(work);
        }
    }

    /// <summary>What the Activity log says when a restore was made unnecessary on the web.</summary>
    public const string NotStartedOnTheWeb =
        "The restore was not started: the request is no longer open on the web (cancelled or timed out). The current saves were backed up first and nothing was replaced.";

    /// <summary>SPIKE finding 6: a backup holds absolute paths, so a backup made in another
    /// profile (another PC, another user) is restored into this one. The source is the
    /// server's copy of what the agent recorded; anything but a plain profile path refuses.</summary>
    private List<LudusaviRedirect> Redirect(string? sourceRoot)
    {
        var here = (Folders ?? KnownFolders.Current()).Home;
        if (string.IsNullOrEmpty(sourceRoot)) return [];
        if (!WinPath.TryNormalise(sourceRoot, out var from, out var why) || WinPath.Segments(from).Count < 2)
        {
            throw new RestoreFailedException(CommandErrors.UnsafeArchive, $"This backup was refused: the profile it was made in is {why ?? "a drive"}.");
        }
        if (!WinPath.TryNormalise(here, out var to, out _) || string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return [];
        return [new LudusaviRedirect(from, to)];
    }

    /// <summary>The allow-list for one game, read from the PINNED manifest while the lease
    /// keeps it from changing, and the guard that applies it.</summary>
    private async Task<RestoreGuard> BuildGuardAsync(AgentSettings settings, string title, CancellationToken ct)
    {
        ManifestGame? entry;
        using (await _ludusavi.PrepareAsync(ct).ConfigureAwait(false))
        {
            var manifest = Path.Combine(_files.LudusaviConfigDir, "manifest.yaml");
            try
            {
                using var reader = new StreamReader(new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read));
                entry = ManifestReader.Read(reader, title);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw new RestoreFailedException(CommandErrors.Other, $"The game list could not be read: {e.Message}", e);
            }
        }
        var folders = Folders ?? KnownFolders.Current();
        var roots = RestoreRoots(settings);
        var custom = settings.CustomGames.Where(c => c.Name == title).Select(c => c.SaveFolder).ToList();
        var allowed = AllowList.Build(Rules, entry, folders, roots, custom);
        var resolved = AllowList.Build(Rules, entry, folders, roots, custom, PathResolver.Resolve);
        foreach (var (path, rule) in allowed.Dropped)
        {
            _log($"A save location of {title} in the game list is not used for restores ({rule}): {ApiException.Sanitize(path)}");
        }
        return new RestoreGuard(Rules, allowed, resolved, PathResolver, folders.WindowsDir);
    }

    private List<RestoreRoot> RestoreRoots(AgentSettings settings)
    {
        var roots = new List<RestoreRoot>();
        var steam = _registry is null ? null : Launchers.SteamRoot(_registry);
        if (steam is not null) roots.AddRange(Launchers.SteamLibraries(steam).Select(l => new RestoreRoot(l, true)));
        roots.AddRange(settings.GameFolders.Select(f => new RestoreRoot(f, false)));
        return roots;
    }

    private static void TryDeleteFolder(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the next restore's sweep of the folder: nothing in it is a credential.
        }
    }

    private static async Task<bool> StillStoredAsync(AgentApi api, string gameKey, GameState game, CancellationToken ct)
    {
        if (game.LastBackupId is not { } id) return false;
        var list = await api.ListBackupsAsync(gameKey, ct).ConfigureAwait(false);
        return list.Any(b => b.Id == id);
    }

    private void SweepRestoreWork()
    {
        if (!Directory.Exists(_files.RestoreWorkDir)) return;
        foreach (var leftover in Directory.EnumerateDirectories(_files.RestoreWorkDir))
        {
            TryDeleteFolder(leftover);
        }
        foreach (var file in Directory.EnumerateFiles(_files.RestoreWorkDir))
        {
            try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---------------------------------------------------------------- heartbeat and commands

    /// <summary>The counts the heartbeat carries: ONE source for the numbers the window and
    /// the web app's Computers page both show (PLAN).</summary>
    public HeartbeatSummary Summary() => View().Summary;

    private StateView View()
    {
        var view = _view;
        if (view is not null) return view;
        try
        {
            view = ComputeView(_files.LoadState());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ComputeView(new AgentState());
        }
        _view = view;
        return view;
    }

    /// <summary>One game's status. Failed wins: a game whose last backup failed is not "up
    /// to date" because an older backup exists.</summary>
    public static GameStatus StatusOf(GameState g) =>
        g.LastError is not null ? GameStatus.Failed
        : !g.HasSaves ? GameStatus.NoSaves
        : g.LastUploadedZipSha256 is null ? GameStatus.NeverBackedUp
        // A local backup the server never got (its upload failed) is a change too: the next
        // scan compares with that LOCAL backup and would otherwise call the game unchanged.
        : g.Change == "Different" || (g.LastLocalZipSha256 is not null && g.LastLocalZipSha256 != g.LastUploadedZipSha256)
            ? GameStatus.Changed
        : GameStatus.UpToDate;

    /// <summary>A game worth backing up now: it has saves and is not up to date. A domain
    /// rule ("Back up all not up to date" acts on it), so it lives beside StatusOf, not in the
    /// words (Architect N6).</summary>
    public static bool NeedsBackup(GameView g)
    {
        ArgumentNullException.ThrowIfNull(g);
        return g.HasSaves && g.Status is GameStatus.Changed or GameStatus.NeverBackedUp or GameStatus.Failed;
    }

    private static StateView ComputeView(AgentState state)
    {
        var games = state.Games.Values.ToList();
        var bySource = games.Where(g => g.Source is not null && GameSources.All.Contains(g.Source))
            .GroupBy(g => g.Source!).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var summary = new HeartbeatSummary(
            Discovered: games.Count,
            WithSaves: games.Count(g => g.HasSaves),
            Changed: games.Count(g => StatusOf(g) == GameStatus.Changed),
            NeverBackedUp: games.Count(g => StatusOf(g) == GameStatus.NeverBackedUp),
            Failed: games.Count(g => StatusOf(g) == GameStatus.Failed),
            BySource: bySource);
        var views = state.Games
            .Where(kv => kv.Value.Name is not null)
            .Select(kv => new GameView(kv.Key, kv.Value.Name!, kv.Value.Source ?? "", kv.Value.HasSaves, kv.Value.SaveBytes,
                kv.Value.LastBackupAt, StatusOf(kv.Value), kv.Value.LastError, kv.Value.SaveFolder))
            .OrderBy(g => g.Status).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        // The games after-exit watches: installed in a folder of their own, with saves to back up.
        var installDirs = state.Games
            .Where(kv => kv.Value.InstallDir is not null && kv.Value.HasSaves && kv.Value.LudusaviTitle is not null)
            .ToDictionary(kv => kv.Key, kv => kv.Value.InstallDir!, StringComparer.Ordinal);
        return new StateView(summary, views, state.LastScanAt, state.LastScanProblems.ToList(), state.LastScanError,
            installDirs, state.LastScheduledBackupAt);
    }

    public async Task<HeartbeatResult> HeartbeatAsync(AgentApi api, CancellationToken ct = default)
    {
        _ludusaviVersion ??= await SafeVersionAsync(ct).ConfigureAwait(false);
        var started = DateTimeOffset.UtcNow;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HeartbeatTimeout);
        try
        {
            var result = await api.HeartbeatAsync(new HeartbeatRequest(
                AgentHttp.Version, _ludusaviVersion, Truncate(Environment.OSVersion.VersionString, 64), Summary()), timeout.Token).ConfigureAwait(false);
            LastHeartbeatAt = DateTimeOffset.UtcNow;
            LastLatency = LastHeartbeatAt - started;
            SetConnection(ConnectionState.Connected, null);
            return result with { Commands = result.Commands ?? [] };
        }
        catch (TokenRejectedException e)
        {
            SetConnection(ConnectionState.TokenRevoked, e.Message);
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or ApiException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            SetConnection(ConnectionState.CannotReachServer,
                e is OperationCanceledException ? "The server did not answer in time." : e.Message);
            throw;
        }
    }

    private async Task<string?> SafeVersionAsync(CancellationToken ct)
    {
        try
        {
            var v = await _ludusavi.VersionAsync(ct).ConfigureAwait(false);
            return v.Length is > 0 and <= 32 && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '_' or '-') ? v : null;
        }
        catch (LudusaviException)
        {
            return null;
        }
    }

    private readonly Lock _connectionLock = new();

    // Called from the heartbeat loop and the command worker: one update at a time.
    private void SetConnection(ConnectionState state, string? error)
    {
        bool changed;
        lock (_connectionLock)
        {
            changed = Connection != state || LastError != error;
            Connection = state;
            LastError = error;
        }
        if (changed) Raise();
    }

    /// <summary>Carries out one command from the web app and reports how it ended. A kind
    /// this agent does not know, or cannot do yet, is reported as failed/other, never
    /// guessed at (the spec's rule for AgentCommand).</summary>
    // In the owner's words: the game's name where this computer knows it, never a raw key.
    private string CommandLogText(AgentCommand c)
    {
        var game = c.GameKey is null ? null
            : View().Games.FirstOrDefault(g => g.Key == c.GameKey)?.Name ?? c.GameKey;
        var what = c.Kind switch
        {
            "rescan" => "a scan",
            "backup" => $"a backup of {game}",
            "restore" => game is null ? "a restore" : $"a restore of {game}",
            _ => ApiException.Sanitize(c.Kind),
        };
        return ApiException.Sanitize($"The web app asked for {what}.") ?? "";
    }

    public async Task<CommandResult> ExecuteAsync(AgentApi api, AgentCommand command, CancellationToken ct = default)
    {
        CommandResult result;
        try
        {
            switch (command.Kind)
            {
                case "rescan":
                    await ScanAsync(api, ct).ConfigureAwait(false);
                    result = new CommandResult("succeeded", null);
                    break;
                case "backup" when command.GameKey is not null:
                    var report = await BackupAsync(api, command.GameKey, SaveTriggers.Manual, ct).ConfigureAwait(false);
                    // "Succeeded" would tell the web app a backup exists. With no saves found
                    // there is none, so it is a failure the user can see.
                    result = report.Outcome == BackupOutcome.NoSaves
                        ? new CommandResult("failed", CommandErrors.BackupFailed)
                        : new CommandResult("succeeded", null);
                    break;
                case "restore" when command.BackupId is not null:
                {
                    var restored = await RestoreAsync(api, command.BackupId.Value, command.GameKey, command.Id, ct).ConfigureAwait(false);
                    if (restored.Outcome == RestoreOutcome.NoLongerOpen)
                    {
                        // The server closed the request before anything was replaced: there is
                        // nothing left to answer.
                        Notice?.Invoke(RestoreNoticeTitle, $"The restore of {restored.GameName} was cancelled or timed out on the web before it started, so nothing was replaced.");
                        return new CommandResult("failed", CommandErrors.Other);
                    }
                    Notice?.Invoke(RestoreNoticeTitle, $"{restored.GameName} was restored from a backup, as asked on the web.");
                    result = new CommandResult("succeeded", null);
                    break;
                }
                default:
                    _log($"The web app asked for '{ApiException.Sanitize(command.Kind)}', which this agent version does not do.");
                    result = new CommandResult("failed", CommandErrors.Other);
                    break;
            }
        }
        catch (RestoreFailedException e)
        {
            _log($"The restore failed: {ApiException.Sanitize(e.Message)}");
            Notice?.Invoke(RestoreNoticeTitle, ApiException.Sanitize(e.Message) ?? "The restore failed.");
            result = new CommandResult("failed", CommandErrors.All.Contains(e.ErrorCode) ? e.ErrorCode : CommandErrors.Other);
        }
        catch (UnknownGameException)
        {
            result = new CommandResult("failed", CommandErrors.UnknownGame);
        }
        catch (LudusaviException e) when (e.Reason == LudusaviFailure.Missing)
        {
            result = new CommandResult("failed", CommandErrors.LudusaviMissing);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down mid-command: say so now rather than leave the web app waiting
            // 30 minutes for a timeout. Best effort, on a short clock of its own.
            using var shortClock = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await api.ReportCommandResultAsync(command.Id, new CommandResult("failed", CommandErrors.Other), shortClock.Token).ConfigureAwait(false);
            }
            catch (ApiException e) when (IsNoLongerOpen(e))
            {
                _log(CancelledOnTheWeb);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Nothing more to do: the server will time it out.
            }
            throw;
        }
        catch (Exception e) when (e is not TokenRejectedException and not OutOfMemoryException)
        {
            // EVERY other failure is reported, a cancellation we did not ask for included (an
            // HttpClient timeout on a slow upload): a claimed command must never go unanswered.
            _log($"{ApiException.Sanitize(command.Kind)} failed: {ApiException.Sanitize(e.Message)}");
            result = new CommandResult("failed", command.Kind switch
            {
                "backup" => CommandErrors.BackupFailed,
                "restore" => CommandErrors.RestoreFailed,
                _ => CommandErrors.Other,
            });
        }
        await ReportAsync(api, command.Id, result, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>The tray balloon's title for a restore the web app asked for.</summary>
    public const string RestoreNoticeTitle = "GameTracker restore";

    /// <summary>What the Activity log says when the web app no longer has the request.</summary>
    public const string CancelledOnTheWeb =
        "This request is no longer open on the web (cancelled, timed out, or its backup was deleted), so its result was not reported.";

    /// <summary>The SERVER's own "no such open command": a v2 problem with code not_found. A
    /// bare 404 (a proxy's page, a wrong path) is a failure like any other (CISO N5).</summary>
    internal static bool IsNoLongerOpen(ApiException e) =>
        e is not TokenRejectedException && e.Status == System.Net.HttpStatusCode.NotFound && e.Code == "not_found";

    private async Task ReportAsync(AgentApi api, long commandId, CommandResult result, CancellationToken ct)
    {
        // The server answers a repeated identical report with the stored row, so a retry
        // after a lost answer is safe.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await api.ReportCommandResultAsync(commandId, result, ct).ConfigureAwait(false);
                return;
            }
            catch (ApiException e) when (IsNoLongerOpen(e))
            {
                // The owner cancelled it on the web, it timed out, or the backup a restore
                // named was deleted: the server closed the row, and there is nothing left to
                // answer. Not a failure.
                _log(CancelledOnTheWeb);
                return;
            }
            catch (Exception e) when (attempt < 3 && Uploader.IsTransient(e))
            {
                await RetryDelay(TimeSpan.FromSeconds(5 * attempt), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The agent's life while paired: a heartbeat every 30 s, a scan every 6 h, and the web
    /// app's commands on a worker so a long backup never stops the heartbeat (the web app
    /// shows a computer offline after 90 s without one). Returns when the token is revoked
    /// (<see cref="ConnectionState.TokenRevoked"/>) or <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task RunAsync(AgentApi api, CancellationToken ct)
    {
        // A fresh run (after pairing again, say) starts from "connecting", never from the
        // previous run's revoked state, which would end it before its first heartbeat.
        SetConnection(ConnectionState.Connecting, null);
        var queue = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite,
        }, Dropped);
        Interlocked.Exchange(ref _commandsWaiting, 0);
        // Before the worker exists: its first scan must not make a fresh pairing look upgraded.
        SeedScheduleOnUpgrade();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task StartWorker() => Task.Run(() => WorkAsync(api, queue.Reader, stop.Token), CancellationToken.None);
        var worker = StartWorker();
        try
        {
            var nextScan = DateTimeOffset.MinValue;
            while (!stop.IsCancellationRequested)
            {
                if (Connection == ConnectionState.TokenRevoked) return;
                if (worker.IsCompleted)
                {
                    // WorkAsync catches everything it can survive, so this is a defect: say so
                    // and start a new worker rather than keep claiming commands nobody runs.
                    _log($"The command worker stopped unexpectedly ({worker.Exception?.GetBaseException().Message}); restarting it.");
                    worker = StartWorker();
                }
                try
                {
                    var beat = await HeartbeatAsync(api, stop.Token).ConfigureAwait(false);
                    foreach (var c in beat.Commands)
                    {
                        // Counted before the write: a dropped item is uncounted in Dropped.
                        Interlocked.Increment(ref _commandsWaiting);
                        queue.Writer.TryWrite(new WorkItem(c));
                    }
                    if (DateTimeOffset.UtcNow >= nextScan)
                    {
                        nextScan = DateTimeOffset.UtcNow + ScanInterval;
                        Interlocked.Exchange(ref _nextScanTicks, nextScan.UtcTicks);
                        queue.Writer.TryWrite(new WorkItem(null));
                        Raise();
                    }
                }
                catch (TokenRejectedException)
                {
                    _log("The server no longer accepts this computer's token: it was unpaired or revoked.");
                    return;
                }
                catch (Exception e) when (!stop.IsCancellationRequested && e is not OutOfMemoryException)
                {
                    // HeartbeatAsync has already set the connection state the window shows.
                    _log($"Could not reach the server: {ApiException.Sanitize(e.Message)}");
                }
                QueueAutomaticWork(queue.Writer, Connection == ConnectionState.Connected);
                await _wake.WaitAsync(HeartbeatEvery, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _nextScanTicks, 0);
            queue.Writer.TryComplete();
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await worker.ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Logged where it happened; shutting down regardless.
            }
            // What is left in the queue is abandoned with it: nothing is waiting any more. Only
            // now, once the worker has stopped: before, a command it dequeued after the reset
            // decremented the counter below zero.
            Interlocked.Exchange(ref _commandsWaiting, 0);
            Volatile.Write(ref _scheduledQueued, 0);
            Volatile.Write(ref _afterExitQueued, 0);
        }
    }

    // ---------------------------------------------------------------- automatic backups (AG-6)

    // Work waiting for the gate: commands queued for the worker (counted when queued, until
    // the worker takes them), and host actions (the window, the CLI) blocked in
    // EnterWorkAsync. An automatic pass gives way to either before each game, so a restore
    // the web app asked for never waits out a long pass (Architect B1, AG-6 review).
    private int _commandsWaiting;
    private int _hostsWaiting;
    // UTC ticks before which no automatic pass is queued: the server said 429 (Retry-After),
    // or could not be reached, in the middle of one.
    private long _automaticNotBeforeTicks;

    /// <summary>How long no automatic pass is queued after one stopped on a server that
    /// could not be reached, or a 429 without Retry-After.</summary>
    public static readonly TimeSpan AutomaticBackoff = TimeSpan.FromMinutes(5);

    internal bool ShouldYield => Volatile.Read(ref _commandsWaiting) > 0 || Volatile.Read(ref _hostsWaiting) > 0;

    /// <summary>The gate, for everything but the automatic passes, counted while waiting.</summary>
    private async Task EnterWorkAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _hostsWaiting);
        try
        {
            await _work.WaitAsync(ct).ConfigureAwait(continueOnCapturedContext: false);
        }
        finally
        {
            Interlocked.Decrement(ref _hostsWaiting);
        }
    }

    /// <summary>
    /// Called by the run loop on every iteration, whether or not the heartbeat got through:
    /// looks at the running processes (every <see cref="ProcessPollEvery"/>), so a game closed
    /// while the server is unreachable is still backed up later; then, while connected,
    /// queues the scheduled pass when due and the after-exit pass when a game is waiting.
    /// Queued, never run here: the worker runs them one at a time.
    /// </summary>
    private void QueueAutomaticWork(ChannelWriter<WorkItem> writer, bool connected)
    {
        AgentSettings settings;
        try
        {
            settings = _files.LoadSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return;   // the window shows the damaged file; nothing automatic runs meanwhile
        }
        var now = Clock.GetUtcNow();
        var view = View();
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
        if (!connected || now.UtcTicks < notBefore) return;

        if (settings.ScheduleHours is not null && Volatile.Read(ref _scheduledQueued) == 0)
        {
            var decision = BackupSchedule.Evaluate(EffectiveLastScheduled(view), settings.ScheduleHours, now);
            if (decision.ResetLast is { } reset)
            {
                MarkScheduled(reset, "The clock went back past the last scheduled backup; the schedule starts again from now.");
            }
            // DropWrite: a full queue drops the item in the channel's callback, which clears the flag.
            if (decision.Due && Interlocked.CompareExchange(ref _scheduledQueued, 1, 0) == 0)
            {
                writer.TryWrite(new WorkItem(null, AutoWork.Scheduled));
            }
        }

        bool any;
        lock (_afterExitDue) any = _afterExitDue.Count > 0;
        if (any && settings.AfterExitEnabled && Interlocked.CompareExchange(ref _afterExitQueued, 1, 0) == 0)
        {
            writer.TryWrite(new WorkItem(null, AutoWork.AfterExit));
        }
    }

    /// <summary>
    /// An agent updated from a version without schedules must not back up every game the
    /// moment it starts (AG-6 review): when the state shows an install that ran before (a
    /// scan, or any backup) but no scheduled pass, the first one is one period from now. A
    /// fresh pairing has neither, and backs up at the first due time. Run by RunAsync before
    /// its worker starts, so the first scan cannot be mistaken for an earlier install.
    /// </summary>
    private void SeedScheduleOnUpgrade()
    {
        StateView view;
        try
        {
            view = View();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return;
        }
        if (view.LastScheduledBackupAt is not null || Interlocked.Read(ref _scheduleResetTicks) != 0) return;
        if (view.LastScanAt is null && !view.Games.Any(g => g.LastBackupAt is not null)) return;
        MarkScheduled(Clock.GetUtcNow(), "Scheduled backups start one period from now (this agent was set up before they existed).");
    }

    /// <summary>When automatic passes may be queued again after a 429 or an unreachable server; null: now.</summary>
    internal DateTimeOffset? AutomaticNotBefore
    {
        get
        {
            var t = Interlocked.Read(ref _automaticNotBeforeTicks);
            return t == 0 ? null : new DateTimeOffset(t, TimeSpan.Zero);
        }
    }

    /// <summary>Lists processes while either automatic backup is on: after-exit needs the
    /// exits, and the scheduled pass needs to know which games are running (it skips them).</summary>
    private void ObserveProcesses(AgentSettings settings, StateView view, DateTimeOffset now, bool fresh = false)
    {
        if (Processes is null || (!settings.AfterExitEnabled && settings.ScheduleHours is null))
        {
            lock (_afterExitDue)
            {
                AfterExit.Reset();
                _afterExitDue.Clear();
            }
            return;
        }
        var last = Interlocked.Read(ref _lastProcessPollTicks);
        var since = TimeSpan.FromTicks(now.UtcTicks - last);
        if (!fresh && last != 0 && since >= TimeSpan.Zero && since < ProcessPollEvery) return;
        Interlocked.Exchange(ref _lastProcessPollTicks, now.UtcTicks);
        IReadOnlyList<RunningProcess> running;
        try
        {
            running = Processes.List();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            _log($"Could not list running programs: {e.Message}");
            return;
        }
        lock (_afterExitDue)
        {
            var due = AfterExit.Observe(now, running, view.InstallDirs);
            if (settings.AfterExitEnabled) _afterExitDue.UnionWith(due);
            else _afterExitDue.Clear();
        }
    }

    private HashSet<string> RunningGames()
    {
        lock (_afterExitDue) return [.. AfterExit.Running];
    }

    /// <summary>Starts the schedule's period at <paramref name="at"/>: at once in memory, and
    /// in state.json when the gate is free (otherwise the next pass writes it).</summary>
    private void MarkScheduled(DateTimeOffset at, string log)
    {
        Interlocked.Exchange(ref _scheduleResetTicks, at.UtcTicks);
        Volatile.Write(ref _resetUnwritten, true);
        _log(log);
        WriteScheduleReset();
    }

    // A period restart (MarkScheduled) not yet in state.json: the gate was busy.
    private bool _resetUnwritten;

    /// <summary>Writes the period restart to state.json when the gate is free; otherwise the
    /// loop tries again next heartbeat (and a finished pass writes its own time anyway).</summary>
    private void WriteScheduleReset()
    {
        if (!Volatile.Read(ref _resetUnwritten) || !_work.Wait(0)) return;
        try
        {
            var reset = Interlocked.Read(ref _scheduleResetTicks);
            if (reset != 0)
            {
                var state = _files.LoadState();
                state.LastScheduledBackupAt = new DateTimeOffset(reset, TimeSpan.Zero);
                SaveState(state);
            }
            Volatile.Write(ref _resetUnwritten, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Kept in memory; tried again next heartbeat.
        }
        finally
        {
            _work.Release();
        }
    }

    /// <summary>The last scheduled pass, or when the period restarted (clock went back, upgrade).</summary>
    private DateTimeOffset? EffectiveLastScheduled(StateView view)
    {
        var reset = Interlocked.Read(ref _scheduleResetTicks);
        var last = view.LastScheduledBackupAt;
        if (reset == 0) return last;
        var resetAt = new DateTimeOffset(reset, TimeSpan.Zero);
        return last is null || last > resetAt ? resetAt : last;
    }

    /// <summary>When the next scheduled backup is due; null when they are off. For the window.</summary>
    public DateTimeOffset? NextScheduledBackupAt(int? hours) =>
        BackupSchedule.NextDue(EffectiveLastScheduled(View()), hours, Clock.GetUtcNow());

    /// <summary>What an automatic pass did. CutShort: it stopped part way (other work was
    /// waiting, or the server said 429 or could not be reached) and the rest stays due.</summary>
    internal enum AutoOutcome { Ran, Busy, Off, CutShort }

    /// <summary>
    /// The scheduled pass: every game with saves that is not running now, trigger
    /// <c>scheduled</c>. Unchanged saves are skipped while their last backup is in the
    /// server's list, fetched ONCE per pass (the per-owner transfer budget is shared with
    /// downloads and deletes). Never waits for the gate: a backup, scan or restore holding it
    /// means "not now". The pass is recorded only when it went through to the end.
    /// </summary>
    internal async Task<AutoOutcome> RunScheduledBackupsAsync(AgentApi api, CancellationToken ct)
    {
        var settings = _files.LoadSettings();
        if (settings.ScheduleHours is null) return AutoOutcome.Off;
        if (!await _work.WaitAsync(0, ct).ConfigureAwait(false)) return AutoOutcome.Busy;
        try
        {
            // Looked at now, not at the last poll: the scan just before may have found the
            // install folder that tells which games are running.
            ObserveProcesses(settings, View(), Clock.GetUtcNow(), fresh: true);
            var running = RunningGames();
            var all = WithSaves(_files.LoadState(), null);
            var keys = all.Where(k => !running.Contains(k)).ToList();
            var pass = await BackupGamesAsync(api, keys, SaveTriggers.Scheduled, automatic: true, ct).ConfigureAwait(false);
            if (pass.Stopped is not null)
            {
                _log($"The scheduled backup stopped after {pass.Results.Count} of {keys.Count} games: {pass.Stopped}. It will go on later.");
                return AutoOutcome.CutShort;
            }
            var state = _files.LoadState();
            state.LastScheduledBackupAt = Clock.GetUtcNow();
            Interlocked.Exchange(ref _scheduleResetTicks, 0);
            Volatile.Write(ref _resetUnwritten, false);
            SaveState(state);
            var uploaded = pass.Results.Count(r => r.Report?.Outcome == BackupOutcome.Uploaded);
            var failed = pass.Results.Count(r => r.Error is not null);
            var skipped = all.Count - keys.Count;
            _log($"Scheduled backup: {uploaded} uploaded, {pass.Results.Count - uploaded - failed} unchanged"
                 + (failed > 0 ? $", {failed} failed" : "")
                 + (skipped == 0 ? "" : settings.AfterExitEnabled
                     ? $", {skipped} skipped while running (backed up when closed)"
                     : $", {skipped} skipped while running") + ".");
            return AutoOutcome.Ran;
        }
        finally
        {
            _activity = AgentActivity.Idle;
            _work.Release();
            Raise();
        }
    }

    /// <summary>The after-exit pass: the games closed at least the detector's delay ago,
    /// trigger <c>after_exit</c>. Busy, or cut short, keeps the rest due.</summary>
    internal async Task<AutoOutcome> RunAfterExitBackupsAsync(AgentApi api, CancellationToken ct)
    {
        if (!_files.LoadSettings().AfterExitEnabled)
        {
            lock (_afterExitDue) _afterExitDue.Clear();
            return AutoOutcome.Off;
        }
        if (!await _work.WaitAsync(0, ct).ConfigureAwait(false)) return AutoOutcome.Busy;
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
            var state = _files.LoadState();
            var keys = WithSaves(state, due);
            foreach (var key in keys) _log($"{state.Games[key].Name} was closed; backing up its saves.");
            var pass = await BackupGamesAsync(api, keys, SaveTriggers.AfterExit, automatic: true, ct).ConfigureAwait(false);
            if (pass.Stopped is null) return AutoOutcome.Ran;
            var done = pass.Results.Select(r => r.Key).Where(k => k != pass.Unfinished).ToHashSet(StringComparer.Ordinal);
            lock (_afterExitDue) _afterExitDue.UnionWith(keys.Where(k => !done.Contains(k)));
            _log($"The after-exit backup stopped: {pass.Stopped}. It will go on later.");
            return AutoOutcome.CutShort;
        }
        finally
        {
            _activity = AgentActivity.Idle;
            _work.Release();
            Raise();
        }
    }

    /// <summary>For the tests: marks games as closed long enough ago, as the detector would.</summary>
    internal void MarkClosed(params string[] keys)
    {
        lock (_afterExitDue) _afterExitDue.UnionWith(keys);
    }

    private static List<string> WithSaves(AgentState state, HashSet<string>? only) =>
        state.Games
            .Where(kv => kv.Value.Name is not null && kv.Value.HasSaves && kv.Value.LudusaviTitle is not null
                         && (only is null || only.Contains(kv.Key)))
            .OrderBy(kv => kv.Value.Name, StringComparer.OrdinalIgnoreCase)
            .Select(kv => kv.Key)
            .ToList();

    /// <summary>
    /// Backs several games up, one after another: the ONE loop behind the window's "Back up
    /// selected" and both automatic passes (Architect N5). A manual run takes the gate per game,
    /// so a command can run between two of its games; an automatic pass holds the gate its
    /// caller took and gives way before each game when other work waits. One game failing is
    /// recorded on it and the next goes on, except that an automatic pass stops on a 429 or an
    /// unreachable server (and asks no more until Retry-After). A revoked token or a cancel
    /// stops either.
    /// </summary>
    public async Task<IReadOnlyList<(string Key, BackupReport? Report, string? Error)>> BackupManyAsync(
        AgentApi api, IReadOnlyList<string> gameKeys, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(gameKeys);
        var pass = await BackupGamesAsync(api, gameKeys.Distinct(StringComparer.Ordinal).ToList(), SaveTriggers.Manual, automatic: false, ct)
            .ConfigureAwait(false);
        return pass.Results;
    }

    /// <summary>Stopped: why the pass ended early, or null. Unfinished: the game it stopped ON
    /// (a 429 or an unreachable server), which is still due, unlike one that failed for itself.</summary>
    private sealed record PassResult(List<(string Key, BackupReport? Report, string? Error)> Results, string? Stopped, string? Unfinished = null);

    private async Task<PassResult> BackupGamesAsync(AgentApi api, IReadOnlyList<string> keys, string trigger, bool automatic, CancellationToken ct)
    {
        var results = new List<(string Key, BackupReport? Report, string? Error)>();
        var stored = automatic ? new StoredBackups(api) : null;
        foreach (var key in keys)
        {
            ct.ThrowIfCancellationRequested();
            if (automatic && ShouldYield) return new PassResult(results, "other work is waiting");
            try
            {
                var report = automatic
                    ? await BackupLockedAsync(api, key, trigger, ct, stored).ConfigureAwait(false)
                    : await BackupAsync(api, key, trigger, ct).ConfigureAwait(false);
                results.Add((key, report, null));
            }
            catch (Exception e) when (e is not TokenRejectedException and not OutOfMemoryException
                                           && !(e is OperationCanceledException && ct.IsCancellationRequested))
            {
                results.Add((key, null, ApiException.Sanitize(e.Message)));
                if (automatic && Uploader.IsTransient(e))
                {
                    var wait = NextAutomaticWait((e as ApiException)?.RetryAfter);
                    Interlocked.Exchange(ref _automaticNotBeforeTicks, (Clock.GetUtcNow() + wait).UtcTicks);
                    return new PassResult(results, e is ApiException { Status: System.Net.HttpStatusCode.TooManyRequests }
                        ? "the server asked the agent to slow down" : "the server could not be reached", key);
                }
            }
        }
        if (automatic) Interlocked.Exchange(ref _automaticFailures, 0);   // went through: the backoff starts over
        return new PassResult(results, null);
    }

    // Automatic passes stopped by a 429 or an unreachable server in a row, since one completed.
    private int _automaticFailures;

    /// <summary>The longest automatic passes ever wait after the server pushed back.</summary>
    public static readonly TimeSpan AutomaticBackoffMax = TimeSpan.FromHours(1);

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

    /// <summary>
    /// "Is this backup still on the server?" for one pass. The owner's whole list is fetched
    /// once, on first need. The server caps it at the owner's newest <see cref="OwnerListCap"/>
    /// across ALL computers, so when it comes back that full, a backup missing from it may only
    /// be older than the rest (a rarely played game): that game's own list decides, once per
    /// game per pass. Without that, such a game was uploaded in full on every pass, and the
    /// server's dedupe answered with the same old row, so it never stopped (CISO B2).
    /// </summary>
    private sealed class StoredBackups(AgentApi api)
    {
        private HashSet<long>? _ids;
        private bool _truncated;
        private readonly Dictionary<string, HashSet<long>> _perGame = new(StringComparer.Ordinal);

        public async Task<bool> ContainsAsync(string gameKey, long? id, CancellationToken ct)
        {
            if (id is not { } wanted) return false;
            if (_ids is null)
            {
                var all = await api.ListBackupsAsync(null, ct).ConfigureAwait(false);
                _ids = all.Select(b => b.Id).ToHashSet();
                _truncated = all.Count >= OwnerListCap;
            }
            if (_ids.Contains(wanted)) return true;
            if (!_truncated) return false;
            if (!_perGame.TryGetValue(gameKey, out var ids))
            {
                ids = (await api.ListBackupsAsync(gameKey, ct).ConfigureAwait(false)).Select(b => b.Id).ToHashSet();
                _perGame[gameKey] = ids;
            }
            return ids.Contains(wanted);
        }
    }

    /// <summary>The server's cap on <c>GET /api/v2/agent/backups</c> without a game (MAX_LIST).
    /// A list this long is treated as cut off.</summary>
    internal const int OwnerListCap = 500;

    /// <summary>One unit of queued work: a command from the web app, or (Command null) the
    /// agent's own work: the scheduled scan, or an automatic backup pass. Kept apart so no
    /// server-sent kind can pose as the internal ones.</summary>
    private sealed record WorkItem(AgentCommand? Command, AutoWork Auto = AutoWork.Scan);

    private enum AutoWork { Scan, Scheduled, AfterExit }

    /// <summary>The queue was full (DropWrite): undo the bookkeeping for that item, so its
    /// flag is not left set for ever, and say which one it was.</summary>
    private void Dropped(WorkItem item)
    {
        if (item.Command is not null)
        {
            Interlocked.Decrement(ref _commandsWaiting);
            _log("Too many requests are waiting; one from the web app was dropped (it will show as timed out).");
            return;
        }
        switch (item.Auto)
        {
            case AutoWork.Scheduled:
                Volatile.Write(ref _scheduledQueued, 0);
                _log("The agent is busy; the scheduled backup will be tried at a later heartbeat.");
                break;
            case AutoWork.AfterExit:
                Volatile.Write(ref _afterExitQueued, 0);
                _log("The agent is busy; the after-exit backup will be tried at a later heartbeat.");
                break;
            default:
                _log("The agent is busy; the scheduled scan was skipped this time.");
                break;
        }
    }

    private async Task WorkAsync(AgentApi api, ChannelReader<WorkItem> reader, CancellationToken ct)
    {
        await foreach (var item in reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (item.Command is not null) Interlocked.Decrement(ref _commandsWaiting);
            try
            {
                if (item.Command is null && item.Auto == AutoWork.Scheduled)
                {
                    try { await RunScheduledBackupsAsync(api, ct).ConfigureAwait(false); }
                    finally { Volatile.Write(ref _scheduledQueued, 0); }
                }
                else if (item.Command is null && item.Auto == AutoWork.AfterExit)
                {
                    try { await RunAfterExitBackupsAsync(api, ct).ConfigureAwait(false); }
                    finally { Volatile.Write(ref _afterExitQueued, 0); }
                }
                else if (item.Command is null)
                {
                    await ScanAsync(api, ct).ConfigureAwait(false);
                }
                else
                {
                    var c = item.Command;
                    _log(CommandLogText(c));
                    await ExecuteAsync(api, c, ct).ConfigureAwait(false);
                }
            }
            catch (TokenRejectedException)
            {
                SetConnection(ConnectionState.TokenRevoked, "This computer is no longer paired.");
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Never let one failure end the worker: the next command must still run.
                var what = item.Command is not null ? ApiException.Sanitize(item.Command.Kind)
                    : item.Auto switch { AutoWork.Scheduled => "The scheduled backup", AutoWork.AfterExit => "The after-exit backup", _ => "The scheduled scan" };
                _log($"{what} failed: {ApiException.Sanitize(e.Message)}");
            }
        }
    }
}

/// <summary>An <see cref="IProgress{T}"/> that reports on the calling thread.</summary>
internal sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

public sealed class UnknownGameException : Exception
{
    public UnknownGameException(string key) : base($"No game with the key '{key}' was found by the last scan. Scan again.") { }
    public UnknownGameException() : this("?") { }
    public UnknownGameException(string message, Exception inner) : base(message, inner) { }
}
