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

        await store.EnsureAsync();
        await store.EnsureAsync();   // already in place and matching: not fetched again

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
        await store.EnsureAsync();
        Assert.Equal(content, File.ReadAllText(store.FilePath));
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
        after.LastError = null;   // what a later scan or a fixed server leaves
        Assert.Equal(GameStatus.Changed, AgentService.StatusOf(after));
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
            ? FakeHandler.Json(HttpStatusCode.NotFound, """{"title":"Not Found","status":404}""")
            : FakeHandler.Json(HttpStatusCode.OK, "{}"));

        var result = await svc.ExecuteAsync(Api(h), new AgentCommand(5, "restore", 3, null));

        Assert.Equal("failed", result.State);   // what the agent decided; only the report was moot
        Assert.Single(h.Requests, r => r.Path.EndsWith("/result", StringComparison.Ordinal));   // not retried
        Assert.Contains(AgentService.CancelledOnTheWeb, log);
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
            Assert.True(Rgb.Contrast(a.Fill, Rgb.White) >= 4.5, $"{a.Name} fill {a.Fill.Hex}");
            Assert.True(Rgb.Contrast(a.FillHover, Rgb.White) >= 4.5, $"{a.Name} hover");
            Assert.True(Rgb.Contrast(a.FillPress, Rgb.White) >= 4.5, $"{a.Name} press");
            foreach (var s in Palette.Surfaces)
            {
                Assert.True(Rgb.Contrast(a.FocusRing, s) >= 3, $"{a.Name} focus ring on {s.Hex}");
            }
            // The selected row's border can never be read as the focus ring.
            Assert.NotEqual(a.FocusRing, Palette.SelectedBorder);
            Assert.NotEqual(a.Base, Palette.SelectedBorder);
        }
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
        Assert.True(StatusText.NeedsBackup(G(GameStatus.Changed)));
        Assert.True(StatusText.NeedsBackup(G(GameStatus.NeverBackedUp)));
        Assert.True(StatusText.NeedsBackup(G(GameStatus.Failed)));
        Assert.False(StatusText.NeedsBackup(G(GameStatus.Failed, saves: false)));
        Assert.False(StatusText.NeedsBackup(G(GameStatus.UpToDate)));
        Assert.False(StatusText.NeedsBackup(G(GameStatus.NoSaves, saves: false)));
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
