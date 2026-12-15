using System.Net;
using System.Text;
using GameTracker.Agent.Games;

namespace GameTracker.Agent.Tests;

/// <summary>A temporary folder, deleted after the test.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gt-agent-test-" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public string Write(string relative, string content)
    {
        var file = Combine(relative.Split('/'));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content, new UTF8Encoding(false));
        return file;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>An HTTP server in a delegate: every request is recorded and answered by the route.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    public sealed record Seen(HttpMethod Method, string Path, string? Body, byte[]? Bytes, IReadOnlyDictionary<string, string> Headers);

    private readonly Func<Seen, HttpResponseMessage> _route;
    public List<Seen> Requests { get; } = [];

    public FakeHandler(Func<Seen, HttpResponseMessage> route) => _route = route;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[]? bytes = null;
        string? body = null;
        if (request.Content is not null)
        {
            bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            if (request.Content.Headers.ContentType?.MediaType != "application/octet-stream") body = Encoding.UTF8.GetString(bytes);
        }
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        var seen = new Seen(request.Method, request.RequestUri!.PathAndQuery, body, bytes, headers);
        lock (Requests) Requests.Add(seen);
        return _route(seen);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json)
    {
        var r = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        return r;
    }

    public static HttpResponseMessage Empty(HttpStatusCode status) => new(status);
}

internal sealed class FakeRegistry : IRegistryReader
{
    public Dictionary<(bool, string), List<string>> Keys { get; } = [];
    public Dictionary<(bool, string, string), string> Values { get; } = [];

    public IReadOnlyList<string> SubKeys(bool machine, string path) =>
        Keys.TryGetValue((machine, path), out var k) ? k : [];

    public string? Value(bool machine, string path, string name) =>
        Values.TryGetValue((machine, path, name), out var v) ? v : null;
}

/// <summary>
/// A stand-in for Ludusavi behind <see cref="Ludusavi.ILudusavi"/>: no process, so every test
/// runs the same on Windows and Linux. A backup lays out what the real one writes for each
/// title (a mapping.yaml naming it and a backup zip holding <see cref="ZipContent"/>).
/// </summary>
internal sealed class StubLudusavi : Ludusavi.ILudusavi
{
    public Ludusavi.LudusaviResult Preview { get; set; } =
        new(new Dictionary<string, Ludusavi.LudusaviGame>(StringComparer.Ordinal), false, []);
    public string ZipContent { get; set; } = "zipdata";
    /// <summary>Titles whose backup Ludusavi reports as failed (a file it could not read).</summary>
    public HashSet<string> FailingTitles { get; } = new(StringComparer.Ordinal);
    /// <summary>Thrown by every call when set: Ludusavi missing or failing.</summary>
    public Exception? Failure { get; set; }
    public int Prepared { get; private set; }
    public string? ManifestId { get; set; } = "manifest-1";

    public static Ludusavi.LudusaviResult Result(params Ludusavi.LudusaviGame[] games) =>
        new(games.ToDictionary(g => g.Title, StringComparer.Ordinal), false, []);

    /// <summary>Leases handed out by PrepareAsync and not yet disposed.</summary>
    public int OpenLeases { get; private set; }

    public Task<IDisposable> PrepareAsync(CancellationToken ct = default)
    {
        if (Failure is not null) throw Failure;
        Prepared++;
        OpenLeases++;
        return Task.FromResult<IDisposable>(new Lease(this));
    }

