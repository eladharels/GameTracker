using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameTracker.Agent.Api;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Restore;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent.Tests;

/// <summary>Paths, folders and the manifest the restore tests share: a backup made in
/// alice's profile, restored into bob's.</summary>
internal static class RestoreFixture
{
    public const string Title = "Elden Ring";
    public const string Key = "steam:1245620";
    public const string Save = "C:/Users/bob/AppData/Roaming/EldenRing/76561198000000000/ER0000.sl2";

    public static readonly KnownFolders Bob = new(
        @"C:\Users\bob", @"C:\Users\bob\AppData\Roaming", @"C:\Users\bob\AppData\Local", @"C:\Users\bob\Documents",
        @"C:\Users\Public", @"C:\ProgramData", @"C:\Windows", "bob");

    public const string Manifest = """
        ---
        Celeste:
          files:
            "<winLocalAppData>/Celeste":
              tags:
                - save
        Elden Ring:
          cloud:
            steam: true
          files:
            "<winAppData>/EldenRing/<storeUserId>":
              tags:
                - save
              when:
                - os: windows
            "<winAppData>/EldenRing/GraphicsConfig.xml":
              tags:
                - config
              when:
                - os: windows
            "<home>/.ssh":
              tags:
                - save
            "<winDir>/EldenRing.ini": {}
            "C:/EldenRing/Saves": {}
            "<winAppData>/Microsoft/Windows/Start Menu/Programs/Startup": {}
            "<xdgData>/EldenRing":
              when:
                - os: linux
            "<base>/Saves":
              when:
                - os: windows
                  store: steam
          installDir:
            ELDEN RING: {}
          steam:
            id: 1245620
        Hades:
          files:
            "<winDocuments>/Saved Games/Hades": {}
        """;

    /// <summary>A Ludusavi backup zip: the files under drive-C, plus anything extra.</summary>
    public static byte[] InnerZip(string content = "save v1", Action<ZipArchive>? extra = null)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = zip.CreateEntry("drive-C/Users/alice/AppData/Roaming/EldenRing/76561198000000000/ER0000.sl2");
            using (var w = new StreamWriter(e.Open())) w.Write(content);
            extra?.Invoke(zip);
        }
        return ms.ToArray();
    }

    /// <summary>An outer archive as the agent uploads it, built by hand so a test can
    /// tamper with any part of it.</summary>
    public static byte[] Outer(string mappingName = Title, byte[]? inner = null, Action<ZipArchive>? extra = null,
        CompressionLevel level = CompressionLevel.NoCompression)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var m = zip.CreateEntry("mapping.yaml", level);
            using (var w = new StreamWriter(m.Open())) w.Write($"---\nname: \"{mappingName}\"\ndrives:\n  drive-C: \"C:\"\nbackups: []\n");
            var z = zip.CreateEntry("backup-20260101T000000Z.zip", level);
            using (var s = z.Open()) s.Write(inner ?? InnerZip());
            extra?.Invoke(zip);
        }
        return ms.ToArray();
    }

    /// <summary>The zip with every entry's uncompressed size rewritten to 10 bytes, in the
    /// local header and the central directory: a header that lies about what it expands to.</summary>
    public static byte[] Understated(byte[] zip)
    {
        var b = (byte[])zip.Clone();
        for (var i = 0; i + 30 <= b.Length; i++)
        {
            var sig = BitConverter.ToUInt32(b, i);
            if (sig == 0x04034b50) BitConverter.GetBytes(10u).CopyTo(b, i + 22);
            else if (sig == 0x02014b50 && i + 28 <= b.Length) BitConverter.GetBytes(10u).CopyTo(b, i + 24);
        }
        return b;
    }

    public static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static LudusaviResult Preview(params string[] paths) => Preview(Title, 0, paths);

    public static LudusaviResult Preview(string title, int registry, params string[] paths) =>
        new(new Dictionary<string, LudusaviGame>(StringComparer.Ordinal)
        {
            [title] = new LudusaviGame(title, "Processed", "Different", 10L * paths.Length, paths.Length, false, null, paths, registry),
        }, false, []);
}

/// <summary>The server's agent API, in memory: stored backups, uploads, /start, /result.</summary>
internal sealed class FakeServer
{
    private const string UploadId = "0123456789abcdef0123456789abcdef";
    private readonly Dictionary<long, (byte[] Bytes, string Json)> _backups = [];
    private readonly List<byte> _upload = [];
    private string? _uploadTrigger;
    private long _next = 100;

    public List<string> Events { get; } = [];
    public FakeHandler Handler { get; }
    public AgentApi Api { get; }
    public HttpStatusCode StartStatus { get; set; } = HttpStatusCode.OK;
    /// <summary>Answers for the next /start calls before StartStatus applies (a 503, a 429).</summary>
    public Queue<HttpStatusCode> StartFailures { get; } = new();
    public HttpStatusCode UploadStatus { get; set; } = HttpStatusCode.Created;
    /// <summary>Changes the bytes a download sends (a tampered or swapped blob).</summary>
    public Func<byte[], byte[]>? ServeBytes { get; set; }
    public long? DeclaredLength { get; set; }

    public FakeServer()
    {
        Handler = new FakeHandler(Route);
        Api = new AgentApi(new HttpClient(Handler), ServerAddress.Parse("https://gt.example"), "gt_pat_t");
    }

    /// <summary>Stores a backup as if another computer had uploaded it.</summary>
    public long Store(byte[] bytes, string sourceRoot = @"C:\Users\alice", string gameKey = RestoreFixture.Key, string trigger = "manual")
    {
        var id = _next++;
        _backups[id] = (bytes, Json(id, gameKey, bytes, sourceRoot, trigger));
        return id;
    }

    /// <summary>The owner deleted a backup on the web.</summary>
    public void Delete(long id) => _backups.Remove(id);

    /// <summary>Runs when /start is asked, before it answers (a folder swapped meanwhile).</summary>
    public Action? OnStart { get; set; }

