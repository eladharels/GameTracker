using GameTracker.Agent.Api;
using GameTracker.Agent.Storage;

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

    public AgentRuntime(AgentFiles files, ITokenStore tokens, HttpClient http, AgentService service, ActivityLog log)
    {
        _files = files;
        _tokens = tokens;
        _http = http;
        Service = service;
        Log = log;
    }

    public AgentService Service { get; }
    public ActivityLog Log { get; }

    /// <summary>Raised after pairing or forgetting, on the thread that did it.</summary>
    public event Action<PairingInfo>? PairingChanged;

    public PairingInfo Pairing()
    {
        var settings = _files.LoadSettings();
        return new PairingInfo(_api is not null, settings.Server, settings.Username, settings.ComputerName);
    }

    /// <summary>Starts the heartbeat loop if this computer is paired. Safe to call again.</summary>
    public void Start()
    {
        var api = AgentHost.Api(_http, _files.LoadSettings(), _tokens);
        lock (_lock)
        {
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
        await StopAsync().ConfigureAwait(false);
        PairResult paired;
        try
        {
            paired = await AgentSetup.PairAsync(_files, _tokens, _http, server, username, password, computerName, ct).ConfigureAwait(false);
        }
        finally
        {
            // Whatever happened, run on what is stored now (the old pairing, if this failed).
            Start();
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
        await StopAsync().ConfigureAwait(false);
        _tokens.Delete();
        lock (_lock) _api = null;
        Service.MarkNotPaired();
        Log.Add("This computer's token was deleted here. Unpair it on the web app's Computers page as well.");
        PairingChanged?.Invoke(Pairing());
    }

    /// <summary>Scans now, and reports the result when paired.</summary>
    public Task ScanNowAsync(CancellationToken ct = default) => Service.ScanAsync(CurrentApi(), ct);

    /// <summary>Backs one game up now. Needs a pairing: the backup lives on the server.</summary>
    public Task<BackupReport> BackupNowAsync(string gameKey, CancellationToken ct = default) =>
        Service.BackupAsync(CurrentApi() ?? throw new TokenRejectedException("This computer is not paired."), gameKey, SaveTriggers.Manual, ct);

    /// <summary>The window's "Try again": the next heartbeat now.</summary>
    public void RetryNow() => Service.WakeHeartbeat();

    private AgentApi? CurrentApi()
    {
        lock (_lock) return _api;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _stop?.Dispose();
    }
}