    private sealed class Lease(StubLudusavi owner) : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            owner.OpenLeases--;
        }
    }

    public Task<string> VersionAsync(CancellationToken ct = default) =>
        Failure is null ? Task.FromResult("0.31.0") : Task.FromException<string>(Failure);

    public Task<Ludusavi.LudusaviResult> PreviewBackupAsync(CancellationToken ct = default) =>
        Failure is null ? Task.FromResult(Preview) : Task.FromException<Ludusavi.LudusaviResult>(Failure);

    public Task<Ludusavi.LudusaviResult> BackupAsync(string backupPath, IReadOnlyList<string> titles, CancellationToken ct = default)
    {
        if (Failure is not null) return Task.FromException<Ludusavi.LudusaviResult>(Failure);
        var games = new List<Ludusavi.LudusaviGame>();
        foreach (var title in titles)
        {
            var dir = System.IO.Path.Combine(backupPath, "g-" + Math.Abs(title.GetHashCode(StringComparison.Ordinal)));
            Directory.CreateDirectory(dir);
            File.WriteAllText(System.IO.Path.Combine(dir, "mapping.yaml"), $"name: \"{title}\"\n");
            var zip = System.IO.Path.Combine(dir, "backup-20260101T000000Z.zip");
            if (ZipBytes is not null) File.WriteAllBytes(zip, ZipBytes);
            else File.WriteAllText(zip, ZipContent);
            games.Add(new Ludusavi.LudusaviGame(title, "Processed", "New", ZipContent.Length, 1, FailingTitles.Contains(title)));
        }
        return Task.FromResult(Result([.. games]));
    }

    public Task<string?> FindBySteamIdAsync(string steamAppId, CancellationToken ct = default) =>
        Failure is null ? Task.FromResult<string?>(null) : Task.FromException<string?>(Failure);

    /// <summary>The bytes a backup's zip holds, when a test needs a real zip (a restore
    /// opens it). Null: <see cref="ZipContent"/> as text.</summary>
    public byte[]? ZipBytes { get; set; }

    /// <summary>What `restore --preview` answers, given the restore folder.</summary>
    public Func<string, Ludusavi.LudusaviResult>? RestorePreview { get; set; }

    /// <summary>What `restore --force` answers; null: the preview's answer.</summary>
    public Func<string, Ludusavi.LudusaviResult>? RestoreResult { get; set; }

    /// <summary>Every restore call: (preview?, config folder, restore folder, title).</summary>
    public List<(bool Preview, string ConfigDir, string RestorePath, string Title)> Restores { get; } = [];

    /// <summary>The config.yaml each restore call found (the TOCTOU rule: the same twice).</summary>
    public List<string> RestoreConfigs { get; } = [];

    public Task<Ludusavi.LudusaviResult> PreviewRestoreAsync(string configDir, string restorePath, string title, CancellationToken ct = default)
    {
        if (Failure is not null) return Task.FromException<Ludusavi.LudusaviResult>(Failure);
        Restores.Add((true, configDir, restorePath, title));
        RestoreConfigs.Add(File.ReadAllText(System.IO.Path.Combine(configDir, "config.yaml")));
        return Task.FromResult(RestorePreview?.Invoke(restorePath) ?? Result());
    }

    public Task<Ludusavi.LudusaviResult> RestoreAsync(string configDir, string restorePath, string title, CancellationToken ct = default)
    {
        if (Failure is not null) return Task.FromException<Ludusavi.LudusaviResult>(Failure);
        Restores.Add((false, configDir, restorePath, title));
        RestoreConfigs.Add(File.ReadAllText(System.IO.Path.Combine(configDir, "config.yaml")));
        var answer = RestoreResult ?? RestorePreview;
        return Task.FromResult(answer?.Invoke(restorePath) ?? Result());
    }
}

/// <summary>A clock the test moves, read from any thread.</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private long _ticks = start.UtcTicks;
    public DateTimeOffset Now
    {
        get => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
    }
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>The running processes, as the test sets them.</summary>
internal sealed class StubProcesses : Automation.IProcessLister
{
    private readonly Lock _lock = new();
    private List<Automation.RunningProcess> _running = [];
    public int Listed { get; private set; }

    public void Set(params Automation.RunningProcess[] running)
    {
        lock (_lock) _running = [.. running];
    }

    public IReadOnlyList<Automation.RunningProcess> List()
    {
        lock (_lock)
        {
            Listed++;
            return [.. _running];
        }
    }
}