    public IEnumerable<string> Triggers => _backups.Values.Select(b => JsonDocument.Parse(b.Json).RootElement.GetProperty("trigger").GetString()!);

    private static string Json(long id, string key, byte[] bytes, string? sourceRoot, string trigger) => JsonSerializer.Serialize(new
    {
        id,
        gameKey = key,
        gameName = RestoreFixture.Title,
        sizeBytes = bytes.LongLength,
        sha256 = RestoreFixture.Sha(bytes),
        agentName = "Old PC",
        sourceRoot,
        trigger,
        pinned = false,
        createdAt = "2026-12-01T10:00:00Z",
    });

    /// <summary>Answers a request first when it returns one (a heartbeat, the games report).</summary>
    public Func<FakeHandler.Seen, HttpResponseMessage?>? Extra { get; set; }

    /// <summary>When set, the owner-wide list (no gameKey) holds only the newest this many.</summary>
    public int? OwnerListCap { get; set; }

    private HttpResponseMessage Route(FakeHandler.Seen r)
    {
        if (Extra?.Invoke(r) is { } answered) return answered;
        var path = r.Path;
        lock (Events) Events.Add($"{r.Method} {path.Split('?')[0]}");
        if (r.Method == HttpMethod.Get && path.StartsWith("/api/v2/agent/backups?", StringComparison.Ordinal) || path == "/api/v2/agent/backups")
        {
            // Without a game, the server answers the owner's newest OwnerListCap only (MAX_LIST).
            var rows = _backups.OrderByDescending(b => b.Key).Select(b => b.Value.Json);
            if (path == "/api/v2/agent/backups" && OwnerListCap is { } cap) rows = rows.Take(cap);
            return FakeHandler.Json(HttpStatusCode.OK, "{\"data\":[" + string.Join(',', rows) + "]}");
        }
        if (r.Method == HttpMethod.Get && path.EndsWith("/content", StringComparison.Ordinal))
        {
            var id = long.Parse(path.Split('/')[^2], System.Globalization.CultureInfo.InvariantCulture);
            if (!_backups.TryGetValue(id, out var b)) return Problem(HttpStatusCode.NotFound, "not_found");
            var bytes = ServeBytes?.Invoke(b.Bytes) ?? b.Bytes;
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            res.Content.Headers.ContentLength = DeclaredLength ?? bytes.LongLength;
            res.Headers.Add("X-Content-SHA256", RestoreFixture.Sha(b.Bytes));
            return res;
        }
        if (path == "/api/v2/agent/uploads")
        {
            if (UploadStatus != HttpStatusCode.Created) return Problem(UploadStatus, "quota_exceeded");
            var body = JsonDocument.Parse(r.Body!).RootElement;
            _upload.Clear();
            _uploadTrigger = body.GetProperty("trigger").GetString();
            var size = body.GetProperty("sizeBytes").GetInt64();
            return FakeHandler.Json(HttpStatusCode.Created,
                $$"""{"uploadId":"{{UploadId}}","chunkSize":8388608,"chunkCount":{{(size + 8388607) / 8388608}},"expiresAt":"2026-12-14T01:00:00Z"}""");
        }
        if (path.Contains("/chunks/", StringComparison.Ordinal))
        {
            _upload.AddRange(r.Bytes!);
            return FakeHandler.Empty(HttpStatusCode.NoContent);
        }
        if (path.EndsWith("/complete", StringComparison.Ordinal))
        {
            var id = Store([.. _upload], @"C:\Users\bob", RestoreFixture.Key, _uploadTrigger!);
            return FakeHandler.Json(HttpStatusCode.Created, _backups[id].Json);
        }
        if (path.EndsWith("/start", StringComparison.Ordinal))
        {
            if (StartFailures.Count > 0) return Problem(StartFailures.Dequeue(), "internal");
            OnStart?.Invoke();
            return StartStatus == HttpStatusCode.OK
                ? FakeHandler.Json(HttpStatusCode.OK, """{"id":9,"kind":"restore","state":"claimed","errorCode":null,"startedAt":"2026-12-14T00:00:00Z"}""")
                : Problem(StartStatus, "not_found");
        }
        if (path.EndsWith("/result", StringComparison.Ordinal))
        {
            return FakeHandler.Json(HttpStatusCode.OK, """{"id":9,"kind":"restore","state":"succeeded","errorCode":null}""");
        }
        return Problem(HttpStatusCode.NotFound, "not_found");
    }

    private static HttpResponseMessage Problem(HttpStatusCode status, string code) =>
        FakeHandler.Json(status, $$"""{"title":"x","status":{{(int)status}},"code":"{{code}}"}""");
}

/// <summary>A link resolver over a table: "this folder is really that folder".</summary>
internal sealed class StubResolver : IPathResolver
{
    public Dictionary<string, string> Links { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string Resolve(string normalPath)
    {
        foreach (var (from, to) in Links.OrderByDescending(l => l.Key.Length))
        {
            if (WinPath.IsUnder(normalPath, from)) return to + normalPath[from.Length..];
        }
        return normalPath;
    }
}

public class RestoreServiceTests
{
    private sealed class Rig : IDisposable
    {
        public TempDir Dir { get; } = new();
        public AgentFiles Files { get; }
        public StubLudusavi Ludusavi { get; } = new();
        public FakeServer Server { get; } = new();
        public StubResolver Resolver { get; } = new();
        public AgentService Service { get; }
        public List<string> Log { get; } = [];
        public List<string> Notices { get; } = [];

        public Rig()
        {
            Files = new AgentFiles(Dir.Combine("data"));
            Directory.CreateDirectory(Files.LudusaviConfigDir);
            File.WriteAllText(Path.Combine(Files.LudusaviConfigDir, "manifest.yaml"), RestoreFixture.Manifest);
            var state = new AgentState();
            state.Games[RestoreFixture.Key] = new GameState { Name = "ELDEN RING", Source = "steam", HasSaves = true, LudusaviTitle = RestoreFixture.Title };
            Files.SaveState(state);
            Ludusavi.ZipBytes = RestoreFixture.InnerZip("save now");
            Ludusavi.RestorePreview = _ => RestoreFixture.Preview(RestoreFixture.Save);
            Ludusavi.RestoreResult = _ =>
            {
                Server.Events.Add("ludusavi restore --force");
                return RestoreFixture.Preview(RestoreFixture.Save);
            };
            Service = new AgentService(Files, Ludusavi, null, null, Log.Add)
            {
                Folders = RestoreFixture.Bob,
                PathResolver = Resolver,
                RetryDelay = (_, _) => Task.CompletedTask,
            };
            Service.Notice += (title, text) => Notices.Add(text);
        }

