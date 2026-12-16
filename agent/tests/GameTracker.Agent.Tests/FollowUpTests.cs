using System.Net;
using System.Text;
using System.Text.Json;
using GameTracker.Agent.Api;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Presentation;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent.Tests;

// The AG-3 follow-ups: the manifest pin, Changed after a failed upload, a lost "complete",
// a scan without Ludusavi, a cancelled command, and what the window stands on.

public class ManifestPinTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    private static ManifestPin Pin(string content) =>
        new(Commit, ManifestPin.UrlFor(Commit), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant());

    [Fact]
    public void The_placeholder_a_branch_or_another_url_is_not_a_pin()
    {
        Assert.True(Pin("x").IsPinned);
        Assert.False(new ManifestPin(new string('0', 40), ManifestPin.UrlFor(new string('0', 40)), Pin("x").Sha256).IsPinned);
        Assert.False((Pin("x") with { Sha256 = new string('0', 64) }).IsPinned);
        // A moving branch is not a pin, nor is any other host or repository.
        Assert.False((Pin("x") with { Url = ManifestPin.RawPrefix + "master" + ManifestPin.FilePath }).IsPinned);
        Assert.False((Pin("x") with { Url = "https://example.com/" + Commit + ManifestPin.FilePath }).IsPinned);
        Assert.False((Pin("x") with { Commit = "master" }).IsPinned);
    }

    [Fact]
    public void The_embedded_pin_carries_a_manifest_entry_from_the_repo_file()
    {
        var m = LudusaviPin.Embedded.Manifest;
        Assert.NotNull(m);
        Assert.StartsWith(ManifestPin.RawPrefix, m.Url, StringComparison.Ordinal);
        // Pinned, or the all-zero placeholder the agent refuses: never a half-filled pin.
        var placeholder = m.Commit == new string('0', 40) && m.Sha256 == new string('0', 64);
        Assert.True(m.IsPinned || placeholder, "agent/ludusavi.json manifest is neither pinned nor the placeholder");
    }

    [Fact]
    public async Task An_unpinned_build_refuses_and_fetches_nothing()
    {
        using var t = new TempDir();
        var h = new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.OK, "x"));
        var store = new ManifestStore(new HttpClient(h), new ManifestPin(new string('0', 40), ManifestPin.UrlFor(new string('0', 40)), new string('0', 64)), t.Path);
        var e = await Assert.ThrowsAsync<LudusaviException>(() => store.EnsureAsync());
        Assert.Equal(LudusaviFailure.GameList, e.Reason);
        Assert.Empty(h.Requests);
        Assert.Null(store.Id);
    }

    [Fact]
    public async Task The_pinned_file_is_downloaded_from_the_pinned_commit_checked_and_then_kept()
    {
        using var t = new TempDir();
        const string content = "Some Game:\n  files: {}\n";
        var h = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        var store = new ManifestStore(new HttpClient(h), Pin(content), t.Path);

        (await store.EnsureAsync()).Dispose();
        (await store.EnsureAsync()).Dispose();   // already in place and matching: not fetched again

        var only = Assert.Single(h.Requests);
        Assert.Equal($"/mtkennerly/ludusavi-manifest/{Commit}/data/manifest.yaml", only.Path);
        Assert.Equal(content, File.ReadAllText(store.FilePath));
        Assert.Equal(Pin(content).Sha256, store.Id);
    }

    [Fact]
    public async Task A_download_that_does_not_match_is_never_put_where_ludusavi_reads_it()
    {
        using var t = new TempDir();
        var h = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Evil:\n  files: {}\n") });
        var store = new ManifestStore(new HttpClient(h), Pin("the real one"), t.Path);
        var e = await Assert.ThrowsAsync<LudusaviException>(() => store.EnsureAsync());
        Assert.Equal(LudusaviFailure.GameList, e.Reason);
        Assert.False(File.Exists(store.FilePath));
        Assert.Empty(Directory.GetFiles(t.Path));
    }

    [Fact]
    public async Task A_tampered_local_copy_is_replaced_by_the_pinned_one()
    {
        using var t = new TempDir();
        const string content = "real";
        File.WriteAllText(Path.Combine(t.Path, "manifest.yaml"), "edited by hand");
        var h = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        var store = new ManifestStore(new HttpClient(h), Pin(content), t.Path);
        (await store.EnsureAsync()).Dispose();
        Assert.Equal(content, File.ReadAllText(store.FilePath));
    }

    [Fact]
    public async Task The_checked_file_is_held_readable_but_unchangeable_until_the_run_is_over()
    {
        using var t = new TempDir();
        const string content = "real";
        var h = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        var store = new ManifestStore(new HttpClient(h), Pin(content), t.Path);
        using (var lease = await store.EnsureAsync())
        {
            // Ludusavi can read it while the lease is held...
            using (var reader = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                Assert.Equal(content.Length, reader.Length);
            }
            // ...and on Windows, which enforces sharing modes, nobody can rewrite it (CISO N1).
            if (OperatingSystem.IsWindows())
            {
                Assert.ThrowsAny<IOException>(() => File.WriteAllText(store.FilePath, "swapped"));
            }
        }
        File.WriteAllText(store.FilePath, "edited after the run");   // released: writable again
        (await store.EnsureAsync()).Dispose();                        // and checked again before the next
        Assert.Equal(content, File.ReadAllText(store.FilePath));
    }

    [Fact]
    public async Task A_stalled_download_ends_as_a_game_list_failure_not_a_hang()
    {
        using var t = new TempDir();
        var h = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) });
        var store = new ManifestStore(new HttpClient(h), Pin("x"), t.Path, TimeSpan.FromMilliseconds(200));
        var e = await Assert.ThrowsAsync<LudusaviException>(() => store.EnsureAsync());
        Assert.Equal(LudusaviFailure.GameList, e.Reason);
        Assert.Contains("in time", e.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(store.FilePath));
    }

    [Fact]
    public async Task A_file_that_cannot_be_written_is_a_game_list_failure()
    {
        using var t = new TempDir();
        // The config folder is a FILE: creating the folder fails with an IOException, which
        // must surface as a LudusaviException so the scan still reports its games (Architect N1).
        var notAFolder = t.Write("cfg", "x");
        var h = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("x") });
        var store = new ManifestStore(new HttpClient(h), Pin("x"), notAFolder);
        var e = await Assert.ThrowsAsync<LudusaviException>(() => store.EnsureAsync());
        Assert.Equal(LudusaviFailure.GameList, e.Reason);
    }

    [Fact]
    public async Task The_installed_copy_is_used_and_nothing_is_downloaded()
    {
        using var t = new TempDir();
        const string content = "Some Game:\n  files: {}\n";
        var bundled = t.Write("ludusavi-manifest.yaml", content);
        var h = new FakeHandler(_ => FakeHandler.Empty(HttpStatusCode.NotFound));
        var store = new ManifestStore(new HttpClient(h), Pin(content), t.Combine("cfg"), bundledPath: bundled);

        (await store.EnsureAsync()).Dispose();

        Assert.Empty(h.Requests);   // GitHub no longer serving the pinned commit changes nothing
        Assert.Equal(content, File.ReadAllText(store.FilePath));
        Assert.Equal(content, File.ReadAllText(bundled));   // the installed copy is read, never moved
    }

    [Fact]
    public async Task An_installed_copy_that_is_not_the_pin_is_never_used_and_the_pin_is_downloaded()
    {
        using var t = new TempDir();
        const string content = "real";
        var bundled = t.Write("ludusavi-manifest.yaml", "an older or edited list");
        var h = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        var log = new List<string>();
        var store = new ManifestStore(new HttpClient(h), Pin(content), t.Combine("cfg"), bundledPath: bundled, log: log.Add);

        (await store.EnsureAsync()).Dispose();

        Assert.Single(h.Requests);
        // Said in the log: a damaged or edited install is visible before the download stops working.
        Assert.Contains(log, l => l.Contains("was not used", StringComparison.Ordinal) && l.Contains(bundled, StringComparison.Ordinal));
        Assert.Equal(content, File.ReadAllText(store.FilePath));
        Assert.Equal("manifest.yaml", Path.GetFileName(Assert.Single(Directory.GetFiles(t.Combine("cfg")))));
    }

    [Fact]
    public async Task A_wrong_installed_copy_and_a_failed_download_place_nothing()
    {
        using var t = new TempDir();
        var bundled = t.Write("ludusavi-manifest.yaml", "not the pin");
        var h = new FakeHandler(_ => FakeHandler.Empty(HttpStatusCode.NotFound));
        var store = new ManifestStore(new HttpClient(h), Pin("real"), t.Combine("cfg"), bundledPath: bundled);

        var e = await Assert.ThrowsAsync<LudusaviException>(() => store.EnsureAsync());
        Assert.Equal(LudusaviFailure.GameList, e.Reason);
        Assert.Contains("404", e.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(store.FilePath));
    }

    [Fact]
    public async Task A_missing_installed_copy_is_said_in_the_log_and_an_unreadable_one_falls_back()
    {
        using var t = new TempDir();
        const string content = "real";
        var h = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        var log = new List<string>();
        var missing = new ManifestStore(new HttpClient(h), Pin(content), t.Combine("cfg"), bundledPath: t.Combine("nope.yaml"), log: log.Add);
        (await missing.EnsureAsync()).Dispose();
        Assert.Contains(log, l => l.Contains("is missing", StringComparison.Ordinal));

        // A folder where the file should be: not a file Ludusavi could use, so the download.
        Directory.CreateDirectory(t.Combine("odd.yaml"));
        File.Delete(missing.FilePath);
        var odd = new ManifestStore(new HttpClient(h), Pin(content), t.Combine("cfg"), bundledPath: t.Combine("odd.yaml"), log: log.Add);
        (await odd.EnsureAsync()).Dispose();
        Assert.Equal(content, File.ReadAllText(odd.FilePath));
        Assert.Equal(2, h.Requests.Count);
    }

    [Fact]
    public async Task A_stale_placed_copy_is_replaced_from_the_installed_one_after_an_upgrade()
    {
        using var t = new TempDir();
        const string content = "the new pin";
        Directory.CreateDirectory(t.Combine("cfg"));
        File.WriteAllText(t.Combine("cfg", "manifest.yaml"), "the previous release's pin");
        var bundled = t.Write("ludusavi-manifest.yaml", content);
        var h = new FakeHandler(_ => FakeHandler.Empty(HttpStatusCode.NotFound));
        var store = new ManifestStore(new HttpClient(h), Pin(content), t.Combine("cfg"), bundledPath: bundled);

        (await store.EnsureAsync()).Dispose();

        Assert.Empty(h.Requests);
        Assert.Equal(content, File.ReadAllText(store.FilePath));
    }

    /// <summary>A body that never sends a byte until it is cancelled.</summary>
    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task An_oversized_answer_is_refused()
    {
        using var t = new TempDir();
        var big = new ByteArrayContent(new byte[16]);
        big.Headers.ContentLength = ManifestStore.MaxBytes + 1;
        var h = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = big });
        var store = new ManifestStore(new HttpClient(h), Pin("x"), t.Path);
        await Assert.ThrowsAsync<LudusaviException>(() => store.EnsureAsync());
        Assert.False(File.Exists(store.FilePath));
    }
}

