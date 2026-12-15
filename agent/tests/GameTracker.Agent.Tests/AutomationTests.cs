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
        var running = Snap(ConnectionState.Connected, Now);
        Assert.Equal("Scheduled backups are off.", Presentation.StatusText.NextScheduled(null, running, Now));
        Assert.Equal("Next scheduled backup: in a moment.", Presentation.StatusText.NextScheduled(Now, running, Now));
        Assert.Equal("Next scheduled backup: in 1 min.", Presentation.StatusText.NextScheduled(Now.AddSeconds(61), running, Now));
        Assert.Equal("Next scheduled backup: in 45 min.", Presentation.StatusText.NextScheduled(Now.AddMinutes(45), running, Now));
        Assert.Equal("Next scheduled backup: in 5 h.", Presentation.StatusText.NextScheduled(Now.AddHours(5), running, Now));
    }

    private static AgentSnapshot Snap(ConnectionState c, DateTimeOffset? nextScanAt) =>
        new(c, null, null, null, new HeartbeatSummary(0, 0, 0, 0, 0, new Dictionary<string, int>()), [], null, [], AgentActivity.Idle, null, nextScanAt);

    [Theory]
    [InlineData(ConnectionState.NotPaired, true, "Scheduled backups start once this computer is paired.")]
    [InlineData(ConnectionState.TokenRevoked, true, "Scheduled backups stopped: this computer was unpaired on the server.")]
    [InlineData(ConnectionState.Connected, false, "Scheduled backups happen only while the agent is open (window or tray).")]
    [InlineData(ConnectionState.Connecting, false, "Scheduled backups happen only while the agent is open (window or tray).")]
    [InlineData(ConnectionState.CannotReachServer, true, "Scheduled backups run while the agent is connected to the server.")]
    [InlineData(ConnectionState.Connecting, true, "Scheduled backups run while the agent is connected to the server.")]
    public void No_time_is_promised_when_no_backup_can_run_then(ConnectionState c, bool loopRunning, string expected) =>
        Assert.Equal(expected, Presentation.StatusText.NextScheduled(Now, Snap(c, loopRunning ? Now : null), Now));

    [Fact]
    public void The_scan_and_the_schedule_word_the_same_distance_the_same_way()
    {
        foreach (var d in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(59), TimeSpan.FromSeconds(61), TimeSpan.FromMinutes(12.5),
                     TimeSpan.FromMinutes(89), TimeSpan.FromMinutes(90), TimeSpan.FromHours(5.5) })
        {
            var until = Presentation.StatusText.Until(Now + d, Now);
            Assert.Equal($"Idle · next scan {until}", Presentation.StatusText.Activity(AgentActivity.Idle, Now + d, Now));
            Assert.Equal($"Next scheduled backup: {until}.", Presentation.StatusText.NextScheduled(Now + d, Snap(ConnectionState.Connected, Now), Now));
        }
        Assert.Equal("in 13 min", Presentation.StatusText.Until(Now.AddMinutes(12.5), Now));   // half away from zero
        Assert.Equal("in 2 h", Presentation.StatusText.Until(Now.AddMinutes(90), Now));
        Assert.Equal("in 6 h", Presentation.StatusText.Until(Now.AddHours(5.5), Now));
    }

    [Theory]
    [InlineData("on", true)]
    [InlineData(" YES ", true)]
    [InlineData("True", true)]
    [InlineData("off", false)]
    [InlineData("no", false)]
    [InlineData("FALSE", false)]
    [InlineData("maybe", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void On_and_off_as_a_person_types_them(string? text, bool? expected)
    {
        Assert.Equal(expected, BackupSchedule.TryParseOnOff(text));
        if (expected is { } e) Assert.Equal(e, BackupSchedule.ParseOnOff(text!, "--after-exit"));
        else if (text is not null) Assert.Throws<ArgumentException>(() => BackupSchedule.ParseOnOff(text, "--after-exit"));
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
    [InlineData("""{"server":"https://gt.example","backupSchedule":{"every":6},"afterExitBackups":"maybe"}""", 24, true)]
    [InlineData("""{"server":"https://gt.example","afterExitBackups":"false"}""", 24, false)]
    [InlineData("""{"server":"https://gt.example","afterExitBackups":"off"}""", 24, false)]
    [InlineData("""{"server":"https://gt.example","afterExitBackups":"on"}""", 24, true)]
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
    [WindowsFact]
    public void The_windows_lister_finds_this_very_process_by_its_path()
    {
        if (!OperatingSystem.IsWindows()) return;
        var self = Environment.ProcessPath!;
        var listed = new WindowsProcessLister().List();
        Assert.Contains(listed, p => p.Id == Environment.ProcessId
                                     && string.Equals(p.ExePath, self, StringComparison.OrdinalIgnoreCase));
    }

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
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        Assert.Equal(1, rig.Uploads("scheduled"));
        Assert.Equal(rig.Clock.Now, rig.Files.LoadState().LastScheduledBackupAt);
        // What a restarted agent reads: the next one is a day on, not now.
        using (var restarted = new AgentService(rig.Files, rig.Ludusavi, null, null) { Clock = rig.Clock })
        {
            Assert.Equal(rig.Clock.Now.AddHours(24), restarted.NextScheduledBackupAt(24));
        }

        await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default);
        Assert.Equal(1, rig.Uploads("scheduled"));   // unchanged, and still on the server

        // The owner deleted it on the web (or retention did): unchanged saves are uploaded
        // again, not called "unchanged" against a backup that no longer exists.
        var deleted = rig.Files.LoadState().Games[RestoreFixture.Key].LastBackupId!.Value;
        rig.Server.Delete(deleted);
        Assert.Equal(0, rig.Uploads("scheduled"));
        await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default);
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

        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));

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
        rig.Service.Automation.MarkClosed(RestoreFixture.Key);
        Assert.Equal(AutoOutcome.Off, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        Assert.Equal(AutoOutcome.Off, await rig.Service.Automation.RunAfterExitBackupsAsync(rig.Api, default));
        Assert.Empty(rig.Server.Triggers);
    }

    [Fact]
    public async Task Nothing_automatic_runs_during_a_restore_and_a_closed_game_waits_for_it()
    {
        using var rig = new Rig();
        rig.Service.Automation.MarkClosed(RestoreFixture.Key);
        var during = new List<AutoOutcome>();
        rig.Ludusavi.RestoreResult = _ =>
        {
            // Called while the restore holds the work gate, between its checks and its write.
            during.Add(rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default).GetAwaiter().GetResult());
            during.Add(rig.Service.Automation.RunAfterExitBackupsAsync(rig.Api, default).GetAwaiter().GetResult());
            return RestoreFixture.Preview(RestoreFixture.Save);
        };
        var id = rig.Server.Store(RestoreFixture.Outer());

        var report = await rig.Service.RestoreAsync(rig.Api, id, null, null);

        Assert.Equal(RestoreOutcome.Restored, report.Outcome);
        Assert.Equal([AutoOutcome.Busy, AutoOutcome.Busy], during);
        Assert.Equal(0, rig.Uploads("scheduled") + rig.Uploads("after_exit"));
        Assert.Null(rig.Files.LoadState().LastScheduledBackupAt);   // still due: the loop asks again

        // Once the restore is over, the closed game is still due, and goes up now (its saves
        // differ from the safety backup's: the game ran on the restored ones).
        rig.Ludusavi.ZipBytes = RestoreFixture.InnerZip("played after the restore");
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunAfterExitBackupsAsync(rig.Api, default));
        Assert.Equal(1, rig.Uploads("after_exit"));
    }

    [Fact]
    public async Task Nothing_automatic_runs_during_a_backup_either()
    {
        using var rig = new Rig();
        AutoOutcome? during = null;
        // The upload's first request runs inside the manual backup, which holds the gate.
        var outer = rig.Server.Extra!;
        rig.Server.Extra = r =>
        {
            if (r.Path == "/api/v2/agent/uploads" && during is null)
            {
                during = rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default).GetAwaiter().GetResult();
            }
            return outer(r);
        };
        await rig.Service.BackupAsync(rig.Api, RestoreFixture.Key, SaveTriggers.Manual);
        Assert.Equal(AutoOutcome.Busy, during);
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


    // ------------------------------------------------------------ AG-6 review fixes

    /// <summary>Three games with saves: "Aaa", "Bbb" and the seeded ELDEN RING, in that order.</summary>
    private static void ThreeGames(Rig rig)
    {
        var state = rig.Files.LoadState();
        state.Games["steam:2"] = new GameState { Name = "Aaa", Source = "steam", HasSaves = true, LudusaviTitle = "Aaa" };
        state.Games["steam:3"] = new GameState { Name = "Bbb", Source = "steam", HasSaves = true, LudusaviTitle = "Bbb" };
        rig.Files.SaveState(state);
    }

    private static int Lists(Rig rig) =>
        rig.Server.Handler.Requests.Count(r => r.Method == HttpMethod.Get && r.Path.StartsWith("/api/v2/agent/backups", StringComparison.Ordinal)
                                               && !r.Path.EndsWith("/content", StringComparison.Ordinal));

    [Fact]
    public async Task A_pass_asks_for_the_backup_list_once_not_once_per_game()
    {
        using var rig = new Rig();
        ThreeGames(rig);
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        Assert.Equal(3, rig.Uploads("scheduled"));
        var before = Lists(rig);
        rig.Clock.Now = rig.Clock.Now.AddDays(1);
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        Assert.Equal(3, rig.Uploads("scheduled"));   // all three unchanged...
        Assert.Equal(1, Lists(rig) - before);       // ...on ONE list request
    }

    [Fact]
    public async Task A_429_stops_the_pass_honours_retry_after_and_keeps_it_due()
    {
        using var rig = new Rig();
        ThreeGames(rig);
        var outer = rig.Server.Extra!;
        var uploads = 0;
        rig.Server.Extra = r =>
        {
            if (r.Path == "/api/v2/agent/uploads" && Interlocked.Increment(ref uploads) > 1)
            {
                var res = FakeHandler.Json(HttpStatusCode.TooManyRequests, """{"title":"x","status":429,"code":"rate_limited"}""");
                res.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(10));
                return res;
            }
            return outer(r);
        };

        Assert.Equal(AutoOutcome.CutShort, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));

        Assert.Equal(1, rig.Uploads("scheduled"));                       // Aaa went up; Bbb hit the 429...
        Assert.Null(rig.Files.LoadState().Games["steam:3"].LastBackupId);
        Assert.Null(rig.Files.LoadState().Games[RestoreFixture.Key].LastBackupId);   // ...and ELDEN RING was never tried
        Assert.Null(rig.Files.LoadState().LastScheduledBackupAt);        // still due
        Assert.Null(rig.Files.LoadState().Games["steam:3"].LastError);   // the server's 429 is not the game's failure
        Assert.Equal(rig.Clock.Now.AddMinutes(10), rig.Service.Automation.AutomaticNotBefore);
        Assert.Contains(rig.Log, l => l == "The scheduled backup stopped after 2 of 3 games: the server asked the agent to slow down. It will go on later.");
    }

    [Fact]
    public async Task An_unreachable_server_mid_pass_backs_off_and_a_closed_game_stays_due()
    {
        using var rig = new Rig();
        var outer = rig.Server.Extra!;
        rig.Server.Extra = r => r.Path == "/api/v2/agent/uploads" ? throw new HttpRequestException("down") : outer(r);
        rig.Service.Automation.MarkClosed(RestoreFixture.Key);

        Assert.Equal(AutoOutcome.CutShort, await rig.Service.Automation.RunAfterExitBackupsAsync(rig.Api, default));
        Assert.Equal(rig.Clock.Now + BackupAutomation.AutomaticBackoff, rig.Service.Automation.AutomaticNotBefore);

        rig.Server.Extra = outer;   // back
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunAfterExitBackupsAsync(rig.Api, default));
        Assert.Equal(1, rig.Uploads("after_exit"));   // the game it stopped on was still due
    }

    [Fact]
    public async Task A_pass_gives_way_to_a_backup_the_window_asked_for()
    {
        using var rig = new Rig();
        ThreeGames(rig);
        var outer = rig.Server.Extra!;
        Task? manual = null;
        rig.Server.Extra = r =>
        {
            if (r.Path == "/api/v2/agent/uploads" && manual is null)
            {
                // The window's "Back up" while the pass uploads its first game.
                manual = Task.Run(() => rig.Service.BackupAsync(rig.Api, RestoreFixture.Key, SaveTriggers.Manual));
                SpinWait.SpinUntil(() => rig.Service.ShouldYield, TimeSpan.FromSeconds(10));
            }
            return outer(r);
        };

        Assert.Equal(AutoOutcome.CutShort, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        await manual!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, rig.Uploads("scheduled"));   // one game, then it gave way
        Assert.Equal(1, rig.Uploads("manual"));
        Assert.Null(rig.Files.LoadState().LastScheduledBackupAt);
        Assert.Contains(rig.Log, l => l.StartsWith("The scheduled backup stopped after 1 of 3 games: other work is waiting.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_command_that_arrives_mid_pass_runs_before_the_rest_of_it()
    {
        using var rig = new Rig();
        AgentSetup.AddCustomGame(rig.Files, RestoreFixture.Title, Directory.CreateDirectory(rig.Dir.Combine("saves")).FullName);
        foreach (var t in new[] { "Aaa", "Bbb" })
        {
            AgentSetup.AddCustomGame(rig.Files, t, Directory.CreateDirectory(rig.Dir.Combine("saves-" + t)).FullName);
        }
        rig.Ludusavi.Preview = StubLudusavi.Result(
            new LudusaviGame(RestoreFixture.Title, "Processed", "New", 10, 1, false),
            new LudusaviGame("Aaa", "Processed", "New", 10, 1, false),
            new LudusaviGame("Bbb", "Processed", "New", 10, 1, false));
        var outer = rig.Server.Extra!;
        var order = new List<string>();
        var sendCommand = 0;
        rig.Server.Extra = r =>
        {
            if (r.Path == "/api/v2/agent/heartbeat" && Interlocked.CompareExchange(ref sendCommand, 2, 1) == 1)
            {
                Interlocked.Increment(ref rig.Beats);
                return FakeHandler.Json(HttpStatusCode.OK,
                    """{"serverTime":"2026-12-15T12:00:00Z","commands":[{"id":7,"kind":"rescan","backupId":null,"gameKey":null}]}""");
            }
            if (r.Path == "/api/v2/agent/uploads")
            {
                lock (order) order.Add("upload");
                if (Interlocked.CompareExchange(ref sendCommand, 1, 0) == 0)
                {
                    // Hold the first upload until the loop has queued the command behind it.
                    SpinWait.SpinUntil(() => rig.Service.ShouldYield, TimeSpan.FromSeconds(10));
                }
            }
            if (r.Path == "/api/v2/agent/commands/7/result") lock (order) order.Add("command");
            return outer(r);
        };

        await rig.RunUntil(() => rig.Uploads("scheduled") == 3);

        lock (order) Assert.Equal(["upload", "command", "upload", "upload"], order);
        Assert.Contains(rig.Log, l => l.StartsWith("The scheduled backup stopped after 1 of 3 games: other work is waiting.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_scheduled_pass_skips_a_running_game_even_with_after_exit_off()
    {
        using var rig = new Rig();
        AgentSetup.SetAfterExit(rig.Files, false);
        var games = rig.Dir.Combine("games");
        Directory.CreateDirectory(Path.Combine(games, RestoreFixture.Title));
        AgentSetup.AddGameFolder(rig.Files, games);
        rig.Ludusavi.Preview = StubLudusavi.Result(new LudusaviGame(RestoreFixture.Title, "Processed", "New", 10, 1, false));
        rig.Processes.Set(new RunningProcess(42, Path.Combine(games, RestoreFixture.Title, "bin", "eldenring.exe")));

        await rig.RunUntil(() => rig.Log.Any(l => l.StartsWith("Scheduled backup:", StringComparison.Ordinal)));

        Assert.Equal(0, rig.Uploads("scheduled"));
        // After-exit is off, so nothing promises a backup when it is closed (Architect re-review).
        Assert.Contains(rig.Log, l => l == "Scheduled backup: 0 uploaded, 0 unchanged, 1 skipped while running.");
        Assert.True(rig.Processes.Listed > 0);
        Assert.Equal(0, rig.Uploads("after_exit"));   // and nothing after it, since that is off
    }

    [Fact]
    public async Task An_upgraded_agent_starts_its_schedule_one_period_on_not_at_once()
    {
        using var rig = new Rig();
        AgentSetup.AddCustomGame(rig.Files, RestoreFixture.Title, Directory.CreateDirectory(rig.Dir.Combine("saves")).FullName);
        rig.Ludusavi.Preview = StubLudusavi.Result(new LudusaviGame(RestoreFixture.Title, "Processed", "New", 10, 1, false));
        var state = rig.Files.LoadState();
        state.LastScanAt = rig.Clock.Now.AddDays(-40);   // an agent from before schedules existed
        rig.Files.SaveState(state);

        await rig.RunUntil(() => rig.Beats >= 5);

        Assert.Equal(0, rig.Uploads("scheduled"));
        Assert.Equal(rig.Clock.Now, rig.Files.LoadState().LastScheduledBackupAt);   // persisted: a restart does not flood either
        Assert.Contains(rig.Log, l => l.StartsWith("Scheduled backups start one period from now", StringComparison.Ordinal));

        rig.Clock.Now = rig.Clock.Now.AddHours(24);
        await rig.RunUntil(() => rig.Uploads("scheduled") >= 1);
    }

    [Fact]
    public async Task A_fresh_pairing_backs_up_at_the_first_due_time()
    {
        using var rig = new Rig();
        AgentSetup.AddCustomGame(rig.Files, RestoreFixture.Title, Directory.CreateDirectory(rig.Dir.Combine("saves")).FullName);
        rig.Ludusavi.Preview = StubLudusavi.Result(new LudusaviGame(RestoreFixture.Title, "Processed", "New", 10, 1, false));
        Assert.Null(rig.Files.LoadState().LastScanAt);

        await rig.RunUntil(() => rig.Uploads("scheduled") == 1);   // the first scan does not count as an old install
        Assert.DoesNotContain(rig.Log, l => l.StartsWith("Scheduled backups start one period from now", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_clock_back_reset_is_written_so_a_restart_keeps_it()
    {
        using var rig = new Rig();
        var state = rig.Files.LoadState();
        state.LastScheduledBackupAt = rig.Clock.Now.AddDays(3);
        rig.Files.SaveState(state);

        // Written even when the first scan held the gate at that moment: a heartbeat later.
        await rig.RunUntil(() => rig.Log.Any(l => l.StartsWith("The clock went back", StringComparison.Ordinal))
                                 && rig.Files.LoadState().LastScheduledBackupAt == rig.Clock.Now);
        using var restarted = new AgentService(rig.Files, rig.Ludusavi, null, null) { Clock = rig.Clock };
        Assert.Equal(rig.Clock.Now.AddHours(24), restarted.NextScheduledBackupAt(24));
    }

    [Fact]
    public async Task A_game_closed_while_the_server_is_unreachable_is_backed_up_once_it_answers()
    {
        using var rig = new Rig();
        AgentSetup.SetSchedule(rig.Files, null);
        var games = rig.Dir.Combine("games");
        Directory.CreateDirectory(Path.Combine(games, RestoreFixture.Title));
        AgentSetup.AddGameFolder(rig.Files, games);
        rig.Ludusavi.Preview = StubLudusavi.Result(new LudusaviGame(RestoreFixture.Title, "Processed", "New", 10, 1, false));
        rig.Processes.Set(new RunningProcess(42, Path.Combine(games, RestoreFixture.Title, "eldenring.exe")));
        var key = $"folder:{RestoreFixture.Title}";
        await rig.RunUntil(() => rig.Files.LoadState().Games.ContainsKey(key) && rig.Processes.Listed >= 3);

        // The server goes away; the game is closed meanwhile.
        var outer = rig.Server.Extra!;
        var down = 1;
        rig.Server.Extra = r => Volatile.Read(ref down) == 1 && r.Path == "/api/v2/agent/heartbeat" ? throw new HttpRequestException("down") : outer(r);
        rig.Processes.Set();
        var listed = rig.Processes.Listed;
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = rig.Service.RunAsync(rig.Api, cts.Token);
        SpinWait.SpinUntil(() => rig.Processes.Listed >= listed + 3, TimeSpan.FromSeconds(10));
        Assert.True(rig.Processes.Listed >= listed + 3, "processes are looked at while the heartbeat fails");
        Assert.Equal(0, rig.Uploads("after_exit"));
        Volatile.Write(ref down, 0);
        SpinWait.SpinUntil(() => rig.Uploads("after_exit") == 1, TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        await run;
        Assert.Equal(1, rig.Uploads("after_exit"));
    }

    // ------------------------------------------------------------ CISO / Architect re-review

    private static int OwnerLists(Rig rig) =>
        rig.Server.Handler.Requests.Count(r => r.Method == HttpMethod.Get && r.Path == "/api/v2/agent/backups");

    private static int GameLists(Rig rig) =>
        rig.Server.Handler.Requests.Count(r => r.Method == HttpMethod.Get && r.Path.StartsWith("/api/v2/agent/backups?gameKey=", StringComparison.Ordinal));

    [Fact]
    public async Task A_backup_older_than_the_owners_newest_500_is_still_found_and_not_uploaded_again()
    {
        using var rig = new Rig();
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        var mine = rig.Files.LoadState().Games[RestoreFixture.Key].LastBackupId!.Value;
        // 500 newer backups of other games: the owner-wide list is full and leaves this one out.
        for (var i = 0; i < StoredBackups.OwnerListCap; i++) rig.Server.Store([1, 2, (byte)i], gameKey: "steam:999");
        rig.Server.OwnerListCap = StoredBackups.OwnerListCap;
        var (owner, game) = (OwnerLists(rig), GameLists(rig));

        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));

        Assert.Equal(1, rig.Uploads("scheduled"));                                        // no second upload
        Assert.Equal(mine, rig.Files.LoadState().Games[RestoreFixture.Key].LastBackupId);
        Assert.Equal(1, OwnerLists(rig) - owner);
        Assert.Equal(1, GameLists(rig) - game);                                          // the game's own list decided

        // Deleted for real: the game's own list says so, and it goes up again.
        rig.Server.Delete(mine);
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        Assert.Equal(1, rig.Uploads("scheduled"));
        Assert.NotEqual(mine, rig.Files.LoadState().Games[RestoreFixture.Key].LastBackupId);
    }

    [Fact]
    public async Task A_list_that_was_not_cut_off_decides_alone()
    {
        using var rig = new Rig();
        rig.Server.OwnerListCap = StoredBackups.OwnerListCap;   // set, but this owner has fewer
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        rig.Server.Delete(rig.Files.LoadState().Games[RestoreFixture.Key].LastBackupId!.Value);
        var game = GameLists(rig);

        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));

        Assert.Equal(1, rig.Uploads("scheduled"));   // uploaded again
        Assert.Equal(game, GameLists(rig));          // without asking for the game's own list
    }

    [Fact]
    public async Task The_server_pushing_back_again_and_again_doubles_the_wait_up_to_an_hour()
    {
        using var rig = new Rig();
        var outer = rig.Server.Extra!;
        TimeSpan? retryAfter = null;
        var down = true;
        rig.Server.Extra = r =>
        {
            if (down && r.Path == "/api/v2/agent/uploads")
            {
                if (retryAfter is null) throw new HttpRequestException("down");
                var res = FakeHandler.Json(HttpStatusCode.TooManyRequests, """{"title":"x","status":429,"code":"rate_limited"}""");
                res.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter.Value);
                return res;
            }
            return outer(r);
        };
        async Task<TimeSpan> Fail()
        {
            Assert.Equal(AutoOutcome.CutShort, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
            return rig.Service.Automation.AutomaticNotBefore!.Value - rig.Clock.Now;
        }

        Assert.Equal(TimeSpan.FromMinutes(5), await Fail());
        Assert.Equal(TimeSpan.FromMinutes(10), await Fail());
        retryAfter = TimeSpan.FromMinutes(25);
        Assert.Equal(TimeSpan.FromMinutes(25), await Fail());     // above the doubling (20): Retry-After wins
        retryAfter = TimeSpan.FromMinutes(1);
        Assert.Equal(TimeSpan.FromMinutes(40), await Fail());     // below it: the doubling goes on
        retryAfter = null;
        Assert.Equal(TimeSpan.FromHours(1), await Fail());       // 80 min, capped
        Assert.Equal(TimeSpan.FromHours(1), await Fail());       // capped
        retryAfter = TimeSpan.FromHours(5);
        Assert.Equal(TimeSpan.FromHours(1), await Fail());       // and the hour caps Retry-After too

        down = false;                                             // a pass that completes...
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        (down, retryAfter) = (true, null);
        rig.Ludusavi.ZipBytes = RestoreFixture.InnerZip("changed");
        Assert.Equal(TimeSpan.FromMinutes(5), await Fail());     // ...starts the backoff over
    }

    [Fact]
    public async Task A_clock_put_back_does_not_hold_automatic_backups_for_days()
    {
        using var rig = new Rig();
        AgentSetup.AddCustomGame(rig.Files, RestoreFixture.Title, Directory.CreateDirectory(rig.Dir.Combine("saves")).FullName);
        rig.Ludusavi.Preview = StubLudusavi.Result(new LudusaviGame(RestoreFixture.Title, "Processed", "New", 10, 1, false));
        var outer = rig.Server.Extra!;
        rig.Server.Extra = r => r.Path == "/api/v2/agent/uploads" ? throw new HttpRequestException("down") : outer(r);
        Assert.Equal(AutoOutcome.CutShort, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        rig.Server.Extra = outer;

        rig.Clock.Now = rig.Clock.Now.AddDays(-2);   // the not-before is now two days away
        await rig.RunUntil(() => rig.Service.Automation.AutomaticNotBefore == rig.Clock.Now + BackupAutomation.AutomaticBackoffMax);
    }

    // ------------------------------------------------------------ a cut-short pass resumes

    /// <summary>Three games, and a 429 on the SECOND upload of the pass only.</summary>
    private static Func<int> ThrottleSecondUpload(Rig rig, Func<bool> active)
    {
        ThreeGames(rig);
        var outer = rig.Server.Extra!;
        var uploads = 0;
        rig.Server.Extra = r =>
        {
            if (r.Path == "/api/v2/agent/uploads" && active() && Interlocked.Increment(ref uploads) == 2)
            {
                return FakeHandler.Json(HttpStatusCode.TooManyRequests, """{"title":"x","status":429,"code":"rate_limited"}""");
            }
            return outer(r);
        };
        return () => uploads;
    }

    [Fact]
    public async Task A_pass_cut_short_goes_on_from_the_game_it_stopped_on_not_from_the_first()
    {
        using var rig = new Rig();
        var throttle = true;
        ThrottleSecondUpload(rig, () => throttle);
        Assert.Equal(AutoOutcome.CutShort, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        Assert.Equal(1, rig.Uploads("scheduled"));                     // Aaa went up, Bbb hit the 429
        var aaa = rig.Files.LoadState().Games["steam:2"].LastBackupId;
        Assert.NotNull(aaa);

        // The saves change before the next attempt: a pass from the FIRST game would upload
        // Aaa again (and, on a big account, spend the budget on the same games every time).
        throttle = false;
        rig.Ludusavi.ZipBytes = RestoreFixture.InnerZip("changed");
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));

        Assert.Equal(3, rig.Uploads("scheduled"));                     // Bbb and ELDEN RING only
        Assert.Equal(aaa, rig.Files.LoadState().Games["steam:2"].LastBackupId);
        Assert.NotNull(rig.Files.LoadState().Games["steam:3"].LastBackupId);
        Assert.NotNull(rig.Files.LoadState().Games[RestoreFixture.Key].LastBackupId);
        Assert.Equal(rig.Clock.Now, rig.Files.LoadState().LastScheduledBackupAt);   // the period is done
        Assert.Contains(rig.Log, l => l == "Scheduled backup: 2 uploaded, 0 unchanged, 1 done earlier.");

        // The next period starts from the first game again.
        rig.Clock.Now = rig.Clock.Now.AddDays(1);
        rig.Ludusavi.ZipBytes = RestoreFixture.InnerZip("changed again");
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        Assert.Equal(6, rig.Uploads("scheduled"));
        Assert.NotEqual(aaa, rig.Files.LoadState().Games["steam:2"].LastBackupId);
    }

    [Fact]
    public async Task A_new_schedule_starts_the_pass_over()
    {
        using var rig = new Rig();
        var throttle = true;
        ThrottleSecondUpload(rig, () => throttle);
        Assert.Equal(AutoOutcome.CutShort, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        throttle = false;
        rig.Ludusavi.ZipBytes = RestoreFixture.InnerZip("changed");

        AgentSetup.SetSchedule(rig.Files, 6);
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        Assert.Equal(4, rig.Uploads("scheduled"));                     // Aaa again: a new schedule, a new pass
    }

    [Fact]
    public async Task Turning_the_schedule_off_forgets_a_cut_short_pass()
    {
        using var rig = new Rig();
        var throttle = true;
        ThrottleSecondUpload(rig, () => throttle);
        Assert.Equal(AutoOutcome.CutShort, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        throttle = false;
        rig.Ludusavi.ZipBytes = RestoreFixture.InnerZip("changed");

        // Off, as the window saves it: only the run loop sees it (the worker's Off branch is
        // never queued then), and on again with the SAME schedule before any pass runs.
        AgentSetup.SetSchedule(rig.Files, null);
        rig.Service.Automation.QueueDue(connected: true, _ => { });
        AgentSetup.SetSchedule(rig.Files, 24);

        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        Assert.Equal(4, rig.Uploads("scheduled"));                     // Aaa again: from the first game
        Assert.Contains(rig.Log, l => l == "Scheduled backup: 3 uploaded, 0 unchanged.");
    }

    [Fact]
    public async Task A_game_is_done_for_one_period_only_even_while_every_pass_is_cut_short()
    {
        using var rig = new Rig();
        AgentSetup.SetSchedule(rig.Files, 6);
        var throttle = true;
        ThrottleSecondUpload(rig, () => throttle);
        Assert.Equal(AutoOutcome.CutShort, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));
        var aaa = rig.Files.LoadState().Games["steam:2"].LastBackupId;

        // Seven hours of passes cut short record no period, so the period's key has not moved;
        // Aaa's saves are due again all the same.
        rig.Clock.Now = rig.Clock.Now.AddHours(7);
        throttle = false;
        rig.Ludusavi.ZipBytes = RestoreFixture.InnerZip("changed");
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));

        Assert.Equal(4, rig.Uploads("scheduled"));
        Assert.NotEqual(aaa, rig.Files.LoadState().Games["steam:2"].LastBackupId);
    }

    [Fact]
    public async Task A_clock_put_back_during_a_cut_short_pass_starts_it_from_the_first_game()
    {
        using var rig = new Rig();
        var state = rig.Files.LoadState();
        state.LastScheduledBackupAt = rig.Clock.Now.AddHours(-25);   // due
        rig.Files.SaveState(state);
        var throttle = true;
        ThrottleSecondUpload(rig, () => throttle);
        Assert.Equal(AutoOutcome.CutShort, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));

        // Put back: Aaa's "done" is now in the future, and so no longer counts. (The loop's
        // period restart cannot run first here: the 429's backoff holds it.)
        rig.Clock.Now = rig.Clock.Now.AddDays(-3);
        throttle = false;
        rig.Ludusavi.ZipBytes = RestoreFixture.InnerZip("changed");
        Assert.Equal(AutoOutcome.Ran, await rig.Service.Automation.RunScheduledBackupsAsync(rig.Api, default));

        Assert.Equal(4, rig.Uploads("scheduled"));                     // Aaa again
    }
}