        public void Dispose()
        {
            Service.Dispose();
            Dir.Dispose();
        }
    }

    private static int IndexOf(List<string> events, string prefix) => events.FindIndex(e => e.StartsWith(prefix, StringComparison.Ordinal));

    [Fact]
    public async Task Round_trip_a_backup_uploaded_by_this_agent_restores_in_order()
    {
        using var rig = new Rig();
        // A backup this agent makes and uploads (the real packer) is the one restored.
        rig.Ludusavi.ZipBytes = RestoreFixture.InnerZip("save v1");
        var made = await rig.Service.BackupAsync(rig.Server.Api, RestoreFixture.Key, SaveTriggers.Manual);
        var backupId = made.Backup!.Id;
        // It was made in alice's profile, on another PC: restored into bob's, by a redirect.
        var stored = rig.Server.Store(DownloadOf(rig, backupId), @"C:\Users\alice");
        rig.Ludusavi.ZipBytes = RestoreFixture.InnerZip("save v2, played since");
        rig.Server.Events.Clear();

        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", stored, RestoreFixture.Key));

        Assert.Equal(new CommandResult("succeeded", null), result);
        var ev = rig.Server.Events;
        var download = IndexOf(ev, $"GET /api/v2/agent/backups/{stored}/content");
        var safety = IndexOf(ev, "POST /api/v2/agent/uploads/");
        var start = IndexOf(ev, "POST /api/v2/agent/commands/9/start");
        var force = IndexOf(ev, "ludusavi restore --force");
        var report = IndexOf(ev, "POST /api/v2/agent/commands/9/result");
        Assert.True(download >= 0 && download < safety && safety < start && start < force && force < report, string.Join(" | ", ev));
        Assert.Contains("before_restore", rig.Server.Triggers);

        // Preview and restore: the SAME config folder, the same staging folder, the same file.
        Assert.Equal(2, rig.Ludusavi.Restores.Count);
        Assert.True(rig.Ludusavi.Restores[0].Preview);
        Assert.False(rig.Ludusavi.Restores[1].Preview);
        Assert.Equal(rig.Ludusavi.Restores[0].ConfigDir, rig.Ludusavi.Restores[1].ConfigDir);
        Assert.Equal(rig.Ludusavi.Restores[0].RestorePath, rig.Ludusavi.Restores[1].RestorePath);
        Assert.Equal(RestoreFixture.Title, rig.Ludusavi.Restores[1].Title);
        Assert.Equal(rig.Ludusavi.RestoreConfigs[0], rig.Ludusavi.RestoreConfigs[1]);
        var config = rig.Ludusavi.RestoreConfigs[0];
        Assert.Contains("  - kind: restore\n    source: \"C:/Users/alice\"\n    target: \"C:/Users/bob\"\n", config, StringComparison.Ordinal);
        Assert.Contains("roots: []", config, StringComparison.Ordinal);

        // The staging folder is gone afterwards, and the user was told.
        Assert.Empty(Directory.EnumerateFileSystemEntries(rig.Files.RestoreWorkDir));
        Assert.Single(rig.Notices);
        Assert.Contains(rig.Log, l => l.StartsWith("Restored ELDEN RING", StringComparison.Ordinal));
    }

    private static byte[] DownloadOf(Rig rig, long id)
    {
        using var ms = new MemoryStream();
        var list = rig.Server.Api.ListBackupsAsync(null).GetAwaiter().GetResult();
        var b = list.Single(x => x.Id == id);
        rig.Server.Api.DownloadBackupAsync(id, b.SizeBytes, ms).GetAwaiter().GetResult();
        return ms.ToArray();
    }

    [Fact]
    public async Task The_same_profile_needs_no_redirect()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer(), @"C:\Users\BOB");
        var report = await rig.Service.RestoreAsync(rig.Server.Api, id, null, null);
        Assert.Equal(RestoreOutcome.Restored, report.Outcome);
        Assert.Contains("redirects: []", rig.Ludusavi.RestoreConfigs[0], StringComparison.Ordinal);
        // A local restore asks no one to start it.
        Assert.DoesNotContain(rig.Server.Events, e => e.EndsWith("/start", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_request_cancelled_on_the_web_restores_nothing_but_the_safety_backup_is_kept()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        rig.Server.StartStatus = HttpStatusCode.NotFound;

        await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));

