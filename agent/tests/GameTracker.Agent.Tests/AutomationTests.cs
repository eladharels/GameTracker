using System.Net;
using GameTracker.Agent.Api;
using GameTracker.Agent.Automation;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent.Tests;

/// <summary>AG-6 part 1: the scheduled and after-exit backups.</summary>
public class BackupScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, 24)]
    [InlineData("24", 24)]
    [InlineData("12", 12)]
    [InlineData("6", 6)]
    [InlineData("1", 1)]
    [InlineData("OFF", null)]
    [InlineData("off", null)]
    [InlineData("7", 24)]        // not a choice: the default, never "every 7 hours"
    [InlineData("0", 24)]        // never "every 0 hours"
    [InlineData("-6", 24)]
    [InlineData("weekly", 24)]   // a later version's value
    [InlineData("", 24)]
    public void The_stored_text_reads_as_one_of_the_choices(string? stored, int? hours) =>
        Assert.Equal(hours, BackupSchedule.Hours(stored));

    [Fact]
    public void Only_the_five_choices_can_be_stored_or_typed()
    {
        Assert.Equal("off", BackupSchedule.Store(null));
        Assert.Equal("12", BackupSchedule.Store(12));
        Assert.Throws<ArgumentException>(() => BackupSchedule.Store(7));
        Assert.Equal(6, BackupSchedule.Parse(" 6h "));
        Assert.Null(BackupSchedule.Parse("Off"));
        Assert.Throws<ArgumentException>(() => BackupSchedule.Parse("3"));
        Assert.Throws<ArgumentException>(() => BackupSchedule.Parse("daily"));
    }

    [Fact]
    public void Off_is_never_due_and_never_run_is_due_at_once()
    {
        Assert.False(BackupSchedule.Evaluate(null, null, Now).Due);
        Assert.False(BackupSchedule.Evaluate(Now.AddDays(-30), null, Now).Due);
        Assert.Equal(new ScheduleDecision(true, null), BackupSchedule.Evaluate(null, 24, Now));
    }

    [Theory]
    [InlineData(24, -23.9, false)]
    [InlineData(24, -24, true)]
    [InlineData(6, -5.99, false)]
    [InlineData(6, -6, true)]
    [InlineData(1, -1, true)]
    [InlineData(24, -24 * 9, true)]   // the PC was off for nine days: due, once
    public void Due_when_a_whole_period_has_passed(int hours, double lastHoursAgo, bool due) =>
        Assert.Equal(new ScheduleDecision(due, null), BackupSchedule.Evaluate(Now.AddHours(lastHoursAgo), hours, Now));

    [Fact]
    public void A_clock_that_went_back_restarts_the_period_instead_of_waiting_for_the_old_time()
    {
        // The last run is recorded two days in the FUTURE: the clock was put back. Waiting for
        // it would hold every scheduled backup off for two days.
        var d = BackupSchedule.Evaluate(Now.AddDays(2), 24, Now);
        Assert.False(d.Due);
        Assert.Equal(Now, d.ResetLast);
        // From the reset, the period runs as usual.
        Assert.False(BackupSchedule.Evaluate(Now, 24, Now.AddHours(23)).Due);
        Assert.True(BackupSchedule.Evaluate(Now, 24, Now.AddHours(24)).Due);
    }

    [Fact]
    public void A_last_run_a_moment_ahead_is_ordinary_skew_not_a_clock_change()
    {
        var d = BackupSchedule.Evaluate(Now.AddMinutes(1), 24, Now);
        Assert.Equal(new ScheduleDecision(false, null), d);
    }

    [Fact]
    public void The_next_due_time_for_the_window()
    {
        Assert.Null(BackupSchedule.NextDue(Now, null, Now));
        Assert.Equal(Now, BackupSchedule.NextDue(null, 24, Now));
        Assert.Equal(Now.AddHours(4), BackupSchedule.NextDue(Now.AddHours(-2), 6, Now));
        Assert.Equal(Now, BackupSchedule.NextDue(Now.AddDays(-3), 24, Now));            // overdue: now
        Assert.Equal(Now.AddHours(24), BackupSchedule.NextDue(Now.AddDays(5), 24, Now)); // clock went back
    }

    [Fact]
    public void The_words_for_each_choice()
    {
        Assert.Equal(["Off", "Every hour", "Every 6 hours", "Every 12 hours", "Once a day"],
            BackupSchedule.Choices.Select(Presentation.StatusText.Schedule));
        Assert.Equal("Scheduled backups are off.", Presentation.StatusText.NextScheduled(null, Now));
        Assert.Equal("Next scheduled backup: soon.", Presentation.StatusText.NextScheduled(Now, Now));
        Assert.Equal("Next scheduled backup: in 45 min.", Presentation.StatusText.NextScheduled(Now.AddMinutes(45), Now));
        Assert.Equal("Next scheduled backup: in 5 h.", Presentation.StatusText.NextScheduled(Now.AddHours(5), Now));
    }
}