/// <summary>The real runner against a stand-in program: a .cmd on Windows, a shell script
/// elsewhere, so this runs on the CI that matters (windows-latest) as well as here.</summary>
public class LudusaviRunnerProcessTests
{
    private static string StandIn(TempDir t)
    {
        const string json = """{"errors":{},"games":{"G":{"decision":"Processed","change":"Same","files":{"C:/Saves/G/a.sav":{"bytes":5}}}}}""";
        if (OperatingSystem.IsWindows())
        {
            return t.Write("ludusavi.cmd", "@echo off\r\necho %* > \"%~dp0args.txt\"\r\necho " + json + "\r\n");
        }
        var exe = t.Write("ludusavi", "#!/bin/sh\necho \"$@\" > \"$(dirname \"$0\")/args.txt\"\nprintf '%s' '" + json + "'\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return exe;
    }

    [Fact]
    public async Task Every_command_carries_the_agents_config_and_no_manifest_download()
    {
        using var t = new TempDir();
        var runner = new LudusaviRunner(StandIn(t), t.Combine("cfg"), null);
        Directory.CreateDirectory(t.Combine("cfg"));

        var preview = await runner.PreviewBackupAsync();
        Assert.Equal(5, preview.Games["G"].Bytes);
        Assert.Contains("--no-manifest-update", File.ReadAllText(t.Combine("args.txt")), StringComparison.Ordinal);

        await runner.BackupAsync(t.Combine("out"), ["G"]);
        var args = File.ReadAllText(t.Combine("args.txt"));
        Assert.Contains("--no-manifest-update", args, StringComparison.Ordinal);
        Assert.DoesNotContain("manifest update", args, StringComparison.Ordinal);
    }
}

public class FollowUpServiceTests
{
    private static AgentApi Api(FakeHandler h) => new(new HttpClient(h), ServerAddress.Parse("https://gt.example"), "gt_pat_t");