        Assert.Contains("before_restore", rig.Server.Triggers);
        Assert.DoesNotContain(rig.Ludusavi.Restores, r => !r.Preview);
        // The server closed the row: there is nothing to report.
        Assert.DoesNotContain(rig.Server.Events, e => e.EndsWith("/result", StringComparison.Ordinal));
        Assert.Contains(AgentService.NotStartedOnTheWeb, rig.Log);
    }

    [Fact]
    public async Task A_transient_failure_of_start_is_retried_and_the_restore_goes_on()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        rig.Server.StartFailures.Enqueue(HttpStatusCode.ServiceUnavailable);
        rig.Server.StartFailures.Enqueue(HttpStatusCode.TooManyRequests);

        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));

        Assert.Equal(new CommandResult("succeeded", null), result);
        Assert.Equal(3, rig.Server.Events.Count(e => e.EndsWith("/start", StringComparison.Ordinal)));
        Assert.Contains(rig.Ludusavi.Restores, r => !r.Preview);
    }

    [Fact]
    public async Task A_start_that_keeps_failing_replaces_nothing_and_reports_restore_failed()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        rig.Server.StartStatus = HttpStatusCode.InternalServerError;

        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));

        Assert.Equal(new CommandResult("failed", CommandErrors.RestoreFailed), result);
        Assert.Equal(3, rig.Server.Events.Count(e => e.EndsWith("/start", StringComparison.Ordinal)));
        Assert.DoesNotContain(rig.Ludusavi.Restores, r => !r.Preview);
        Assert.Contains("before_restore", rig.Server.Triggers);
    }

    [Fact]
    public async Task A_folder_left_by_a_killed_restore_is_removed_by_the_next_one()
    {
        using var rig = new Rig();
        var leftover = Path.Combine(rig.Files.RestoreWorkDir, "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(Path.Combine(leftover, "staging"));
        File.WriteAllBytes(Path.Combine(leftover, "backup.bin"), new byte[1024]);
        var id = rig.Server.Store(RestoreFixture.Outer());

        var report = await rig.Service.RestoreAsync(rig.Server.Api, id, null, null);

        Assert.Equal(RestoreOutcome.Restored, report.Outcome);
        Assert.False(Directory.Exists(leftover));
        Assert.Empty(Directory.EnumerateFileSystemEntries(rig.Files.RestoreWorkDir));
    }

    [Fact]
    public async Task A_safety_backup_that_cannot_be_stored_stops_the_restore()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        rig.Server.UploadStatus = HttpStatusCode.RequestEntityTooLarge;

        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));

        Assert.Equal(new CommandResult("failed", CommandErrors.BackupFailed), result);
        Assert.DoesNotContain(rig.Server.Events, e => e.EndsWith("/start", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Ludusavi.Restores, r => !r.Preview);
    }

    [Fact]
    public async Task No_current_saves_is_recorded_and_the_restore_goes_on()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        var state = rig.Files.LoadState();
        state.Games[RestoreFixture.Key].LudusaviTitle = RestoreFixture.Title;
        rig.Files.SaveState(state);
        // Ludusavi finds no files for the game now.
        rig.Ludusavi.ZipContent = "";
        var stub = new NoSavesLudusavi(rig.Ludusavi);
        using var svc = new AgentService(rig.Files, stub, null, null, rig.Log.Add) { Folders = RestoreFixture.Bob, PathResolver = rig.Resolver };

        var report = await svc.RestoreAsync(rig.Server.Api, id, null, null);

        Assert.Equal(RestoreOutcome.Restored, report.Outcome);
        Assert.Equal(BackupOutcome.NoSaves, report.SafetyBackup);
        Assert.Contains(rig.Log, l => l.Contains("no current saves", StringComparison.Ordinal));
    }

    /// <summary>The stub, except that a backup finds no save files.</summary>
    private sealed class NoSavesLudusavi(StubLudusavi inner) : ILudusavi
    {
        public string? ManifestId => inner.ManifestId;
        public Task<IDisposable> PrepareAsync(CancellationToken ct = default) => inner.PrepareAsync(ct);
        public Task<string> VersionAsync(CancellationToken ct = default) => inner.VersionAsync(ct);
        public Task<LudusaviResult> PreviewBackupAsync(CancellationToken ct = default) => inner.PreviewBackupAsync(ct);
        public Task<LudusaviResult> BackupAsync(string backupPath, IReadOnlyList<string> titles, CancellationToken ct = default) =>
            Task.FromResult(StubLudusavi.Result());
        public Task<string?> FindBySteamIdAsync(string steamAppId, CancellationToken ct = default) => inner.FindBySteamIdAsync(steamAppId, ct);
        public Task<LudusaviResult> PreviewRestoreAsync(string configDir, string restorePath, string title, CancellationToken ct = default) =>
            inner.PreviewRestoreAsync(configDir, restorePath, title, ct);
        public Task<LudusaviResult> RestoreAsync(string configDir, string restorePath, string title, CancellationToken ct = default) =>
            inner.RestoreAsync(configDir, restorePath, title, ct);
    }

    [Fact]
    public async Task A_hash_mismatch_is_refused_before_anything_is_opened()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        rig.Server.ServeBytes = b => { var c = (byte[])b.Clone(); c[^1] ^= 0xff; return c; };

        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));

        Assert.Equal(new CommandResult("failed", CommandErrors.HashMismatch), result);
        Assert.Empty(rig.Ludusavi.Restores);
        Assert.Empty(Directory.EnumerateFileSystemEntries(rig.Files.RestoreWorkDir));
    }

    [Fact]
    public async Task A_download_larger_than_recorded_is_refused()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        rig.Server.ServeBytes = b => [.. b, 0];
        rig.Server.DeclaredLength = null;

        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));

        Assert.Equal(new CommandResult("failed", CommandErrors.DownloadFailed), result);
        Assert.Empty(rig.Ludusavi.Restores);
    }

    [Fact]
    public async Task A_backup_the_server_no_longer_lists_is_download_failed()
    {
        using var rig = new Rig();
        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", 12345, RestoreFixture.Key));
        Assert.Equal(new CommandResult("failed", CommandErrors.DownloadFailed), result);
    }

    [Fact]
    public async Task A_backup_of_another_game_is_unknown_game()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer(mappingName: "Hades"));
        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));
        Assert.Equal(new CommandResult("failed", CommandErrors.UnknownGame), result);
        Assert.Empty(rig.Ludusavi.Restores);
    }

    [Fact]
    public async Task A_game_this_computer_does_not_have_is_unknown_game()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer(), gameKey: "steam:42");
        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, "steam:42"));
        Assert.Equal(new CommandResult("failed", CommandErrors.UnknownGame), result);
    }

    public static TheoryData<string, byte[]> TamperedArchives() => new()
    {
        { "registry.yaml beside the zip", RestoreFixture.Outer(extra: z => z.CreateEntry("registry.yaml")) },
        { "registry.yaml inside the zip", RestoreFixture.Outer(inner: RestoreFixture.InnerZip(extra: z => z.CreateEntry("registry.yaml"))) },
        { "a traversing entry", RestoreFixture.Outer(extra: z => z.CreateEntry("../evil.txt")) },
        { "a folder entry", RestoreFixture.Outer(extra: z => z.CreateEntry("sub/evil.txt")) },
        { "a second zip", RestoreFixture.Outer(extra: z => z.CreateEntry("backup-2.zip")) },
        {
            "too many entries",
            RestoreFixture.Outer(extra: z => { for (var i = 0; i < 4; i++) z.CreateEntry($"x{i}"); })
        },
        {
            // 4 MB of zeros deflates to a few KB: more than the server recorded once unpacked.
            "expands past its recorded size",
            RestoreFixture.Outer(inner: new byte[4 * 1024 * 1024], level: CompressionLevel.Optimal)
        },
        { "not an archive", Encoding.ASCII.GetBytes("this is not a zip file at all") },
    };

    [Theory]
    [MemberData(nameof(TamperedArchives))]
    public async Task A_tampered_archive_is_unsafe_and_nothing_runs(string why, byte[] archive)
    {
        using var rig = new Rig();
        var id = rig.Server.Store(archive);
        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));
        Assert.True(result == new CommandResult("failed", CommandErrors.UnsafeArchive), why);
        Assert.Empty(rig.Ludusavi.Restores);
        Assert.DoesNotContain(rig.Server.Events, e => e.StartsWith("POST /api/v2/agent/uploads", StringComparison.Ordinal));
    }

    [Theory]
    // SPIKE finding 7, both tampered backups: a file outside the game's folder, and one that
    // climbs out of it (as Ludusavi reports it, already normalised, and as written).
    [InlineData("C:/Users/bob/AppData/Roaming/outside/pwned.txt")]
    [InlineData("C:/Users/bob/AppData/Roaming/EldenRing/76561198000000000/../../../outside2/x.txt")]
    [InlineData("C:/Users/bob/outside2/x.txt")]
    [InlineData("C:/Users/bob/AppData/Roaming/Microsoft/Windows/Start Menu/Programs/Startup/run.txt")]
    public async Task One_target_outside_the_game_refuses_the_whole_restore(string bad)
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        rig.Ludusavi.RestorePreview = _ => RestoreFixture.Preview(RestoreFixture.Save, bad);

        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));

        Assert.Equal(new CommandResult("failed", CommandErrors.UnsafeArchive), result);
        // Refused before the safety backup, the start and the restore.
        Assert.DoesNotContain(rig.Ludusavi.Restores, r => !r.Preview);
        Assert.DoesNotContain(rig.Server.Events, e => e.StartsWith("POST /api/v2/agent/uploads", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Server.Events, e => e.EndsWith("/start", StringComparison.Ordinal));
        Assert.Contains(rig.Notices, n => n.Contains("nothing was restored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unchanged_saves_are_not_uploaded_again_while_their_backup_is_on_the_server()
    {
        using var rig = new Rig();
        var made = await rig.Service.BackupAsync(rig.Server.Api, RestoreFixture.Key, SaveTriggers.Manual);
        Assert.Equal(BackupOutcome.Uploaded, made.Outcome);
        var id = rig.Server.Store(RestoreFixture.Outer());

        var report = await rig.Service.RestoreAsync(rig.Server.Api, id, null, null);

        Assert.Equal(RestoreOutcome.Restored, report.Outcome);
        Assert.Equal(BackupOutcome.Unchanged, report.SafetyBackup);
        Assert.DoesNotContain("before_restore", rig.Server.Triggers);
    }

    [Fact]
    public async Task Unchanged_saves_whose_backup_was_deleted_are_backed_up_before_the_restore()
    {
        // CISO review: the owner deletes the newest backup, then restores an older one. The
        // saves equal the deleted upload, and the restore is about to overwrite the only copy.
        using var rig = new Rig();
        var made = await rig.Service.BackupAsync(rig.Server.Api, RestoreFixture.Key, SaveTriggers.Manual);
        rig.Server.Delete(made.Backup!.Id);
        var id = rig.Server.Store(RestoreFixture.Outer());

        var report = await rig.Service.RestoreAsync(rig.Server.Api, id, null, null);

        Assert.Equal(RestoreOutcome.Restored, report.Outcome);
        Assert.Equal(BackupOutcome.Uploaded, report.SafetyBackup);
        Assert.Contains("before_restore", rig.Server.Triggers);
    }

    [Fact]
    public async Task A_folder_swapped_for_a_junction_after_the_check_is_caught_before_the_write()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        // The safety backup and /start take time; meanwhile the save folder becomes a junction.
        rig.Server.OnStart = () => rig.Resolver.Links[@"C:\Users\bob\AppData\Roaming\EldenRing"] = @"C:\Users\bob\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup";

        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));

        Assert.Equal(new CommandResult("failed", CommandErrors.UnsafeArchive), result);
        Assert.DoesNotContain(rig.Ludusavi.Restores, r => !r.Preview);
        Assert.Contains(rig.Server.Events, e => e.EndsWith("/start", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_save_file_whose_header_understates_its_size_is_refused()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer(inner: RestoreFixture.Understated(RestoreFixture.InnerZip(new string('x', 200_000)))));

        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));

        Assert.Equal(new CommandResult("failed", CommandErrors.UnsafeArchive), result);
        Assert.Empty(rig.Ludusavi.Restores);
    }

    [Fact]
    public async Task A_junction_under_the_save_folder_that_leads_elsewhere_is_refused()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        rig.Resolver.Links[@"C:\Users\bob\AppData\Roaming\EldenRing"] = @"C:\Windows\System32";

        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));

        Assert.Equal(new CommandResult("failed", CommandErrors.UnsafeArchive), result);
        Assert.DoesNotContain(rig.Ludusavi.Restores, r => !r.Preview);
    }

    [Fact]
    public async Task A_profile_folder_that_is_itself_a_junction_still_restores()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        // AppData moved to another drive: the allowed folders are followed the same way.
        rig.Resolver.Links[@"C:\Users\bob\AppData"] = @"D:\Profiles\bob\AppData";

        var report = await rig.Service.RestoreAsync(rig.Server.Api, id, null, null);

        Assert.Equal(RestoreOutcome.Restored, report.Outcome);
    }

    [Fact]
    public async Task Registry_entries_in_the_preview_are_refused()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        rig.Ludusavi.RestorePreview = _ => RestoreFixture.Preview(RestoreFixture.Title, 1, RestoreFixture.Save);
        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));
        Assert.Equal(new CommandResult("failed", CommandErrors.UnsafeArchive), result);
    }

    [Fact]
    public async Task A_restore_that_writes_a_file_the_preview_did_not_list_is_reported_failed()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        rig.Ludusavi.RestoreResult = _ => RestoreFixture.Preview(RestoreFixture.Save, "C:/Users/bob/AppData/Roaming/EldenRing/1/extra.sl2");
        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));
        Assert.Equal(new CommandResult("failed", CommandErrors.RestoreFailed), result);
    }

    [Fact]
    public async Task A_custom_games_own_folder_is_allowed()
    {
        using var rig = new Rig();
        var settings = rig.Files.LoadSettings();
        settings.CustomGames.Add(new CustomGame(RestoreFixture.Title, @"D:\Games\Saves [GOTY]"));
        rig.Files.SaveSettings(settings);
        var id = rig.Server.Store(RestoreFixture.Outer());
        rig.Ludusavi.RestorePreview = _ => RestoreFixture.Preview("D:/Games/Saves [GOTY]/slot1/save.dat");
        rig.Ludusavi.RestoreResult = rig.Ludusavi.RestorePreview;

        var report = await rig.Service.RestoreAsync(rig.Server.Api, id, null, null);

        Assert.Equal(RestoreOutcome.Restored, report.Outcome);
    }

    [Fact]
    public async Task The_manifests_dangerous_entries_are_dropped_and_logged()
    {
        using var rig = new Rig();
        var id = rig.Server.Store(RestoreFixture.Outer());
        rig.Ludusavi.RestorePreview = _ => RestoreFixture.Preview(RestoreFixture.Save, "C:/Users/bob/.ssh/authorized_keys");

        var result = await rig.Service.ExecuteAsync(rig.Server.Api, new AgentCommand(9, "restore", id, RestoreFixture.Key));

        Assert.Equal(CommandErrors.UnsafeArchive, result.ErrorCode);
        Assert.Contains(rig.Log, l => l.Contains("<home>/.ssh", StringComparison.Ordinal));
        Assert.Contains(rig.Log, l => l.Contains("<winDir>/EldenRing.ini", StringComparison.Ordinal));
        Assert.Contains(rig.Log, l => l.Contains("C:/EldenRing/Saves", StringComparison.Ordinal));
    }
}