public class AutomationSettingsTests
{
    [Fact]
    public void The_settings_round_trip_and_default_to_daily_and_on()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Path);
        Assert.Equal(24, files.LoadSettings().ScheduleHours);
        Assert.True(files.LoadSettings().AfterExitEnabled);

        AgentSetup.SetSchedule(files, 6);
        AgentSetup.SetAfterExit(files, false);
        var s = files.LoadSettings();
        Assert.Equal(6, s.ScheduleHours);
        Assert.False(s.AfterExitEnabled);

        AgentSetup.SetSchedule(files, null);
        Assert.Null(files.LoadSettings().ScheduleHours);
        Assert.Throws<ArgumentException>(() => AgentSetup.SetSchedule(files, 7));
        Assert.Null(files.LoadSettings().ScheduleHours);   // a refused value changes nothing
    }

    [Theory]
    [InlineData("""{"server":"https://gt.example","backupSchedule":{"every":6},"afterExitBackups":"yes"}""", 24, true)]
    [InlineData("""{"server":"https://gt.example","backupSchedule":[1,2],"afterExitBackups":0}""", 24, true)]
    [InlineData("""{"server":"https://gt.example","backupSchedule":12,"afterExitBackups":false}""", 12, false)]
    [InlineData("""{"server":"https://gt.example","backupSchedule":"fortnightly","afterExitBackups":null}""", 24, true)]
    [InlineData("""{"server":"https://gt.example","backupSchedule":true}""", 24, true)]
    public void A_damaged_or_unknown_value_reads_as_the_default_and_the_rest_of_the_file_is_kept(string json, int? hours, bool afterExit)
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Path);
        File.WriteAllText(files.SettingsPath, json);
        var s = files.LoadSettings();
        Assert.Equal("https://gt.example", s.Server);   // one bad value never costs the owner the file
        Assert.Equal(hours, s.ScheduleHours);
        Assert.Equal(afterExit, s.AfterExitEnabled);
        files.SaveSettings(s);   // and it is written back as plain values
        Assert.Equal(hours, files.LoadSettings().ScheduleHours);
    }
}