    [Fact]
    public void A_local_backup_that_never_reached_the_server_counts_as_changed()
    {
        // Ludusavi compares with its LOCAL backup, so after a failed upload the next scan says
        // "Same"; only the zip's hash shows the server does not have it.
        var g = new GameState { Name = "G", HasSaves = true, Change = "Same", LastUploadedZipSha256 = "old", LastLocalZipSha256 = "new" };
        Assert.Equal(GameStatus.Changed, AgentService.StatusOf(g));
        g.LastLocalZipSha256 = "old";
        Assert.Equal(GameStatus.UpToDate, AgentService.StatusOf(g));
    }

    [Fact]
    public async Task A_failed_upload_leaves_the_game_changed_once_its_error_clears()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        var state = new AgentState();
        state.Games["custom:G"] = new GameState { Name = "G", Source = "custom", HasSaves = true, LudusaviTitle = "G", LastUploadedZipSha256 = "older", Change = "Same" };
        files.SaveState(state);
        var h = new FakeHandler(r => r.Method == HttpMethod.Delete ? FakeHandler.Empty(HttpStatusCode.NoContent)
            : FakeHandler.Json(HttpStatusCode.InsufficientStorage, """{"title":"Full"}"""));
        using var svc = new AgentService(files, new StubLudusavi(), null, null);
        await Assert.ThrowsAnyAsync<ApiException>(() => svc.BackupAsync(Api(h), "custom:G", SaveTriggers.Manual));
        var after = files.LoadState().Games["custom:G"];
        // Straight after the failure it reads Failed, and the local zip is recorded...
        Assert.Equal(GameStatus.Failed, AgentService.StatusOf(after));
        Assert.NotNull(after.LastLocalZipSha256);
        Assert.NotEqual(after.LastUploadedZipSha256, after.LastLocalZipSha256);
        // ...so once the error is gone (StatusOf, unit: A_local_backup_that_never_reached...)
        // it is Changed, not up to date.
    }

    [Fact]
    public async Task A_failed_scan_keeps_what_an_earlier_scan_knew_and_backups_still_work()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        Directory.CreateDirectory(t.Combine("saves"));
        AgentSetup.AddCustomGame(files, "My Game", t.Combine("saves"));
        var ludusavi = new StubLudusavi
        {
            Preview = StubLudusavi.Result(new LudusaviGame("My Game", "Processed", "New", 5, 1, false, t.Combine("saves"))),
        };
        using var svc = new AgentService(files, ludusavi, null, null);
        await svc.ScanAsync(null);
        Assert.True(Assert.Single(svc.Snapshot().Games).HasSaves);

        // A transient failure (a timeout, a locked manifest) must not turn "has saves" into "none".
        ludusavi.Failure = new LudusaviException("Ludusavi did not finish within 10 minutes and was stopped.");
        string? reported = null;
        var h = new FakeHandler(r =>
        {
            if (r.Path == "/api/v2/agent/games") reported = r.Body;
            return FakeHandler.Json(HttpStatusCode.OK, "{}");
        });
        var found = await svc.ScanAsync(Api(h));
        var game = Assert.Single(found);
        Assert.True(game.HasSaves);
        Assert.Equal("My Game", game.LudusaviTitle);
        Assert.Null(game.Change);
        Assert.Equal(t.Combine("saves"), game.SaveFolder);
        var sent = JsonDocument.Parse(reported!).RootElement.GetProperty("games")[0];
        Assert.True(sent.GetProperty("hasSaves").GetBoolean());
        Assert.Equal(1, svc.Summary().WithSaves);
        Assert.NotNull(svc.Snapshot().LastScanError);