public class RestoreGuardTests
{
    private static RestoreGuard Guard(StubResolver? resolver = null, IReadOnlyList<string>? custom = null)
    {
        var rules = ManifestRules.Embedded;
        var game = ManifestReader.Read(new StringReader(RestoreFixture.Manifest), RestoreFixture.Title);
        var roots = new[] { new RestoreRoot(@"D:\SteamLibrary", true), new RestoreRoot(@"E:\Games", false) };
        var r = resolver ?? new StubResolver();
        return new RestoreGuard(rules,
            AllowList.Build(rules, game, RestoreFixture.Bob, roots, custom ?? []),
            AllowList.Build(rules, game, RestoreFixture.Bob, roots, custom ?? [], r.Resolve),
            r, RestoreFixture.Bob.WindowsDir);
    }

    private static string? Refusal(string target, StubResolver? resolver = null)
    {
        try
        {
            Guard(resolver).Check(RestoreFixture.Preview(target), RestoreFixture.Title);
            return null;
        }
        catch (RestoreFailedException e)
        {
            Assert.Equal(CommandErrors.UnsafeArchive, e.ErrorCode);
            return e.Message;
        }
    }

    [Theory]
    [InlineData(RestoreFixture.Save)]
    [InlineData("C:/USERS/BOB/APPDATA/ROAMING/eldenring/1/ER0000.sl2")]            // case-insensitive
    [InlineData(@"C:\Users\bob\AppData\Roaming\EldenRing\GraphicsConfig.xml")]
    [InlineData("D:/SteamLibrary/steamapps/common/ELDEN RING/Saves/a.sav")]          // <base>, a Steam library
    public void Targets_inside_the_games_save_locations_pass(string target) =>
        Assert.Null(Refusal(target));

