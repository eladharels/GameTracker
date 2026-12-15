using System.Net;
using System.Text.Json;
using GameTracker.Agent.Api;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Presentation;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent.Tests;

// AG-3 part 2: what the window stands on, tested without a window.

public class AgentLockTests
{
    [Fact]
    public void A_second_agent_on_the_same_folder_is_refused_until_the_first_lets_go()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        using (var first = AgentLock.TryAcquire(files))
        {
            Assert.NotNull(first);
            Assert.Null(AgentLock.TryAcquire(files));
        }
        using var again = AgentLock.TryAcquire(files);
        Assert.NotNull(again);
    }

    [Fact]
    public void Two_data_folders_do_not_block_each_other()
    {
        using var t = new TempDir();
        using var a = AgentLock.TryAcquire(new AgentFiles(t.Combine("a")));
        using var b = AgentLock.TryAcquire(new AgentFiles(t.Combine("b")));
        Assert.NotNull(a);
        Assert.NotNull(b);
    }
}

public class ActivityLogTests
{
    [Fact]
    public void Keeps_the_newest_entries_newest_first_and_cleans_server_text()
    {
        var log = new ActivityLog();
        for (var i = 0; i < ActivityLog.Capacity + 5; i++) log.Add($"entry {i}");
        log.Add("evil‮txt.exe\r\nsecond line");
        log.Add("   ");
        var entries = log.Entries();
        Assert.Equal(ActivityLog.Capacity, entries.Count);
        Assert.Equal("eviltxt.exesecond line", entries[0].Text);
        Assert.Equal($"entry {ActivityLog.Capacity + 4}", entries[1].Text);
        Assert.DoesNotContain(entries, e => e.Text == "entry 5");
    }
}

public class SnapshotTests
{
    private static AgentService Service(TempDir t, out AgentFiles files, ILudusavi? ludusavi = null)
    {
        files = new AgentFiles(t.Combine("data"));
        return new AgentService(files, ludusavi ?? new LudusaviRunner(t.Combine("none"), files.LudusaviConfigDir, null), null, null);
    }

    [Fact]
    public void Every_game_has_exactly_one_status_and_the_counts_agree_with_the_list()
    {
        using var t = new TempDir();
        using var svc = Service(t, out var files);
        var state = new AgentState();
        state.Games["a"] = new GameState { Name = "Alpha", Source = "steam", HasSaves = true, LastUploadedZipSha256 = "x", Change = "Different" };
        state.Games["b"] = new GameState { Name = "Beta", Source = "steam", HasSaves = true, LastUploadedZipSha256 = "x", Change = "Same" };
        state.Games["c"] = new GameState { Name = "Gamma", Source = "epic", HasSaves = true };
        // Failed wins over "never backed up": one status per game, so no game is counted twice.
        state.Games["d"] = new GameState { Name = "Delta", Source = "gog", HasSaves = true, LastError = "boom" };
        state.Games["e"] = new GameState { Name = "Epsilon", Source = "folder" };
        files.SaveState(state);

        var s = svc.Snapshot();
        Assert.Equal(["Delta", "Alpha", "Gamma", "Beta", "Epsilon"], s.Games.Select(g => g.Name));
        Assert.Equal([GameStatus.Failed, GameStatus.Changed, GameStatus.NeverBackedUp, GameStatus.UpToDate, GameStatus.NoSaves],
            s.Games.Select(g => g.Status));
        Assert.Equal(1, s.Summary.Failed);
        Assert.Equal(1, s.Summary.Changed);
        Assert.Equal(1, s.Summary.NeverBackedUp);
        Assert.Equal(4, s.Summary.WithSaves);
        Assert.Equal(5, s.Summary.Discovered);
    }

    [Fact]
    public async Task A_scan_without_ludusavi_ends_idle_and_every_change_carries_a_snapshot()
    {
        using var t = new TempDir();
        using var svc = Service(t, out _);
        var seen = new List<AgentSnapshot>();
        svc.Changed += s => { lock (seen) seen.Add(s); };

        await svc.ScanAsync(null);   // Ludusavi is missing: recorded, not thrown (FollowUpTests)
        Assert.StartsWith("Ludusavi is missing", svc.Snapshot().LastScanError, StringComparison.Ordinal);

        Assert.Equal(ActivityKind.Scanning, seen[0].Activity.Kind);
        Assert.Equal(ActivityKind.Idle, seen[^1].Activity.Kind);
        Assert.Equal(ActivityKind.Idle, svc.Activity.Kind);
    }