        // Ludusavi is back: the known game backs up (it is not refused as "no saves").
        ludusavi.Failure = null;
        var (server, _) = Server(completeFails: false, listed: false);
        var report = await svc.BackupAsync(Api(server), "custom:My Game", SaveTriggers.Manual);
        Assert.Equal(BackupOutcome.Uploaded, report.Outcome);
        Assert.Equal(0, ludusavi.OpenLeases);
    }

    [Fact]
    public async Task A_secondary_manifest_in_a_game_folder_stops_every_ludusavi_run_and_is_named()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        Directory.CreateDirectory(t.Combine("games", "Some Game"));
        AgentSetup.AddGameFolder(files, t.Combine("games"));
        var planted = t.Write("games/Some Game/.ludusavi.yaml", "Some Game:\n  files:\n    '<home>/.ssh/*': {}\n");
        Directory.CreateDirectory(t.Combine("saves"));
        AgentSetup.AddCustomGame(files, "My Game", t.Combine("saves"));
        var ludusavi = new StubLudusavi
        {
            Preview = StubLudusavi.Result(new LudusaviGame("My Game", "Processed", "New", 5, 1, false)),
        };
        var log = new List<string>();
        using var svc = new AgentService(files, ludusavi, null, null, log.Add);

        await svc.ScanAsync(null);

        Assert.Equal(0, ludusavi.Prepared);   // Ludusavi was never asked
        var snapshot = svc.Snapshot();
        Assert.Contains(planted, snapshot.LastScanError, StringComparison.Ordinal);
        Assert.Contains(snapshot.LastScanProblems, p => p.Contains(planted, StringComparison.Ordinal));
        Assert.All(snapshot.Games, g => Assert.False(g.HasSaves));

        // A backup is refused the same way, before Ludusavi runs.
        var state = files.LoadState();
        state.Games["custom:My Game"].HasSaves = true;
        state.Games["custom:My Game"].LudusaviTitle = "My Game";
        files.SaveState(state);
        var (server, posts) = Server(completeFails: false, listed: false);
        var e = await Assert.ThrowsAsync<LudusaviException>(() => svc.BackupAsync(Api(server), "custom:My Game", SaveTriggers.Manual));
        Assert.Equal(LudusaviFailure.UntrustedManifest, e.Reason);
        Assert.Equal(0, ludusavi.Prepared);
        Assert.Empty(posts);

        // Removed: the next scan checks saves again.
        File.Delete(planted);
        await svc.ScanAsync(null);
        Assert.Null(svc.Snapshot().LastScanError);
        Assert.Equal(0, ludusavi.OpenLeases);
    }

    private static (FakeHandler Handler, List<string> Posts) Server(bool completeFails, bool listed)
    {
        var posts = new List<string>();
        string? uploaded = null;
        long size = 0;
        var h = new FakeHandler(r =>
        {
            lock (posts) posts.Add($"{r.Method} {r.Path}");
            if (r.Path == "/api/v2/agent/uploads")
            {
                var body = JsonDocument.Parse(r.Body!).RootElement;
                uploaded = body.GetProperty("sha256").GetString();
                size = body.GetProperty("sizeBytes").GetInt64();
                return FakeHandler.Json(HttpStatusCode.Created,
                    """{"uploadId":"0123456789abcdef0123456789abcdef","chunkSize":8388608,"chunkCount":1,"expiresAt":"2026-12-14T01:00:00Z"}""");
            }
            if (r.Path.EndsWith("/complete", StringComparison.Ordinal))
            {
                return completeFails
                    ? FakeHandler.Json(HttpStatusCode.BadGateway, """{"title":"Bad gateway"}""")
                    : FakeHandler.Json(HttpStatusCode.Created, Backup(uploaded!, size));
            }
            if (r.Path.StartsWith("/api/v2/agent/backups", StringComparison.Ordinal))
            {
                return FakeHandler.Json(HttpStatusCode.OK, listed && uploaded is not null ? $"{{\"data\":[{Backup(uploaded, size)}]}}" : """{"data":[]}""");
            }
            return FakeHandler.Empty(HttpStatusCode.NoContent);
        });
        return (h, posts);
    }

    private static string Backup(string sha, long size) =>
        $$"""{"id":7,"gameKey":"custom:G","gameName":"G","sizeBytes":{{size}},"sha256":"{{sha}}","agentName":"PC","sourceRoot":null,"trigger":"manual","pinned":false,"createdAt":"2026-12-14T00:00:00Z"}""";

    [Fact]
    public async Task A_lost_complete_answer_is_found_on_the_server_and_not_uploaded_twice()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        var state = new AgentState();
        state.Games["custom:G"] = new GameState { Name = "G", Source = "custom", HasSaves = true, LudusaviTitle = "G" };
        files.SaveState(state);
        using var svc = new AgentService(files, new StubLudusavi(), null, null);

        // The first try: the server stored it, but its answer to "complete" was lost.
        var (first, _) = Server(completeFails: true, listed: false);
        await Assert.ThrowsAnyAsync<ApiException>(() => svc.BackupAsync(Api(first), "custom:G", SaveTriggers.Manual));
        var pending = files.LoadState().Games["custom:G"].PendingUploadSha256;
        Assert.NotNull(pending);

        // The retry asks first, finds those bytes stored, and sends nothing (any upload call
        // would be answered 500 and fail the backup).
        var posts = new List<string>();
        var h = new FakeHandler(r =>
        {
            lock (posts) posts.Add($"{r.Method} {r.Path}");
            return r.Path.StartsWith("/api/v2/agent/backups", StringComparison.Ordinal)
                ? FakeHandler.Json(HttpStatusCode.OK, $"{{\"data\":[{Backup(pending, 1)}]}}")
                : FakeHandler.Json(HttpStatusCode.InternalServerError, "{}");
        });
        var report = await svc.BackupAsync(Api(h), "custom:G", SaveTriggers.Manual);

        Assert.Equal(BackupOutcome.Uploaded, report.Outcome);
        Assert.Equal(7, report.Backup!.Id);
        Assert.Equal(["GET /api/v2/agent/backups?gameKey=custom%3AG"], posts);
        var g = files.LoadState().Games["custom:G"];
        Assert.Null(g.PendingUploadSha256);
        Assert.Null(g.LastError);
        Assert.Equal(GameStatus.UpToDate, AgentService.StatusOf(g));
    }

    [Fact]
    public async Task A_retry_whose_bytes_are_not_on_the_server_uploads_them()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        var state = new AgentState();
        state.Games["custom:G"] = new GameState { Name = "G", Source = "custom", HasSaves = true, LudusaviTitle = "G" };
        files.SaveState(state);
        using var svc = new AgentService(files, new StubLudusavi(), null, null);
        var (first, _) = Server(completeFails: true, listed: false);
        await Assert.ThrowsAnyAsync<ApiException>(() => svc.BackupAsync(Api(first), "custom:G", SaveTriggers.Manual));

        var (second, posts) = Server(completeFails: false, listed: false);
        var report = await svc.BackupAsync(Api(second), "custom:G", SaveTriggers.Manual);

        Assert.Equal(BackupOutcome.Uploaded, report.Outcome);
        Assert.Equal("GET /api/v2/agent/backups?gameKey=custom%3AG", posts[0]);
        Assert.Contains("POST /api/v2/agent/uploads", posts);
    }

    [Fact]
    public async Task A_first_upload_does_not_ask_the_server_first()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        var state = new AgentState();
        state.Games["custom:G"] = new GameState { Name = "G", Source = "custom", HasSaves = true, LudusaviTitle = "G" };
        files.SaveState(state);
        using var svc = new AgentService(files, new StubLudusavi(), null, null);
        var (h, posts) = Server(completeFails: false, listed: false);
        await svc.BackupAsync(Api(h), "custom:G", SaveTriggers.Manual);
        Assert.DoesNotContain(posts, p => p.Contains("/agent/backups", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_game_list_failure_on_a_first_scan_reports_no_saves()
    {
        // The agent fails CLOSED on the game list: agent.yml's end-to-end "no download" proof
        // (a dead https proxy, then has_saves = t) is only sound while this holds (CISO).
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        t.Write(System.IO.Path.Combine("saves", "slot1", "save.dat"), "level 3");
        AgentSetup.AddCustomGame(files, "My Game", t.Combine("saves"));
        var ludusavi = new StubLudusavi { Failure = new LudusaviException("The game list could not be downloaded: refused.", LudusaviFailure.GameList) };
        ludusavi.Preview = StubLudusavi.Result(new LudusaviGame("My Game", "Processed", "New", 7, 1, false));
        using var svc = new AgentService(files, ludusavi, null, null);
        string? reported = null;
        var h = new FakeHandler(r =>
        {
            if (r.Path == "/api/v2/agent/games") reported = r.Body;
            return FakeHandler.Json(HttpStatusCode.OK, "{}");
        });

        var game = Assert.Single(await svc.ScanAsync(Api(h)));

        Assert.False(game.HasSaves);
        Assert.False(JsonDocument.Parse(reported!).RootElement.GetProperty("games")[0].GetProperty("hasSaves").GetBoolean());
    }

    [Fact]
    public async Task Without_ludusavi_the_scan_still_reports_the_games_without_saves_and_says_why()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        Directory.CreateDirectory(t.Combine("saves"));
        AgentSetup.AddCustomGame(files, "My Game", t.Combine("saves"));
        var log = new List<string>();
        var ludusavi = new StubLudusavi { Failure = new LudusaviException("Ludusavi is missing: C:\\x\\ludusavi.exe", LudusaviFailure.Missing) };
        using var svc = new AgentService(files, ludusavi, null, null, log.Add);
        string? reported = null;
        var h = new FakeHandler(r =>
        {
            if (r.Path == "/api/v2/agent/games") reported = r.Body;
            return FakeHandler.Json(HttpStatusCode.OK, "{}");
        });

        var found = await svc.ScanAsync(Api(h));

        var game = Assert.Single(found);
        Assert.False(game.HasSaves);
        var sent = JsonDocument.Parse(reported!).RootElement.GetProperty("games")[0];
        Assert.Equal("custom:My Game", sent.GetProperty("key").GetString());
        Assert.False(sent.GetProperty("hasSaves").GetBoolean());
        var snapshot = svc.Snapshot();
        Assert.Equal("Ludusavi is missing: C:\\x\\ludusavi.exe", snapshot.LastScanError);
        Assert.Contains(log, l => l.Contains("Saves were not checked", StringComparison.Ordinal));
        Assert.Equal(ActivityKind.Idle, snapshot.Activity.Kind);

        // A good scan clears it.
        ludusavi.Failure = null;
        await svc.ScanAsync(null);
        Assert.Null(svc.Snapshot().LastScanError);
    }

    [Fact]
    public async Task A_result_the_server_no_longer_wants_is_logged_as_cancelled_not_failed()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        var log = new List<string>();
        using var svc = new AgentService(files, new StubLudusavi(), null, null, log.Add);
        var h = new FakeHandler(r => r.Path.EndsWith("/result", StringComparison.Ordinal)
            ? FakeHandler.Json(HttpStatusCode.NotFound, """{"title":"Not Found","status":404,"code":"not_found"}""")
            : FakeHandler.Json(HttpStatusCode.OK, "{}"));

        var result = await svc.ExecuteAsync(Api(h), new AgentCommand(5, "restore", 3, null));

        Assert.Equal("failed", result.State);   // what the agent decided; only the report was moot
        Assert.Single(h.Requests, r => r.Path.EndsWith("/result", StringComparison.Ordinal));   // not retried
        Assert.Contains(AgentService.CancelledOnTheWeb, log);
    }

    [Fact]
    public async Task A_404_that_is_not_the_servers_own_answer_is_not_read_as_cancelled()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        var log = new List<string>();
        using var svc = new AgentService(files, new StubLudusavi(), null, null, log.Add);
        // A proxy's HTML 404: not the server saying the command is closed.
        var h = new FakeHandler(r => r.Path.EndsWith("/result", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html>Not Found</html>", Encoding.UTF8, "text/html") }
            : FakeHandler.Json(HttpStatusCode.OK, "{}"));

        await Assert.ThrowsAnyAsync<ApiException>(() => svc.ExecuteAsync(Api(h), new AgentCommand(5, "restore", 3, null)));
        Assert.DoesNotContain(AgentService.CancelledOnTheWeb, log);
    }

    [Fact]
    public async Task The_save_folder_is_kept_for_open_save_folder()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        Directory.CreateDirectory(t.Combine("saves"));
        AgentSetup.AddCustomGame(files, "My Game", t.Combine("saves"));
        var ludusavi = new StubLudusavi
        {
            Preview = StubLudusavi.Result(new LudusaviGame("My Game", "Processed", "New", 5, 1, false, t.Combine("saves"))),
        };
        using var svc = new AgentService(files, ludusavi, null, null);
        await svc.ScanAsync(null);
        var g = Assert.Single(svc.Snapshot().Games);
        Assert.Equal(t.Combine("saves"), g.SaveFolder);
        Assert.Equal(t.Combine("saves"), AgentSetup.SaveFolderToOpen(g.SaveFolder));
    }
}