public class AfterExitDetectorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 20, 0, 0, TimeSpan.Zero);
    private const string Doom = @"D:\Games\Doom";
    private static readonly Dictionary<string, string> Dirs = new(StringComparer.Ordinal)
    {
        ["folder:Doom"] = Doom,
        ["folder:Doom 2"] = @"D:\Games\Doom 2",
        ["steam:9"] = @"C:\Program Files (x86)\Steam\steamapps\common\Hades",
    };

    private static RunningProcess P(int id, string? exe) => new(id, exe);

    [Fact]
    public void A_game_closed_is_backed_up_once_after_the_delay()
    {
        var d = new AfterExitDetector();
        Assert.Empty(d.Observe(T0, [P(1, @"C:\Windows\explorer.exe"), P(2, Doom + @"\bin\doom.exe")], Dirs));
        Assert.Equal(["folder:Doom"], d.Running);
        Assert.Empty(d.Observe(T0.AddSeconds(30), [P(1, @"C:\Windows\explorer.exe")], Dirs));      // closed: waits
        Assert.Empty(d.Observe(T0.AddSeconds(30 + 119), [], Dirs));                               // not yet two minutes
        Assert.Equal(["folder:Doom"], d.Observe(T0.AddSeconds(30 + 120), [], Dirs));             // due
        Assert.Empty(d.Observe(T0.AddSeconds(30 + 150), [], Dirs));                               // once
    }

    [Fact]
    public void A_relaunch_inside_the_delay_cancels_the_backup_until_the_next_exit()
    {
        var d = new AfterExitDetector();
        d.Observe(T0, [P(2, Doom + @"\doom.exe")], Dirs);
        d.Observe(T0.AddSeconds(30), [], Dirs);                                       // closed
        Assert.Empty(d.Observe(T0.AddSeconds(60), [P(3, Doom + @"\doom.exe")], Dirs)); // started again
        Assert.Empty(d.Observe(T0.AddMinutes(10), [P(3, Doom + @"\doom.exe")], Dirs)); // still playing: nothing
        Assert.Empty(d.Observe(T0.AddMinutes(11), [], Dirs));                          // closed again
        Assert.Equal(["folder:Doom"], d.Observe(T0.AddMinutes(13), [], Dirs));
    }

    [Fact]
    public void A_game_with_two_processes_is_closed_only_when_both_are()
    {
        var d = new AfterExitDetector();
        d.Observe(T0, [P(2, Doom + @"\launcher.exe"), P(3, Doom + @"\bin\x64\doom.exe")], Dirs);
        Assert.Empty(d.Observe(T0.AddSeconds(30), [P(3, Doom + @"\bin\x64\doom.exe")], Dirs));   // the launcher left
        Assert.Empty(d.Observe(T0.AddMinutes(5), [P(3, Doom + @"\bin\x64\doom.exe")], Dirs));
        Assert.Empty(d.Observe(T0.AddMinutes(6), [], Dirs));
        Assert.Equal(["folder:Doom"], d.Observe(T0.AddMinutes(8), [], Dirs));
    }

    [Fact]
    public void Folders_match_whole_names_case_and_slashes_aside()
    {
        var d = new AfterExitDetector { Delay = TimeSpan.Zero };
        // "Doom 2" is not inside "Doom"; Windows paths are not case-sensitive.
        d.Observe(T0, [P(2, @"d:/games/doom 2/doom2.exe"), P(3, @"C:\PROGRAM FILES (X86)\Steam\steamapps\common\Hades\Hades.exe")], Dirs);
        Assert.Equal(["folder:Doom 2", "steam:9"], d.Running.Order(StringComparer.Ordinal));
        Assert.Equal(["folder:Doom 2", "steam:9"], d.Observe(T0.AddSeconds(1), [], Dirs).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(@"D:\")]
    [InlineData(@"D:\Games")]            // a whole library is not one game
    [InlineData(@"\\nas\games\Doom")]    // a network share
    [InlineData("")]
    [InlineData(null)]
    public void A_folder_too_broad_to_be_one_game_is_never_watched(string? dir)
    {
        Assert.Null(AfterExitDetector.Folder(dir));
        var d = new AfterExitDetector { Delay = TimeSpan.Zero };
        d.Observe(T0, [P(2, @"D:\Games\Other\x.exe")], new Dictionary<string, string> { ["k"] = dir ?? "" });
        Assert.Empty(d.Running);
    }

    [Fact]
    public void A_process_whose_path_windows_would_not_give_is_ignored() =>
        Assert.Empty(new AfterExitDetector().Observe(T0, [P(4, null), P(5, "")], Dirs));

    [Fact]
    public void A_game_no_longer_watched_is_dropped_not_backed_up()
    {
        var d = new AfterExitDetector { Delay = TimeSpan.Zero };
        d.Observe(T0, [P(2, Doom + @"\doom.exe")], Dirs);
        Assert.Empty(d.Observe(T0.AddSeconds(1), [], new Dictionary<string, string>()));   // uninstalled meanwhile
    }

    [Fact]
    public void A_clock_that_went_back_does_not_hold_a_closed_game_forever()
    {
        var d = new AfterExitDetector();
        d.Observe(T0, [P(2, Doom + @"\doom.exe")], Dirs);
        d.Observe(T0.AddSeconds(30), [], Dirs);
        Assert.Equal(["folder:Doom"], d.Observe(T0.AddHours(-5), [], Dirs));
    }
}

/// <summary>The automatic passes on a real AgentService, over the restore tests' fake server.</summary>
public class AutomaticBackupServiceTests
{
    private sealed class Rig : IDisposable
    {
        public TempDir Dir { get; } = new();
        public AgentFiles Files { get; }
        public StubLudusavi Ludusavi { get; } = new();
        public FakeServer Server { get; } = new();
        public StubProcesses Processes { get; } = new();
        public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        public AgentService Service { get; }
        public List<string> Log { get; } = [];
        public int Beats;

        public Rig(TimeSpan? afterExitDelay = null)
        {
            Files = new AgentFiles(Dir.Combine("data"));
            Directory.CreateDirectory(Files.LudusaviConfigDir);
            File.WriteAllText(Path.Combine(Files.LudusaviConfigDir, "manifest.yaml"), RestoreFixture.Manifest);
            var state = new AgentState();
            state.Games[RestoreFixture.Key] = new GameState { Name = "ELDEN RING", Source = "steam", HasSaves = true, LudusaviTitle = RestoreFixture.Title };
            Files.SaveState(state);
            Ludusavi.ZipBytes = RestoreFixture.InnerZip("save now");
            Ludusavi.RestorePreview = _ => RestoreFixture.Preview(RestoreFixture.Save);
            Server.Extra = r =>
            {
                if (r.Path == "/api/v2/agent/heartbeat")
                {
                    Interlocked.Increment(ref Beats);
                    return FakeHandler.Json(HttpStatusCode.OK, """{"serverTime":"2026-12-15T12:00:00Z","commands":[]}""");
                }
                return r.Path == "/api/v2/agent/games" ? FakeHandler.Empty(HttpStatusCode.NoContent) : null;
            };
            Service = new AgentService(Files, Ludusavi, null, null, Log.Add)
            {
                Folders = RestoreFixture.Bob,
                PathResolver = new StubResolver(),
                RetryDelay = (_, _) => Task.CompletedTask,
                Processes = Processes,
                Clock = Clock,
                AfterExit = new AfterExitDetector { Delay = afterExitDelay ?? TimeSpan.Zero },
                HeartbeatEvery = TimeSpan.FromMilliseconds(20),
                ProcessPollEvery = TimeSpan.Zero,
            };
        }

        public AgentApi Api => Server.Api;
        public int Uploads(string trigger) => Server.Triggers.Count(t => t == trigger);

        /// <summary>Runs the loop until <paramref name="until"/> holds (or 20 s), then stops it.</summary>
        public async Task RunUntil(Func<bool> until)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var run = Service.RunAsync(Api, cts.Token);
            while (!until() && !cts.IsCancellationRequested) await Task.Delay(20);
            await cts.CancelAsync();
            await run;
            Assert.True(until(), "the condition was not reached in time");
        }

        public void Dispose()
        {
            Service.Dispose();
            Dir.Dispose();
        }
    }

    [Fact]
    public async Task The_scheduled_pass_uploads_changed_saves_skips_unchanged_and_re_uploads_a_deleted_backup()
    {
        using var rig = new Rig();
        Assert.Equal(AgentService.AutoOutcome.Ran, await rig.Service.RunScheduledBackupsAsync(rig.Api, default));
        Assert.Equal(1, rig.Uploads("scheduled"));
        Assert.Equal(rig.Clock.Now, rig.Files.LoadState().LastScheduledBackupAt);
        // What a restarted agent reads: the next one is a day on, not now.
        using (var restarted = new AgentService(rig.Files, rig.Ludusavi, null, null) { Clock = rig.Clock })
        {
            Assert.Equal(rig.Clock.Now.AddHours(24), restarted.NextScheduledBackupAt(24));
        }

        await rig.Service.RunScheduledBackupsAsync(rig.Api, default);
        Assert.Equal(1, rig.Uploads("scheduled"));   // unchanged, and still on the server

        // The owner deleted it on the web (or retention did): unchanged saves are uploaded
        // again, not called "unchanged" against a backup that no longer exists.
        var deleted = rig.Files.LoadState().Games[RestoreFixture.Key].LastBackupId!.Value;
        rig.Server.Delete(deleted);
        Assert.Equal(0, rig.Uploads("scheduled"));
        await rig.Service.RunScheduledBackupsAsync(rig.Api, default);
        Assert.Equal(1, rig.Uploads("scheduled"));
        Assert.NotEqual(deleted, rig.Files.LoadState().Games[RestoreFixture.Key].LastBackupId);
    }

    [Fact]
    public async Task One_game_failing_does_not_stop_the_others_and_is_recorded_on_it()
    {
        using var rig = new Rig();
        var state = rig.Files.LoadState();
        state.Games["steam:2"] = new GameState { Name = "Aaa First", Source = "steam", HasSaves = true, LudusaviTitle = "Broken Game" };
        rig.Files.SaveState(state);
        rig.Ludusavi.FailingTitles.Add("Broken Game");

        Assert.Equal(AgentService.AutoOutcome.Ran, await rig.Service.RunScheduledBackupsAsync(rig.Api, default));

        Assert.Equal(1, rig.Uploads("scheduled"));   // the game after the broken one still went up
        Assert.NotNull(rig.Files.LoadState().Games["steam:2"].LastError);
        Assert.Contains(rig.Log, l => l.StartsWith("Scheduled backup: 1 uploaded, 0 unchanged, 1 failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Off_runs_nothing()
    {
        using var rig = new Rig();
        AgentSetup.SetSchedule(rig.Files, null);
        AgentSetup.SetAfterExit(rig.Files, false);
        rig.Service.MarkClosed(RestoreFixture.Key);
        Assert.Equal(AgentService.AutoOutcome.Off, await rig.Service.RunScheduledBackupsAsync(rig.Api, default));
        Assert.Equal(AgentService.AutoOutcome.Off, await rig.Service.RunAfterExitBackupsAsync(rig.Api, default));
        Assert.Empty(rig.Server.Triggers);
    }

    [Fact]
    public async Task Nothing_automatic_runs_during_a_restore_and_a_closed_game_waits_for_it()
    {
        using var rig = new Rig();
        rig.Service.MarkClosed(RestoreFixture.Key);
        var during = new List<AgentService.AutoOutcome>();
        rig.Ludusavi.RestoreResult = _ =>
        {
            // Called while the restore holds the work gate, between its checks and its write.
            during.Add(rig.Service.RunScheduledBackupsAsync(rig.Api, default).GetAwaiter().GetResult());
            during.Add(rig.Service.RunAfterExitBackupsAsync(rig.Api, default).GetAwaiter().GetResult());
            return RestoreFixture.Preview(RestoreFixture.Save);
        };
        var id = rig.Server.Store(RestoreFixture.Outer());

        var report = await rig.Service.RestoreAsync(rig.Api, id, null, null);

        Assert.Equal(RestoreOutcome.Restored, report.Outcome);
        Assert.Equal([AgentService.AutoOutcome.Busy, AgentService.AutoOutcome.Busy], during);
        Assert.Equal(0, rig.Uploads("scheduled") + rig.Uploads("after_exit"));
        Assert.Null(rig.Files.LoadState().LastScheduledBackupAt);   // still due: the loop asks again

        // Once the restore is over, the closed game is still due, and goes up now (its saves
        // differ from the safety backup's: the game ran on the restored ones).
        rig.Ludusavi.ZipBytes = RestoreFixture.InnerZip("played after the restore");
        Assert.Equal(AgentService.AutoOutcome.Ran, await rig.Service.RunAfterExitBackupsAsync(rig.Api, default));
        Assert.Equal(1, rig.Uploads("after_exit"));
    }

    [Fact]
    public async Task Nothing_automatic_runs_during_a_backup_either()
    {
        using var rig = new Rig();
        AgentService.AutoOutcome? during = null;
        // The upload's first request runs inside the manual backup, which holds the gate.
        var outer = rig.Server.Extra!;
        rig.Server.Extra = r =>
        {
            if (r.Path == "/api/v2/agent/uploads" && during is null)
            {
                during = rig.Service.RunScheduledBackupsAsync(rig.Api, default).GetAwaiter().GetResult();
            }
            return outer(r);
        };
        await rig.Service.BackupAsync(rig.Api, RestoreFixture.Key, SaveTriggers.Manual);
        Assert.Equal(AgentService.AutoOutcome.Busy, during);
        Assert.Equal(1, rig.Uploads("manual"));
        Assert.Equal(0, rig.Uploads("scheduled"));
    }

    [Fact]
    public async Task The_loop_runs_the_scheduled_pass_once_and_a_restart_does_not_run_it_again()
    {
        using var rig = new Rig();
        // Keep the scan from replacing the seeded game: a custom game of the same name.
        AgentSetup.AddCustomGame(rig.Files, RestoreFixture.Title, Directory.CreateDirectory(rig.Dir.Combine("saves")).FullName);
        rig.Ludusavi.Preview = StubLudusavi.Result(new LudusaviGame(RestoreFixture.Title, "Processed", "New", 10, 1, false));

        await rig.RunUntil(() => rig.Uploads("scheduled") == 1);
        var beats = rig.Beats;

        // A restart, half a day later: not due, so nothing more.
        rig.Clock.Now = rig.Clock.Now.AddHours(12);
        await rig.RunUntil(() => rig.Beats >= beats + 5);
        Assert.Equal(1, rig.Uploads("scheduled"));

        // A day after the first: due again (the saves changed, so it goes up).
        rig.Ludusavi.ZipBytes = RestoreFixture.InnerZip("save later");
        rig.Clock.Now = rig.Clock.Now.AddHours(12);
        await rig.RunUntil(() => rig.Uploads("scheduled") == 2);
    }

    [Fact]
    public async Task The_loop_restarts_the_period_when_the_clock_went_back()
    {
        using var rig = new Rig();
        AgentSetup.AddCustomGame(rig.Files, RestoreFixture.Title, Directory.CreateDirectory(rig.Dir.Combine("saves")).FullName);
        rig.Ludusavi.Preview = StubLudusavi.Result(new LudusaviGame(RestoreFixture.Title, "Processed", "New", 10, 1, false));
        var state = rig.Files.LoadState();
        state.LastScheduledBackupAt = rig.Clock.Now.AddDays(3);   // written before the clock was put back
        rig.Files.SaveState(state);

        await rig.RunUntil(() => rig.Log.Any(l => l.StartsWith("The clock went back", StringComparison.Ordinal)) && rig.Beats >= 5);
        Assert.Equal(0, rig.Uploads("scheduled"));
        Assert.Equal(rig.Clock.Now.AddHours(24), rig.Service.NextScheduledBackupAt(24));

        // A day after the reset, not three days after the bogus time.
        rig.Clock.Now = rig.Clock.Now.AddHours(24);
        await rig.RunUntil(() => rig.Uploads("scheduled") == 1);
    }

    [Fact]
    public async Task The_loop_backs_up_a_game_after_it_is_closed()
    {
        using var rig = new Rig();
        AgentSetup.SetSchedule(rig.Files, null);   // only after-exit here
        var games = rig.Dir.Combine("games");
        Directory.CreateDirectory(Path.Combine(games, RestoreFixture.Title));
        AgentSetup.AddGameFolder(rig.Files, games);
        rig.Ludusavi.Preview = StubLudusavi.Result(new LudusaviGame(RestoreFixture.Title, "Processed", "New", 10, 1, false));
        var exe = Path.Combine(games, RestoreFixture.Title, "eldenring.exe");
        rig.Processes.Set(new RunningProcess(42, exe));

        var key = $"folder:{RestoreFixture.Title}";
        // Running: nothing is backed up while the game is open.
        await rig.RunUntil(() => rig.Files.LoadState().Games.ContainsKey(key) && rig.Processes.Listed >= 5);
        Assert.Equal(0, rig.Uploads("after_exit"));

        rig.Processes.Set();   // closed
        await rig.RunUntil(() => rig.Uploads("after_exit") == 1);
        Assert.Contains(rig.Log, l => l == "Elden Ring was closed; backing up its saves.");
    }
}
