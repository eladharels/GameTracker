using GameTracker.Agent.Api;
using GameTracker.Agent.Storage;
using GameTracker.Agent.Updates;

namespace GameTracker.Agent;

/// <summary>Who this computer is paired as, from settings.json and the token store.</summary>
public sealed record PairingInfo(bool Paired, string? Server, string? Username, string? ComputerName);

/// <summary>
/// The agent for a long-running host (the window): the heartbeat loop while paired, and the
/// owner's actions (pair, forget, scan, back up) around it. Every rule stays in
/// <see cref="AgentService"/> and <see cref="AgentSetup"/>; this only starts and stops.
/// </summary>
public sealed class AgentRuntime : IAsyncDisposable
{
    private readonly AgentFiles _files;
    private readonly ITokenStore _tokens;
    private readonly HttpClient _http;
    private readonly Lock _lock = new();
    private CancellationTokenSource? _stop;
    private Task _loop = Task.CompletedTask;
    private AgentApi? _api;
    private bool _disposed;
    // Pairing and forgetting replace the token: one at a time, whoever asks.
    private readonly SemaphoreSlim _pairGate = new(1, 1);
    // The host's own actions (scan, back up now): cancelled and awaited on dispose, so the
    // service is never disposed under them.
    private readonly CancellationTokenSource _closing = new();
    private readonly HashSet<Task> _actions = [];

    public AgentRuntime(AgentFiles files, ITokenStore tokens, HttpClient http, AgentService service, ActivityLog log)
    {
        _files = files;
        _tokens = tokens;
        _http = http;
        Service = service;
        Log = log;
        UpdateNotice = new UpdateCheck(http, UpdateCheck.OwnVersion());
    }

    /// <summary>"Is a newer agent on the server?" (AG-6 part 2). Asked at most every few hours.</summary>
    public UpdateCheck UpdateNotice { get; }