    [Fact]
    public async Task A_backup_reports_its_upload_progress_then_goes_idle()
    {
        using var t = new TempDir();
        using var svc = Service(t, out var files, new StubLudusavi());
        var state = new AgentState();
        state.Games["custom:G"] = new GameState { Name = "G", Source = "custom", HasSaves = true, LudusaviTitle = "G" };
        files.SaveState(state);
        string? sha = null;
        long size = 0;
        var handler = new FakeHandler(r =>
        {
            if (r.Path == "/api/v2/agent/uploads")
            {
                var body = JsonDocument.Parse(r.Body!).RootElement;
                sha = body.GetProperty("sha256").GetString();
                size = body.GetProperty("sizeBytes").GetInt64();
                return FakeHandler.Json(HttpStatusCode.Created,
                    """{"uploadId":"0123456789abcdef0123456789abcdef","chunkSize":8388608,"chunkCount":1,"expiresAt":"2026-12-14T01:00:00Z"}""");
            }
            if (r.Path.EndsWith("/complete", StringComparison.Ordinal))
                return FakeHandler.Json(HttpStatusCode.Created, $$"""
                    {"id":7,"gameKey":"custom:G","gameName":"G","sizeBytes":{{size}},"sha256":"{{sha}}","agentName":"PC",
                     "sourceRoot":null,"trigger":"manual","pinned":false,"createdAt":"2026-12-14T00:00:00Z"}
                    """);
            return FakeHandler.Empty(HttpStatusCode.NoContent);
        });
        var api = new AgentApi(new HttpClient(handler), ServerAddress.Parse("https://gt.example"), "gt_pat_t");
        var seen = new List<AgentActivity>();
        svc.Changed += s => { lock (seen) seen.Add(s.Activity); };

        var report = await svc.BackupAsync(api, "custom:G", SaveTriggers.Manual);

        Assert.Equal(BackupOutcome.Uploaded, report.Outcome);
        Assert.Contains(seen, a => a is { Kind: ActivityKind.BackingUp, GameName: "G", Progress: 1.0 });
        Assert.Equal(ActivityKind.Idle, seen[^1].Kind);
        Assert.Equal(GameStatus.UpToDate, svc.Snapshot().Games.Single().Status);
    }
}

public class RuntimeTests
{
    private static FakeHandler Server(Func<int> onBeat, HttpStatusCode beat = HttpStatusCode.OK) => new(r =>
    {
        if (r.Path == "/api/v2/agent/heartbeat")
        {
            onBeat();
            return beat == HttpStatusCode.OK
                ? FakeHandler.Json(HttpStatusCode.OK, """{"serverTime":"2026-12-14T00:00:00Z","commands":[]}""")
                : FakeHandler.Json(beat, """{"title":"Unauthorized","detail":"Token revoked."}""");
        }
        return FakeHandler.Empty(HttpStatusCode.NoContent);
    });