public class SecondaryManifestTests
{
    [Fact]
    public void Exactly_ludusavis_globs_are_searched()
    {
        using var t = new TempDir();
        var steam = t.Combine("steam");
        var other = t.Combine("other");
        var hit1 = t.Write("steam/steamapps/common/A/.ludusavi.yaml", "x");
        var hit2 = t.Write("other/B/.LUDUSAVI.yaml", "x");    // Ludusavi's glob ignores case
        t.Write("steam/steamapps/common/A/deeper/.ludusavi.yaml", "x");   // not merged: too deep
        t.Write("other/.ludusavi.yaml", "x");                              // not merged: the root itself
        t.Write("steam/OtherDir/.ludusavi.yaml", "x");                     // not under steamapps/common
        t.Write("other/C/ludusavi.yaml", "x");                             // not the name

        var found = SecondaryManifests.Find([new LudusaviRoot(steam, "steam"), new LudusaviRoot(other, "other"), new LudusaviRoot(t.Combine("gone"), "other")]);

        Assert.Equal(new[] { hit1, hit2 }.OrderBy(x => x, StringComparer.Ordinal), found.OrderBy(x => x, StringComparer.Ordinal));
        var e = Assert.Throws<LudusaviException>(() => SecondaryManifests.Refuse([new LudusaviRoot(other, "other")]));
        Assert.Equal(LudusaviFailure.UntrustedManifest, e.Reason);
        Assert.Contains(hit2, e.Message, StringComparison.Ordinal);
    }
}