    [Theory]
    [InlineData("C:/Users/bob/AppData/Roaming/EldenRing/1/save.sl2:hidden", "alternate data stream")]
    [InlineData("C:/Users/bob/AppData/Roaming/EldenRing/1/CON", "device name")]
    [InlineData("C:/Users/bob/AppData/Roaming/EldenRing/1/nul.txt", "device name")]
    [InlineData("C:/Users/bob/AppData/Roaming/EldenRing/COM1/x", "device name")]
    [InlineData("C:/Users/bob/AppData/Roaming/EldenRing/1/LPT9.sav", "device name")]
    [InlineData(@"\\?\C:\Users\bob\AppData\Roaming\EldenRing\1\x", "a character")]
    [InlineData(@"\\server\share\EldenRing\x", "network")]
    [InlineData("//server/share/EldenRing/x", "network")]
    [InlineData("C:/Users/BOB~1/AppData/Roaming/EldenRing/1/x", "short (8.3)")]
    [InlineData("C:/Users/bob/AppData/Roaming/EldenRing/1/x.", "dot or a space")]
    [InlineData("C:/Users/bob/AppData/Roaming/EldenRing/1/x ", "dot or a space")]
    [InlineData("C:/Users/bob/AppData/Roaming/EldenRing/1 /x", "dot or a space")]
    [InlineData("Users/bob/AppData/Roaming/EldenRing/1/x", "not on a drive")]
    [InlineData("C:/Users/bob/AppData/Roaming/EldenRing/1/../../../x", "'..'")]
    public void Every_windows_path_rule_refuses(string target, string because)
    {
        var why = Refusal(target);
        Assert.NotNull(why);
        Assert.Contains(because, why, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".exe")]
    [InlineData(".DLL")]
    [InlineData(".bat")]
    [InlineData(".cmd")]
    [InlineData(".ps1")]
    [InlineData(".psm1")]
    [InlineData(".vbs")]
    [InlineData(".js")]
    [InlineData(".jse")]
    [InlineData(".wsf")]
    [InlineData(".hta")]
    [InlineData(".lnk")]
    [InlineData(".scr")]
    [InlineData(".msi")]
    [InlineData(".com")]
    [InlineData(".cpl")]
    [InlineData(".msc")]
    [InlineData(".jar")]
    [InlineData(".reg")]
    [InlineData(".url")]
    [InlineData(".scf")]
    [InlineData(".settingcontent-ms")]
    [InlineData(".asi")]
    [InlineData(".ocx")]
    [InlineData(".sys")]
    [InlineData(".vbe")]
    [InlineData(".appref-ms")]
    public void Executables_are_refused_even_inside_the_save_folder(string ext)
    {
        var why = Refusal($"C:/Users/bob/AppData/Roaming/EldenRing/1/payload{ext}");
        Assert.Contains("a program file", why, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("C:/Users/bob/AppData/Roaming/EldenRingX/1/x")]                     // a neighbour, not inside
    [InlineData("C:/Users/bob/AppData/Roaming/notes.txt")]                          // beside the game's folder
    [InlineData("C:/Users/bob/Documents/Saved Games/Hades/x")]                      // another game's location
    [InlineData("C:/Windows/EldenRing.ini")]                                         // <winDir>: dropped
    [InlineData("C:/EldenRing/Saves/x")]                                              // drive-absolute: dropped
    [InlineData("C:/Users/bob/.ssh/id_ed25519")]                                     // .ssh: dropped
    [InlineData("C:/Users/alice/AppData/Roaming/EldenRing/1/x")]                     // another profile
    [InlineData("E:/Games/OTHER GAME/Saves/x")]                                       // another install folder
    public void Targets_outside_the_allow_list_are_refused(string target) =>
        Assert.NotNull(Refusal(target));

    [Fact]
    public void A_link_is_followed_and_the_place_it_leads_is_checked()
    {
        var r = new StubResolver();
        r.Links[@"C:\Users\bob\AppData\Roaming\EldenRing\1"] = @"C:\Users\bob\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup";
        var why = Refusal("C:/Users/bob/AppData/Roaming/EldenRing/1/x.txt", r);
        Assert.Contains("leads through a link", why, StringComparison.Ordinal);

        var inside = new StubResolver();
        inside.Links[@"C:\Users\bob\AppData\Roaming\EldenRing\1"] = @"C:\Users\bob\AppData\Roaming\EldenRing\2";
        Assert.Null(Refusal("C:/Users/bob/AppData/Roaming/EldenRing/1/x.txt", inside));
    }

    [Fact]
    public void A_preview_of_two_games_or_another_game_is_refused()
    {
        var two = new LudusaviResult(new Dictionary<string, LudusaviGame>(StringComparer.Ordinal)
        {
            [RestoreFixture.Title] = new(RestoreFixture.Title, "Processed", "Different", 1, 1, false, null, [RestoreFixture.Save]),
            ["Hades"] = new("Hades", "Processed", "Different", 1, 1, false, null, ["C:/Users/bob/Documents/Saved Games/Hades/x"]),
        }, false, []);
        Assert.Throws<RestoreFailedException>(() => Guard().Check(two, RestoreFixture.Title));
        Assert.Throws<RestoreFailedException>(() => Guard().Check(RestoreFixture.Preview("Hades", 0, RestoreFixture.Save), RestoreFixture.Title));
    }
}

public class ManifestTests
{
    [Fact]
    public void Reads_one_games_windows_locations_and_install_folders()
    {
        var game = ManifestReader.Read(new StringReader(RestoreFixture.Manifest), RestoreFixture.Title)!;
        Assert.DoesNotContain("<xdgData>/EldenRing", game.Files);         // linux only
        Assert.Contains("<winAppData>/EldenRing/<storeUserId>", game.Files);
        Assert.Contains("<base>/Saves", game.Files);
        Assert.Equal(["ELDEN RING"], game.InstallDirs);
        Assert.Null(ManifestReader.Read(new StringReader(RestoreFixture.Manifest), "Not In The List"));
    }