    private static async Task Until(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!condition()) await Task.Delay(20, cts.Token);
    }

    private static (AgentRuntime Runtime, AgentFiles Files, MemoryTokenStore Tokens) Runtime(TempDir t, FakeHandler handler, bool paired, TimeSpan? every = null)
    {
        var files = new AgentFiles(t.Combine("data"));
        var tokens = new MemoryTokenStore();
        if (paired)
        {
            tokens.Save("gt_pat_t");
            files.SaveSettings(new AgentSettings { Server = "https://gt.example", Username = "ann", ComputerName = "PC" });
        }
        var svc = new AgentService(files, new LudusaviRunner(t.Combine("none"), files.LudusaviConfigDir, null), null, null)
        {
            HeartbeatEvery = every ?? TimeSpan.FromHours(1),
        };
        return (new AgentRuntime(files, tokens, new HttpClient(handler), svc, new ActivityLog()), files, tokens);
    }

    [Fact]
    public async Task Not_paired_starts_nothing()
    {
        using var t = new TempDir();
        var beats = 0;
        var (rt, _, _) = Runtime(t, Server(() => Interlocked.Increment(ref beats)), paired: false);
        await using var _ = rt;
        rt.Start();
        await Task.Delay(100);
        Assert.Equal(0, beats);
        Assert.False(rt.Pairing().Paired);
        Assert.Equal(ConnectionState.NotPaired, rt.Service.Connection);
    }

    [Fact]
    public async Task A_paired_computer_reads_as_paired_before_the_loop_starts()
    {
        // The window builds its view before Start(): reading the LOOP made every paired start
        // show the pairing form and disable "Back up now" (Architect, AG-3 part 2).
        using var t = new TempDir();
        var (rt, _, _) = Runtime(t, Server(() => 0), paired: true);
        await using var _ = rt;
        Assert.Equal(new PairingInfo(true, "https://gt.example", "ann", "PC"), rt.Pairing());
    }

    [Fact]
    public async Task Nothing_starts_after_dispose()
    {
        using var t = new TempDir();
        var beats = 0;
        var (rt, _, _) = Runtime(t, Server(() => Interlocked.Increment(ref beats)), paired: true);
        await rt.DisposeAsync();
        rt.Start();   // what a PairAsync finishing after Quit does
        await Task.Delay(150);
        Assert.Equal(0, Volatile.Read(ref beats));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => rt.ScanNowAsync());
    }

    [Fact]
    public async Task Paired_connects_and_try_again_beats_at_once_instead_of_waiting_the_interval()
    {
        using var t = new TempDir();
        var beats = 0;
        var (rt, _, _) = Runtime(t, Server(() => Interlocked.Increment(ref beats)), paired: true);
        await using var _ = rt;
        rt.Start();
        await Until(() => rt.Service.Connection == ConnectionState.Connected);
        Assert.Equal(new PairingInfo(true, "https://gt.example", "ann", "PC"), rt.Pairing());
        var before = Volatile.Read(ref beats);
        rt.RetryNow();   // the interval is an hour: only the wake can cause another beat
        await Until(() => Volatile.Read(ref beats) > before);
    }

    [Fact]
    public async Task Forget_stops_the_loop_deletes_the_token_and_reads_not_paired()
    {
        using var t = new TempDir();
        var beats = 0;
        var (rt, _, tokens) = Runtime(t, Server(() => Interlocked.Increment(ref beats)), paired: true, TimeSpan.FromMilliseconds(20));
        await using var _ = rt;
        PairingInfo? changed = null;
        rt.PairingChanged += p => changed = p;
        rt.Start();
        await Until(() => Volatile.Read(ref beats) >= 2);

        await rt.ForgetAsync();
        var after = Volatile.Read(ref beats);
        await Task.Delay(150);

        Assert.Equal(after, Volatile.Read(ref beats));
        Assert.Null(tokens.Load());
        Assert.Equal(ConnectionState.NotPaired, rt.Service.Connection);
        Assert.False(changed?.Paired);
        await Assert.ThrowsAsync<TokenRejectedException>(() => rt.BackupNowAsync("steam:1"));
    }

    [Fact]
    public async Task A_revoked_token_ends_the_loop_and_a_new_run_starts_from_connecting()
    {
        using var t = new TempDir();
        var status = HttpStatusCode.Unauthorized;
        var handler = new FakeHandler(r => r.Path == "/api/v2/agent/heartbeat"
            ? (status == HttpStatusCode.OK
                ? FakeHandler.Json(HttpStatusCode.OK, """{"serverTime":"2026-12-14T00:00:00Z","commands":[]}""")
                : FakeHandler.Json(status, """{"title":"Unauthorized"}"""))
            : FakeHandler.Empty(HttpStatusCode.NoContent));
        var (rt, _, _) = Runtime(t, handler, paired: true);
        await using var _ = rt;
        rt.Start();
        await Until(() => rt.Service.Connection == ConnectionState.TokenRevoked);
        await rt.StopAsync();

        // Pairing again starts a new run on the same service: it must not end at once on the
        // previous run's "revoked".
        status = HttpStatusCode.OK;
        rt.Start();
        await Until(() => rt.Service.Connection == ConnectionState.Connected);
    }
}

public class SetupRemovalTests
{
    [Fact]
    public void Removing_a_folder_or_custom_game_takes_it_out_of_the_settings()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        Directory.CreateDirectory(t.Combine("games"));
        Directory.CreateDirectory(t.Combine("saves"));
        var folder = AgentSetup.AddGameFolder(files, t.Combine("games"));
        AgentSetup.AddCustomGame(files, "My Game", t.Combine("saves"));
        Directory.Delete(t.Combine("games"));   // a folder that is gone can still be removed

        Assert.True(AgentSetup.RemoveGameFolder(files, folder));
        Assert.True(AgentSetup.RemoveCustomGame(files, "My Game"));
        Assert.False(AgentSetup.RemoveCustomGame(files, "My Game"));
        var s = files.LoadSettings();
        Assert.Empty(s.GameFolders);
        Assert.Empty(s.CustomGames);
    }
}

public class StatusTextTests
{
    private static AgentSnapshot Snap(ConnectionState c, int failed = 0, AgentActivity? activity = null, string? error = null) =>
        new(c, error, null, null, new HeartbeatSummary(12, 9, 2, 3, failed, new Dictionary<string, int>()), [], null, [],
            activity ?? AgentActivity.Idle, null);

    private static readonly PairingInfo Paired = new(true, "https://gt.example.com", "ann", "PC");