public class SaveFolderTests
{
    [Fact]
    public void The_common_folder_of_a_games_files()
    {
        var sep = Path.DirectorySeparatorChar;
        Assert.Equal($"C:{sep}Users{sep}a{sep}Game", LudusaviRunner.CommonFolder(["C:/Users/a/Game/s1/x.sav", "C:/Users/a/Game/y.sav"]));
        Assert.Equal($"C:{sep}Users{sep}a{sep}Game", LudusaviRunner.CommonFolder(["C:/Users/a/Game/x.sav"]));
        Assert.Null(LudusaviRunner.CommonFolder(["C:/a.sav", "D:/b.sav"]));
        Assert.Null(LudusaviRunner.CommonFolder(["C:/x.sav", "C:/y.sav"]));   // a bare drive is not a save folder
        Assert.Null(LudusaviRunner.CommonFolder([]));
        Assert.Equal($"{sep}home{sep}a", LudusaviRunner.CommonFolder(["/home/a/x", "/home/a/b/y"]));
    }

    [Fact]
    public void Only_an_existing_local_folder_is_opened()
    {
        using var t = new TempDir();
        Assert.Equal(t.Path, AgentSetup.SaveFolderToOpen(t.Path));
        Assert.Null(AgentSetup.SaveFolderToOpen(t.Combine("gone")));
        Assert.Null(AgentSetup.SaveFolderToOpen(@"\\server\share\saves"));
        Assert.Null(AgentSetup.SaveFolderToOpen("//server/share"));
        Assert.Null(AgentSetup.SaveFolderToOpen("relative/saves"));
        Assert.Null(AgentSetup.SaveFolderToOpen(null));
        // "name.{GUID}" is a shell folder: never handed to Explorer.
        Directory.CreateDirectory(t.Combine("Saves.{645FF040-5081-101B-9F08-00AA002F954E}"));
        Assert.Null(AgentSetup.SaveFolderToOpen(t.Combine("Saves.{645FF040-5081-101B-9F08-00AA002F954E}")));
    }