    [Fact]
    public void A_manifest_using_yaml_features_it_never_uses_is_refused()
    {
        const string yaml = "---\n&a Elden Ring:\n  files: {}\n";
        Assert.Throws<InvalidDataException>(() => ManifestReader.Read(new StringReader(yaml), "Elden Ring"));
    }

    [Fact]
    public void The_shared_rules_drop_and_keep_their_own_examples()
    {
        var rules = ManifestRules.Embedded;
        Assert.NotEmpty(rules.DropExamples);
        foreach (var p in rules.DropExamples) Assert.True(rules.DropReason(p) is not null, $"not dropped: {p}");
        foreach (var p in rules.KeepExamples) Assert.True(rules.DropReason(p) is null, $"dropped: {p} ({rules.DropReason(p)})");
    }

    [Fact]
    public void Dropped_entries_never_reach_the_allow_list()
    {
        var game = ManifestReader.Read(new StringReader(RestoreFixture.Manifest), RestoreFixture.Title);
        var list = AllowList.Build(ManifestRules.Embedded, game, RestoreFixture.Bob, [], []);
        var dropped = list.Dropped.Select(d => d.Path).ToList();
        Assert.Contains("<home>/.ssh", dropped);
        Assert.Contains("<winDir>/EldenRing.ini", dropped);
        Assert.Contains("C:/EldenRing/Saves", dropped);
        Assert.Contains("<winAppData>/Microsoft/Windows/Start Menu/Programs/Startup", dropped);
        Assert.False(list.Matches(@"C:\Users\bob\.ssh\x"));
        Assert.True(list.Matches(@"C:\Users\bob\AppData\Roaming\EldenRing\123\x"));
        // <storeUserId> is ONE segment: it does not stand for the folder and everything below.
        Assert.False(list.Matches(@"C:\Users\bob\AppData\Roaming\EldenRing"));
    }