    /// <summary>The newer version the server publishes, or null. Never throws: a notice that
    /// cannot be checked is simply not shown. Only ever asks the paired server.</summary>
    public async Task<Version?> CheckForUpdateAsync()
    {
        if (!UpdateNotice.IsDue) return UpdateNotice.Available;
        ServerAddress address;
        try
        {
            var server = _files.LoadSettings().Server;
            if (string.IsNullOrWhiteSpace(server)) return null;
            address = ServerAddress.Parse(server);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        try
        {
            return await UpdateNotice.CheckIfDueAsync(address, _closing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return UpdateNotice.Available;
        }
    }

    public AgentService Service { get; }
    public ActivityLog Log { get; }

    /// <summary>Raised after pairing or forgetting, on the thread that did it.</summary>
    public event Action<PairingInfo>? PairingChanged;

    /// <summary>What is STORED, never whether the loop runs: a host reads this before
    /// <see cref="Start"/>, and a paired computer must not look unpaired then.</summary>
    public PairingInfo Pairing()
    {
        var settings = _files.LoadSettings();
        var paired = settings.Server is not null && _tokens.Load() is not null;
        return new PairingInfo(paired, settings.Server, settings.Username, settings.ComputerName);
    }

    /// <summary>Starts the heartbeat loop if this computer is paired. Safe to call again.</summary>
    public void Start()
    {
        var api = AgentHost.Api(_http, _files.LoadSettings(), _tokens);
        lock (_lock)
        {
            if (_disposed) return;
            _api = api;
            if (api is null || !_loop.IsCompleted) return;
            _stop?.Dispose();
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _loop = Task.Run(() => RunLoopAsync(api, token), CancellationToken.None);
        }
    }

    private async Task RunLoopAsync(AgentApi api, CancellationToken ct)
    {
        try
        {
            await Service.RunAsync(api, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // RunAsync handles what it can survive; anything else is a defect, shown, not swallowed.
            Log.Add($"The connection loop stopped: {e.Message}");
        }
    }

    public async Task StopAsync()
    {
        Task loop;
        lock (_lock)
        {
            _stop?.Cancel();
            loop = _loop;
        }
        await loop.ConfigureAwait(false);
    }

    /// <summary>Pairs (see <see cref="AgentSetup.PairAsync"/>) and starts the loop, which
    /// scans on its first heartbeat.</summary>
    public async Task<PairResult> PairAsync(ServerAddress server, string username, string password, string computerName, CancellationToken ct = default)
    {
        await _pairGate.WaitAsync(ct).ConfigureAwait(false);
        PairResult paired;
        try
        {
            await StopAsync().ConfigureAwait(false);
            try
            {
                paired = await AgentSetup.PairAsync(_files, _tokens, _http, server, username, password, computerName, ct).ConfigureAwait(false);
            }
            finally
            {
                // Whatever happened, run on what is stored now (the old pairing, if this failed).
                Start();
            }
        }
        finally
        {
            _pairGate.Release();
        }
        Log.Add($"Paired as \"{paired.AgentName}\" with {server}.");
        PairingChanged?.Invoke(Pairing());
        return paired;
    }

    /// <summary>Deletes the token here and stops talking to the server. The computer stays
    /// listed on the web app until it is unpaired there; its token no longer exists anywhere
    /// it could be used from.</summary>
    public async Task ForgetAsync()
    {
        await _pairGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopAsync().ConfigureAwait(false);
            _tokens.Delete();
            lock (_lock) _api = null;
            Service.MarkNotPaired();
        }
        finally
        {
            _pairGate.Release();
        }
        Log.Add("This computer's token was deleted here. Unpair it on the web app's Computers page as well.");
        PairingChanged?.Invoke(Pairing());
    }

    /// <summary>Scans now, and reports the result when paired.</summary>
    public Task ScanNowAsync(CancellationToken ct = default) =>
        Track(c => Service.ScanAsync(CurrentApi(), c), ct);

    /// <summary>Backs one game up now. Needs a pairing: the backup lives on the server.</summary>
    public Task<BackupReport> BackupNowAsync(string gameKey, CancellationToken ct = default)
    {
        var api = CurrentApi() ?? throw new TokenRejectedException("This computer is not paired.");
        return Track(c => Service.BackupAsync(api, gameKey, SaveTriggers.Manual, c), ct);
    }

    /// <summary>Backs several games up, one after another (<see cref="AgentService.BackupManyAsync"/>).
    /// One game failing does not stop the rest; a revoked token or a cancel does.</summary>
    public Task<IReadOnlyList<(string Key, BackupReport? Report, string? Error)>> BackupManyAsync(
        IReadOnlyList<string> gameKeys, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(gameKeys);
        var api = CurrentApi() ?? throw new TokenRejectedException("This computer is not paired.");
        return Track(c => Service.BackupManyAsync(api, gameKeys, c), ct);
    }

    /// <summary>One game's backups on the server, newest first (the window's restore list).</summary>
    public Task<IReadOnlyList<SaveBackup>> ListBackupsAsync(string gameKey, CancellationToken ct = default)
    {
        var api = CurrentApi() ?? throw new TokenRejectedException("This computer is not paired.");
        return Track(c => api.ListBackupsAsync(gameKey, c), ct);
    }

    /// <summary>Restores a backup here, started on this computer (no web request to start).
    /// The same checks and safety backup as a restore the web app asks for (AG-5).</summary>
    public Task<RestoreReport> RestoreNowAsync(long backupId, string gameKey, CancellationToken ct = default)
    {
        var api = CurrentApi() ?? throw new TokenRejectedException("This computer is not paired.");
        return Track(c => Service.RestoreAsync(api, backupId, gameKey, null, c), ct);
    }

    private async Task Track(Func<CancellationToken, Task> action, CancellationToken ct) =>
        await Track(async c => { await action(c).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);

    private async Task<T> Track<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
        Task<T> task;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Queued, not run here: the action must never execute while _lock is held.
            var token = linked.Token;
            task = Task.Run(() => action(token), CancellationToken.None);
            _actions.Add(task);
        }
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            lock (_lock) _actions.Remove(task);
        }
    }

    /// <summary>The window's "Try again": the next heartbeat now.</summary>
    public void RetryNow() => Service.WakeHeartbeat();

    private AgentApi? CurrentApi()
    {
        lock (_lock) return _api;
    }

    public async ValueTask DisposeAsync()
    {
        Task[] actions;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;   // a PairAsync still running cannot Start() a new loop now
            actions = [.. _actions];
        }
        await _closing.CancelAsync().ConfigureAwait(false);
        await StopAsync().ConfigureAwait(false);
        // Their outcome was reported where they were started; here they only have to end.
        try { await Task.WhenAll(actions).ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        _stop?.Dispose();
        _closing.Dispose();
        // _pairGate is not disposed: a pairing still running on quit releases it in a finally.
    }
}