    [Theory]
    [InlineData(ConnectionState.NotPaired, StatusLevel.Problem, FixAction.Pair)]
    [InlineData(ConnectionState.Connecting, StatusLevel.Attention, FixAction.None)]
    [InlineData(ConnectionState.Connected, StatusLevel.Good, FixAction.None)]
    [InlineData(ConnectionState.CannotReachServer, StatusLevel.Attention, FixAction.Retry)]
    [InlineData(ConnectionState.TokenRevoked, StatusLevel.Problem, FixAction.Pair)]
    public void Each_connection_state_has_a_level_and_the_action_that_fixes_it(ConnectionState state, StatusLevel level, FixAction fix)
    {
        var v = StatusText.Connection(Snap(state), Paired);
        Assert.Equal(level, v.Level);
        Assert.Equal(fix, v.Fix);
        Assert.Equal(fix != FixAction.None, v.FixLabel is not null);
    }

    [Fact]
    public void Connected_with_failed_games_asks_for_attention()
    {
        var v = StatusText.Connection(Snap(ConnectionState.Connected, failed: 2), Paired);
        Assert.Equal(StatusLevel.Attention, v.Level);
        Assert.Contains("2 games failed", v.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void The_reason_the_server_was_unreachable_is_shown()
    {
        var v = StatusText.Connection(Snap(ConnectionState.CannotReachServer, error: "The server did not answer in time."), Paired);
        Assert.Equal("The server did not answer in time.", v.Detail);
    }

    [Fact]
    public void The_tooltip_fits_the_127_characters_Windows_allows()
    {
        var name = new string('x', 300);
        var tip = StatusText.Tooltip(Snap(ConnectionState.Connected, activity: new AgentActivity(ActivityKind.BackingUp, name, 0.5)), Paired);
        Assert.True(tip.Length <= 127, tip.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.StartsWith("GameTracker Agent: Connected", tip, StringComparison.Ordinal);
    }

    [Fact]
    public void An_amber_or_red_tooltip_says_why()
    {
        var tip = StatusText.Tooltip(Snap(ConnectionState.CannotReachServer, error: "The server did not answer in time."), Paired);
        Assert.Contains("The server did not answer in time.", tip, StringComparison.Ordinal);
    }

    [Fact]
    public void Activity_shows_upload_progress_as_a_percentage()
    {
        Assert.Equal("Backing up Hades… 42%", StatusText.Activity(new AgentActivity(ActivityKind.BackingUp, "Hades", 0.4211)));
        Assert.Equal("Backing up Hades…", StatusText.Activity(new AgentActivity(ActivityKind.BackingUp, "Hades", null)));
        Assert.Equal("Idle", StatusText.Activity(AgentActivity.Idle));
    }

    [Fact]
    public void Ago_reads_like_a_person_would_say_it()
    {
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("never", StatusText.Ago(null, now));
        Assert.Equal("just now", StatusText.Ago(now.AddSeconds(-10), now));
        Assert.Equal("5 min ago", StatusText.Ago(now.AddMinutes(-5), now));
        Assert.Equal("3 h ago", StatusText.Ago(now.AddHours(-3), now));
        // The web app's agentText.js ago(), threshold for threshold.
        Assert.Equal("just now", StatusText.Ago(now.AddSeconds(-59), now));
        Assert.Equal("1 min ago", StatusText.Ago(now.AddSeconds(-60), now));
        Assert.Equal("89 min ago", StatusText.Ago(now.AddMinutes(-89), now));
        Assert.Equal("2 h ago", StatusText.Ago(now.AddMinutes(-90), now));
        Assert.Equal("30 h ago", StatusText.Ago(now.AddHours(-30), now));
        Assert.Equal("2 days ago", StatusText.Ago(now.AddHours(-36), now));
        Assert.Equal("just now", StatusText.Ago(now.AddMinutes(5), now));   // a clock ahead
        Assert.Equal("1 game", StatusText.Count(1, "game"));
        Assert.Equal("0 games", StatusText.Count(0, "game"));
    }
}

public class StartupCommandTests
{
    private const string Exe = @"C:\Program Files\GameTracker Agent\GameTrackerAgent.exe";

    [Theory]
    [InlineData(null, "\"" + Exe + "\" --minimized")]
    [InlineData(@"C:\Data\Agent", "\"" + Exe + "\" --minimized --data-dir \"C:\\Data\\Agent\"")]
    // A trailing backslash before the closing quote would read as an escaped quote.
    [InlineData(@"C:\Data\Agent\", "\"" + Exe + "\" --minimized --data-dir \"C:\\Data\\Agent\"")]
    [InlineData(@"D:\", "\"" + Exe + "\" --minimized --data-dir \"D:\\.\"")]
    public void The_run_key_command_is_quoted_and_never_ends_a_quote_with_a_backslash(string? dataDir, string expected)
    {
        Assert.Equal(expected, AgentHost.StartupCommand(Exe, dataDir));
    }

    [Theory]
    [InlineData(@"C:\Program Files\dotnet\dotnet.exe")]
    [InlineData(null)]
    public void Not_started_as_the_agent_exe_means_no_startup_command(string? process)
    {
        Assert.Null(AgentHost.StartupCommand(process, null));
    }
}