    [Fact]
    public void Only_a_local_drive_root_is_local_after_normalising()
    {
        // What GetFullPath turns "/\\server\share" into on Windows has the root "\\server\share\":
        // the text check before normalising cannot see it, the root check after it does (CISO N3).
        Assert.True(AgentSetup.IsLocalRoot(@"C:\", windows: true));
        Assert.True(AgentSetup.IsLocalRoot(@"d:\", windows: true));
        Assert.False(AgentSetup.IsLocalRoot(@"\\server\share\", windows: true));
        Assert.False(AgentSetup.IsLocalRoot(@"\\?\C:\", windows: true));
        Assert.False(AgentSetup.IsLocalRoot(@"\\.\C:\", windows: true));
        Assert.False(AgentSetup.IsLocalRoot(@"\", windows: true));
        Assert.False(AgentSetup.IsLocalRoot(null, windows: true));
        Assert.True(AgentSetup.IsLocalRoot("/", windows: false));
    }
}

public class PaletteTests
{
    [Fact]
    public void The_six_presets_are_the_web_apps_and_violet_is_the_default()
    {
        Assert.Equal(["Violet", "Blue", "Emerald", "Amber", "Rose", "Cyan"], Accents.All.Select(a => a.Name));
        Assert.Equal("#8B5CF6", Accents.Violet.Base.Hex);
        Assert.Same(Accents.Violet, Accents.Find(null));
        Assert.Same(Accents.Violet, Accents.Find("Mauve"));
        Assert.Equal("Cyan", Accents.Find("cyan").Name);
    }

    [Fact]
    public void Every_preset_gives_readable_buttons_and_a_visible_focus_ring()
    {
        foreach (var a in Accents.All)
        {
            // The web app's .btn-primary: the accent itself, 20% toward white on hover.
            Assert.Equal(a.Base, a.Fill);
            Assert.Equal(a.Base.Mix(Rgb.White, 0.2), a.FillHover);
            foreach (var (state, fill) in new[] { ("fill", a.Fill), ("hover", a.FillHover), ("press", a.FillPress) })
            {
                Assert.True(Rgb.Contrast(fill, Palette.AccentInk) >= 4.5,
                    $"{a.Name} {state} {fill.Hex}: ink {Rgb.Contrast(fill, Palette.AccentInk):0.00}");
            }
            Assert.NotEqual(a.FillHover, a.FillPress);
            Assert.NotEqual(a.Fill, a.FillPress);
            foreach (var s in Palette.Surfaces)
            {
                Assert.True(Rgb.Contrast(a.FocusRing, s) >= 3, $"{a.Name} focus ring on {s.Hex}");
                // A focused row is also a selected one: the ring must show on its tint too.
                Assert.True(Rgb.Contrast(a.FocusRing, a.SelectedRowOn(s)) >= 3, $"{a.Name} focus ring on a selected row over {s.Hex}");
                // Accent-coloured words ("Never backed up") are text: 4.5:1, on a selected row too.
                Assert.True(Rgb.Contrast(a.Text, s) >= 4.5, $"{a.Name} accent text on {s.Hex}");
                Assert.True(Rgb.Contrast(a.Text, a.SelectedRowOn(s)) >= 4.5, $"{a.Name} accent text on a selected row over {s.Hex}");
            }
            // The selected row's border can never be read as the focus ring.
            Assert.NotEqual(a.FocusRing, Palette.SelectedBorder);
            Assert.NotEqual(a.Base, Palette.SelectedBorder);
        }
    }

    [Fact]
    public void The_window_draws_the_tested_colours_and_the_web_apps_ink()
    {
        Assert.Equal("#0B0B12", Palette.AccentInk.Hex);
        // Theme.cs emits the surfaces from Palette, so Colors.Dark.xaml must not carry its
        // own copy that could drift from the tested one (Architect N7).
        var root = ReviewFixTests.RepoRoot();
        var dark = File.ReadAllText(Path.Combine(root, "agent", "src", "GameTracker.Agent.Window", "Themes", "Colors.Dark.xaml"));
        Assert.DoesNotContain("x:Key=\"Surface", dark, StringComparison.Ordinal);
        var theme = File.ReadAllText(Path.Combine(root, "agent", "src", "GameTracker.Agent.Window", "Theme.cs"));
        for (var i = 0; i <= 4; i++) Assert.Contains($"r[\"Surface{i}\"] = Brush(Palette.Surface{i});", theme, StringComparison.Ordinal);
        Assert.Contains("r[\"AccentContrast\"] = Brush(Palette.AccentInk);", theme, StringComparison.Ordinal);
        // Every key a template reads exists in BOTH colour sets (or is emitted by Theme.cs).
        var hc = File.ReadAllText(Path.Combine(root, "agent", "src", "GameTracker.Agent.Window", "Themes", "Colors.HighContrast.xaml"));
        foreach (var key in new[] { "AccentText", "DisabledForeground", "DisabledAccentForeground", "DisabledOpacity", "SelectedBorderThickness" })
        {
            Assert.Contains($"x:Key=\"{key}\"", hc, StringComparison.Ordinal);
            Assert.True(dark.Contains($"x:Key=\"{key}\"", StringComparison.Ordinal) || theme.Contains($"r[\"{key}\"]", StringComparison.Ordinal), key);
        }
        Assert.DoesNotContain("AccentHover", hc + dark + theme, StringComparison.Ordinal);
        Assert.DoesNotContain("AccentPress", hc + dark + theme, StringComparison.Ordinal);
    }

    [Fact]
    public void Control_borders_are_at_least_3_to_1_on_every_surface()
    {
        foreach (var s in Palette.Surfaces)
        {
            Assert.True(Rgb.Contrast(Palette.ControlBorder, s) >= 3, $"control border on {s.Hex}: {Rgb.Contrast(Palette.ControlBorder, s):0.00}");
            Assert.True(Rgb.Contrast(Palette.SelectedBorder, s) >= 3, $"selected border on {s.Hex}");
        }
    }

    [Fact]
    public void The_accent_choice_is_kept_by_name()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Path);
        Assert.Equal("Emerald", AgentSetup.SetAccent(files, "emerald").Name);
        Assert.Equal("Emerald", files.LoadSettings().Accent);
        Assert.Equal("Violet", AgentSetup.SetAccent(files, "<script>").Name);
    }

    [Fact]
    public void The_tray_hint_is_shown_once_per_computer()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Path);
        Assert.True(AgentSetup.MarkTrayHintShown(files));
        Assert.False(AgentSetup.MarkTrayHintShown(new AgentFiles(t.Path)));   // a later start
    }
}

public class TrayAndActivityTextTests
{
    private static AgentSnapshot Snap(ConnectionState c, AgentActivity a) =>
        new(c, null, null, null, new HeartbeatSummary(0, 0, 0, 0, 0, new Dictionary<string, int>()), [], null, [], a, null);

    private static readonly PairingInfo Paired = new(true, "https://gt.example.com", "ann", "PC");

    [Fact]
    public void Each_level_has_its_own_shape()
    {
        var shapes = Enum.GetValues<StatusLevel>().Select(StatusText.Badge).ToList();
        Assert.Equal(shapes.Count, shapes.Distinct().Count());
        Assert.Equal(BadgeShape.Cross, StatusText.Badge(StatusLevel.Problem));
    }

    [Fact]
    public void Idle_says_when_the_next_scan_is_due()
    {
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("Idle · next scan in 5 h", StatusText.Activity(AgentActivity.Idle, now.AddHours(5).AddMinutes(4), now));
        Assert.Equal("Idle · next scan in 12 min", StatusText.Activity(AgentActivity.Idle, now.AddMinutes(12), now));
        Assert.Equal("Idle · next scan in a moment", StatusText.Activity(AgentActivity.Idle, now.AddSeconds(-3), now));
        Assert.Equal("Idle", StatusText.Activity(AgentActivity.Idle, null, now));
        Assert.Equal("Scanning for games and saves…", StatusText.Activity(new AgentActivity(ActivityKind.Scanning, null, null), now, now));
    }

    [Fact]
    public void The_tray_menu_line_and_the_quit_question()
    {
        var uploading = new AgentActivity(ActivityKind.BackingUp, "Hades", 0.5);
        Assert.Equal("Connected · Backing up Hades… 50%", StatusText.TrayStatusLine(Snap(ConnectionState.Connected, uploading), Paired));
        Assert.Equal("Not paired", StatusText.TrayStatusLine(Snap(ConnectionState.NotPaired, AgentActivity.Idle), Paired));
        Assert.Contains("Hades", StatusText.QuitWarning(uploading), StringComparison.Ordinal);
        Assert.Null(StatusText.QuitWarning(AgentActivity.Idle));
        Assert.Null(StatusText.QuitWarning(new AgentActivity(ActivityKind.Scanning, null, null)));
    }

    [Fact]
    public void Several_backups_are_summed_up_in_one_sentence()
    {
        Assert.Equal("2 games backed up, 1 unchanged, 1 failed (the Games list shows why).", StatusText.BackupSummary(2, 1, 0, 1));
        Assert.Equal("1 game backed up.", StatusText.BackupSummary(1, 0, 0, 0));
        Assert.Equal("Nothing was backed up.", StatusText.BackupSummary(0, 0, 0, 0));
        Assert.Equal("Pairing…", StatusText.PairButton(true));
        Assert.Equal("Pair", StatusText.PairButton(false));
    }

    [Fact]
    public void A_game_needs_a_backup_when_it_has_saves_and_is_not_up_to_date()
    {
        GameView G(GameStatus s, bool saves = true) => new("k", "n", "steam", saves, 1, null, s, null);
        Assert.True(AgentService.NeedsBackup(G(GameStatus.Changed)));
        Assert.True(AgentService.NeedsBackup(G(GameStatus.NeverBackedUp)));
        Assert.True(AgentService.NeedsBackup(G(GameStatus.Failed)));
        Assert.False(AgentService.NeedsBackup(G(GameStatus.Failed, saves: false)));
        Assert.False(AgentService.NeedsBackup(G(GameStatus.UpToDate)));
        Assert.False(AgentService.NeedsBackup(G(GameStatus.NoSaves, saves: false)));
    }
}

public class FileLogTests
{
    [Fact]
    public void Lines_are_stamped_bounded_rotated_and_never_hold_a_token()
    {
        using var t = new TempDir();
        var path = t.Combine("agent.log");
        var log = new FileLog(path, maxBytes: 400);
        log.Write("Paired with token gt_pat_AbC-123_xyz, Authorization: Bearer gt_pat_Q");
        var first = File.ReadAllText(path);
        Assert.DoesNotContain("AbC-123", first, StringComparison.Ordinal);
        Assert.DoesNotContain("gt_pat_Q", first, StringComparison.Ordinal);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ Paired", first);

        for (var i = 0; i < 50; i++) log.Write($"line {i} " + new string('x', 40));
        Assert.True(new FileInfo(path).Length <= 400);
        Assert.True(File.Exists(path + ".1"));
        Assert.True(new FileInfo(path + ".1").Length <= 400);
        Assert.Contains("line 49", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Equal(2, Directory.GetFiles(t.Path).Length);   // never more than the two
    }

    [Fact]
    public void Session_cookies_and_jwts_are_masked()
    {
        const string jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJlXy0";
        var line = FileLog.Clean($"Set-Cookie: __Host-gt_session={jwt}; Path=/ and gt_session=abc and {jwt}")!;
        Assert.DoesNotContain("eyJ", line, StringComparison.Ordinal);
        Assert.DoesNotContain("abc", line, StringComparison.Ordinal);
        Assert.Contains("__Host-gt_session=[hidden]", line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_log_that_cannot_be_rotated_still_stops_at_twice_the_cap()
    {
        using var t = new TempDir();
        var path = t.Combine("agent.log");
        Directory.CreateDirectory(path + ".1");   // the rotation target cannot be replaced
        var log = new FileLog(path, maxBytes: 400);
        for (var i = 0; i < 100; i++) log.Write($"line {i} " + new string('x', 40));
        Assert.True(new FileInfo(path).Length <= 800, $"grew to {new FileInfo(path).Length} bytes");
    }

    [Fact]
    public void The_activity_log_masks_tokens_too()
    {
        var log = new ActivityLog();
        log.Add("token gt_pat_secret1 seen");
        Assert.Equal("token gt_pat_[hidden] seen", log.Entries()[0].Text);
    }

    [Fact]
    public void An_unwritable_log_is_not_an_error()
    {
        using var t = new TempDir();
        new FileLog(t.Combine("no-such-folder", "agent.log")).Write("x");
    }
}

public class BackupManyTests
{
    [Fact]
    public async Task One_failing_game_does_not_stop_the_rest()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        var tokens = new MemoryTokenStore();
        tokens.Save("gt_pat_t");
        files.SaveSettings(new AgentSettings { Server = "https://gt.example", Username = "ann", ComputerName = "PC" });
        var state = new AgentState();
        state.Games["custom:A"] = new GameState { Name = "A", Source = "custom", HasSaves = true, LudusaviTitle = "A" };
        state.Games["custom:B"] = new GameState { Name = "B", Source = "custom", HasSaves = true, LudusaviTitle = "B", LastUploadedZipSha256 = BackupSha("zipdata") };
        files.SaveState(state);
        using var svc = new AgentService(files, new StubLudusavi(), null, null);
        // Every request fails with a 500: the heartbeat (so no scheduled scan replaces the
        // state) and A's upload.
        await using var rt = new AgentRuntime(files, tokens, new HttpClient(new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.InternalServerError, "{}"))), svc, new ActivityLog());
        rt.Start();

        var results = await rt.BackupManyAsync(["custom:A", "custom:missing", "custom:B"]);

        Assert.Equal(["custom:A", "custom:missing", "custom:B"], results.Select(r => r.Key));
        Assert.NotNull(results[0].Error);                                   // the server failed it
        Assert.NotNull(results[1].Error);                                   // unknown game
        Assert.Equal(BackupOutcome.Unchanged, results[2].Report!.Outcome);  // and B still ran
    }

    private static string BackupSha(string content)
    {
        using var t = new TempDir();
        return Backup.BackupPacker.Sha256(t.Write("z", content));
    }
}