    [Theory]
    [InlineData("save*.dat", "save1.dat", true)]
    [InlineData("save*.dat", "save1.txt", false)]
    [InlineData("slot?", "slot1", true)]
    [InlineData("slot?", "slot10", false)]
    [InlineData("[ab]x", "bx", true)]
    [InlineData("[!ab]x", "bx", false)]
    [InlineData("Game [[]GOTY[]]", "Game [GOTY]", true)]
    [InlineData("Game [[]GOTY[]]", "Game G", false)]
    [InlineData("<storeUserId>", "76561198000000000", true)]
    public void Glob_segments_match_like_ludusavis(string glob, string segment, bool matches) =>
        Assert.Equal(matches, AllowList.GlobRegex(glob, "bob")!.IsMatch(segment));
}

public class WinPathTests
{
    [Theory]
    [InlineData("c:/a/./b//c", @"C:\a\b\c")]
    [InlineData(@"D:\Games\x", @"D:\Games\x")]
    [InlineData("C:/", @"C:\")]
    public void Normalises(string raw, string expected)
    {
        Assert.True(WinPath.TryNormalise(raw, out var n, out _));
        Assert.Equal(expected, n);
    }

    [Theory]
    [InlineData(@"C:\a\b", @"C:\A", true)]
    [InlineData(@"C:\ab", @"C:\a", false)]
    [InlineData(@"C:\a", @"C:\a", true)]
    public void Is_under_is_on_a_segment_boundary(string path, string folder, bool under) =>
        Assert.Equal(under, WinPath.IsUnder(path, folder));

    [Fact]
    public void A_path_too_long_or_too_deep_is_refused_before_anything_matches_it()
    {
        // 16k segments once overflowed the allow-list's recursive match (CISO review).
        var deep = "C:/Users/bob/AppData/Roaming/EldenRing/" + string.Join('/', Enumerable.Repeat("a", 200));
        Assert.False(WinPath.TryNormalise(deep, out _, out var why));
        Assert.Contains("too deep", why, StringComparison.Ordinal);
        var huge = "C:/Users/bob/AppData/Roaming/EldenRing/" + string.Join('/', Enumerable.Repeat("a", 16_000));
        Assert.False(WinPath.TryNormalise(huge, out _, out why));
        Assert.Contains("too long", why, StringComparison.Ordinal);
        Assert.True(WinPath.TryNormalise("C:/" + string.Join('/', Enumerable.Repeat("abc", 100)), out _, out _));
    }
}

public class RestoreConfigTests
{
    [Fact]
    public void Roots_are_escaped_as_globs_and_a_drive_root_keeps_its_slash()
    {
        var yaml = LudusaviConfig.Render(@"C:\w", [new LudusaviRoot(@"D:\Games [old]", "other"), new LudusaviRoot(@"E:\", "other")], []);
        Assert.Contains("path: \"D:/Games [[]old[]]\"", yaml, StringComparison.Ordinal);
        Assert.Contains("path: \"E:/\"", yaml, StringComparison.Ordinal);
        Assert.Equal("F:/", LudusaviConfig.FolderGlob(@"F:\"));
    }

    [Fact]
    public void A_redirect_is_restore_only_and_quoted()
    {
        var yaml = LudusaviConfig.Render(@"C:\w", [], [], [new LudusaviRedirect(@"C:\Users\al""ice", @"C:\Users\bob")], @"C:\stage");
        Assert.Contains("redirects:\n  - kind: restore\n    source: \"C:/Users/al\\\"ice\"\n    target: \"C:/Users/bob\"\n", yaml, StringComparison.Ordinal);
        Assert.Contains("restore:\n  path: \"C:\\\\stage\"", yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void A_restore_preview_lists_every_target_and_the_registry()
    {
        var r = LudusaviRunner.Parse("""
            {"games":{"G":{"decision":"Processed","change":"Different",
              "files":{"C:/a/x":{"bytes":1,"change":"Different","originalPath":"C:/old/x"}},
              "registry":{"HKEY_CURRENT_USER/Software/G":{"change":"New"}}}}}
            """);
        Assert.Equal(["C:/a/x"], r.Games["G"].Paths);
        Assert.Equal(1, r.Games["G"].Registry);
    }
}

public class RestoreTextTests
{
    private static readonly GameTracker.Agent.Api.SaveBackup Backup = new(
        7, "steam:570", "Dota 2", 2048, new string('a', 64), "Gaming PC", null, "manual", false,
        new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public void The_confirmation_names_the_backup_and_the_three_effects()
    {
        var text = GameTracker.Agent.Presentation.StatusText.RestoreConfirmation("Dota 2", Backup);
        Assert.Contains("Restore Dota 2", text, StringComparison.Ordinal);
        Assert.Contains("made on Gaming PC", text, StringComparison.Ordinal);
        Assert.Contains("backed up first", text, StringComparison.Ordinal);
        Assert.Contains("replaced by this backup", text, StringComparison.Ordinal);
        Assert.Contains("Close the game", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(GameTracker.Agent.BackupOutcome.Uploaded, "were backed up first")]
    [InlineData(GameTracker.Agent.BackupOutcome.Unchanged, "already on the server")]
    [InlineData(GameTracker.Agent.BackupOutcome.NoSaves, "had no saves")]
    public void The_result_says_what_happened_to_the_saves_it_replaced(GameTracker.Agent.BackupOutcome safety, string expected)
    {
        var report = new GameTracker.Agent.RestoreReport("steam:570", "Dota 2", GameTracker.Agent.RestoreOutcome.Restored, safety, 2);
        var text = GameTracker.Agent.Presentation.StatusText.RestoreDone(report);
        Assert.StartsWith("Dota 2 was restored (2 files).", text, StringComparison.Ordinal);
        Assert.Contains(expected, text, StringComparison.Ordinal);
    }
}
