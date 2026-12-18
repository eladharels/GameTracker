using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GameTracker.Agent.Api;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent.Window;

/// <summary>
/// <c>GameTrackerAgent.exe --self-test &lt;folder&gt;</c>, run by agent.yml on windows-latest:
/// builds the real window over sample data, renders each screen to a PNG (what the UI/UX
/// review looks at), and fails on any binding error. XAML is checked only when it runs, and
/// a typo in a binding path is otherwise silent: the field is simply empty.
/// Touches no server (every request is refused), no registry and no real agent folder.
/// </summary>
internal static class SelfTest
{
    public static int Run(Application app, DirectoryInfo outDir)
    {
        // A DirectoryInfo, not a string: every file below is named here, inside it.
        outDir.Create();
        var report = new List<string>();
        var bindingErrors = new BindingErrorListener();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindingErrors);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        var temp = Path.Combine(Path.GetTempPath(), "gt-agent-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = new AgentFiles(temp);
            Seed(files, temp);
            var tokens = new MemoryTokenStore();
            tokens.Save("gt_pat_selftest");
            var log = new ActivityLog();
            foreach (var line in SampleLog) log.Add(line);
            using var http = new HttpClient(new RefuseEverything());
            using var service = new AgentService(files, new LudusaviRunner(Path.Combine(temp, "none"), files.LudusaviConfigDir, null), null, null, log.Add);
            var runtime = new AgentRuntime(files, tokens, http, service, log);
            var view = new NoView(app);
            var vm = new MainViewModel(runtime, files, app.Dispatcher, view, new NoAutostart());
            var window = new MainWindow(vm)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -32000,
                Top = -32000,
                ShowActivated = false,
                ShowInTaskbar = false,
                Width = 1040,
                Height = 720,
            };
            window.Show();

            var games = SampleGames();
            var now = DateTimeOffset.UtcNow;
            var connected = new AgentSnapshot(ConnectionState.Connected, null, now.AddSeconds(-20), TimeSpan.FromMilliseconds(42),
                new HeartbeatSummary(games.Count, games.Count(g => g.HasSaves), games.Count(g => g.Status == GameStatus.Changed),
                    games.Count(g => g.Status == GameStatus.NeverBackedUp), games.Count(g => g.Status == GameStatus.Failed),
                    new Dictionary<string, int> { ["steam"] = 7, ["epic"] = 2, ["gog"] = 1, ["custom"] = 1 }),
                games, now.AddHours(-2), [], new AgentActivity(ActivityKind.BackingUp, "Hollow Knight", 0.62), "0.31.0",
                NextScanAt: now.AddHours(4));
            var paired = new PairingInfo(true, "https://gametracker.example.com", "ann", "ANN-DESKTOP");

            void Shot(string name, AgentSnapshot s, PairingInfo p, int tab, Action? also = null)
            {
                vm.Render(s, p);
                vm.SelectedTab = tab;
                also?.Invoke();
                Flush(window);
                Save(window.Root, Path.Combine(outDir.FullName, name + ".png"));
                report.Add($"rendered {name}");
            }

            Shot("1-overview-backing-up", connected, paired, MainViewModel.OverviewTab);
            Check(vm.ActivityText == "Backing up Hollow Knight… 62%", "the overview shows the upload's progress");
            Check(vm.TrayStatus == "Connected · Backing up Hollow Knight… 62%", "the tray menu's first line says what is happening");
            // AG-6 part 2: the update notice, and its button pointing at the server's installer.
            Check(!vm.HasUpdate, "no update notice while nothing newer is known");
            Shot("1b-overview-update", connected with { Activity = AgentActivity.Idle }, paired, MainViewModel.OverviewTab,
                () => vm.ShowUpdate(new Version(9, 9, 9)));
            Check(window.UpdateBanner.IsVisible && vm.UpdateText.StartsWith("Version 9.9.9 is available. Download the installer", StringComparison.Ordinal),
                "a newer version is announced");
            vm.DownloadUpdateCommand.Execute(null);
            Flush(window);
            Check(view.Opened?.AbsoluteUri == "https://gametracker.example.com/download/gametracker-agent.exe?v=9.9.9",
                "the button opens the server's installer in the browser");
            vm.ShowUpdate(null);
            Shot("2-games", connected with { Activity = AgentActivity.Idle }, paired, MainViewModel.GamesTab,
                () => vm.SelectedGame = vm.Games.First(g => g.StatusKey == nameof(GameStatus.Failed)));
            Check(window.GamesList.Items.Count == games.Count, "every game is listed");
            Check(vm.ActivityText.StartsWith("Idle · next scan in", StringComparison.Ordinal), "idle says when the next scan is due");
            Check(vm.OpenFolderCommand.CanExecute(null), "a game with a save folder can open it");
            Check(vm.BackupAllCommand.CanExecute(null), "games that are not up to date can all be backed up");
            // The 30 s tick re-renders the same list: the selected row must survive it.
            var selected = vm.SelectedGame;
            vm.Render(connected with { Activity = AgentActivity.Idle }, paired);
            Check(selected is not null && ReferenceEquals(vm.SelectedGame, selected) && ReferenceEquals(window.GamesList.SelectedItem, selected),
                "a re-render keeps the selected game");
            // Several rows at once (Ctrl/Shift): all stay selected across a re-render.
            Shot("2b-games-several", connected with { Activity = AgentActivity.Idle }, paired, MainViewModel.GamesTab, () =>
            {
                window.GamesList.SelectedItems.Clear();
                foreach (var row in vm.Games.Where(g => g.StatusKey == nameof(GameStatus.Changed))) window.GamesList.SelectedItems.Add(row);
            });
            vm.Render(connected with { Activity = AgentActivity.Idle, Games = [.. games] }, paired);   // a new list
            Flush(window);
            Check(window.GamesList.SelectedItems.Count == games.Count(g => g.Status == GameStatus.Changed),
                "a rebuilt list keeps every selected game");
            // The Games tab DURING a backup: its own footer says what is running (UI/UX).
            Shot("2c-games-backing-up", connected, paired, MainViewModel.GamesTab);
            Check(vm.IsBusy && vm.ActivityText == "Backing up Hollow Knight… 62%", "the Games tab shows the running backup");
            Shot("3-activity", connected with { Activity = AgentActivity.Idle }, paired, MainViewModel.ActivityTab);
            Shot("4-settings-paired", connected with { Activity = AgentActivity.Idle }, paired, MainViewModel.SettingsTab);
            // AG-7: the saves left unmatched and the owner's links, from the seeded files.
            Check(vm.UnmatchedSaves.Count == 2 && vm.UnmatchedSaves[0].Text.StartsWith("Grand Theft Auto V · ", StringComparison.Ordinal),
                "the saves the last scan left unmatched are listed");
            Check(vm.GameLinks.Count == 1 && vm.GameLinks[0].Text == "CTRL Remastered uses the saves of Control Ultimate Edition",
                "a link names its game and the saves it took");
            Check(!vm.LinkCommand.CanExecute(null) && !vm.UnlinkCommand.CanExecute(null), "Link and Unlink wait for a selection");
            vm.SelectedUnmatched = vm.UnmatchedSaves[0];
            Check(vm.LinkCommand.CanExecute(null), "a selected save can be linked");
            Shot("4d-settings-link", connected with { Activity = AgentActivity.Idle }, paired, MainViewModel.SettingsTab,
                () => { Flush(window); window.LinkCard.BringIntoView(); });
            // Every accent re-colours the window without a binding error; Emerald is kept.
            foreach (var accent in vm.AccentChoices.ToList()) vm.SelectedAccent = accent;
            vm.SelectedAccent = vm.AccentChoices.First(a => a.Name == "Emerald");
            Check(files.LoadSettings().Accent == "Emerald" && view.Applied == "Emerald", "the accent is applied and kept");
            Shot("4b-settings-emerald", connected with { Activity = AgentActivity.Idle }, paired, MainViewModel.SettingsTab);
            vm.SelectedAccent = vm.AccentChoices.First(a => a.Name == "Violet");
            // AG-6: the schedule and after-exit choices are kept, and the seeded ones are shown.
            Check(vm.SelectedSchedule.Hours == 6 && !vm.AfterExitBackups, "the stored automatic-backup settings are shown");
            foreach (var choice in vm.ScheduleChoices.ToList()) vm.SelectedSchedule = choice;
            vm.SelectedSchedule = vm.ScheduleChoices.First(c => c.Hours == 24);
            vm.AfterExitBackups = true;
            Check(files.LoadSettings() is { ScheduleHours: 24, AfterExitEnabled: true } && vm.NextScheduledText.StartsWith("Next scheduled backup", StringComparison.Ordinal),
                "the automatic-backup settings are kept");
            // The card sits below the fold: scroll it into view, or the shot shows the pairing card again.
            Shot("4c-settings-automatic", connected with { Activity = AgentActivity.Idle }, paired, MainViewModel.SettingsTab,
                () => { Flush(window); window.AutomaticCard.BringIntoView(); });
            vm.Render(connected with { Connection = ConnectionState.CannotReachServer, Activity = AgentActivity.Idle }, paired);
            Check(vm.NextScheduledText == "Scheduled backups run while the agent is connected to the server.",
                "no backup time is promised while the server cannot be reached");
            Shot("5-overview-unreachable", connected with
            {
                Connection = ConnectionState.CannotReachServer,
                LastHeartbeatAt = now.AddMinutes(-12),
                LastError = "No such host is known. (gametracker.example.com:443)",
                Activity = AgentActivity.Idle,
                LastScanProblems = [@"Could not read D:\SteamLibrary\steamapps\libraryfolders.vdf: access denied."],
                LastScanError = "Ludusavi is missing: C:\\Program Files\\GameTracker Agent\\ludusavi.exe",
            }, paired, MainViewModel.OverviewTab);
            Check(vm.ScanError is not null, "a scan that could not check saves says why");
            Check(vm.HasFix && vm.FixLabel == "Try again", "an unreachable server offers Try again");
            var notPaired = new PairingInfo(false, null, null, null);
            Shot("6-first-run", new AgentSnapshot(ConnectionState.NotPaired, null, null, null,
                new HeartbeatSummary(0, 0, 0, 0, 0, new Dictionary<string, int>()), [], null, [], AgentActivity.Idle, null),
                notPaired, MainViewModel.OverviewTab);
            Check(!vm.HasChanged && !vm.HasFailed, "zero counts are not shown as alarms");
            Shot("7-settings-pair", new AgentSnapshot(ConnectionState.NotPaired, null, null, null,
                new HeartbeatSummary(0, 0, 0, 0, 0, new Dictionary<string, int>()), [], null, [], AgentActivity.Idle, null),
                notPaired, MainViewModel.SettingsTab);
            Check(!vm.IsPaired, "an unpaired computer shows the pairing form");
            Check(vm.PairButtonText == "_Pair", "the pair button says Pair until it runs");
            // An ENABLED primary button in the two lightest accents, for a person to look at:
            // dark ink on Amber and Cyan (UI/UX). The form filled in enables Pair.
            vm.PairServer = "https://gametracker.example.com";
            vm.PairUser = "ann";
            Check(vm.PairCommand.CanExecute(null), "a filled-in form enables Pair");
            foreach (var name in new[] { "Amber", "Cyan" })
            {
                vm.SelectedAccent = vm.AccentChoices.First(a => a.Name == name);
                Shot("7b-settings-pair-" + name.ToLowerInvariant(), new AgentSnapshot(ConnectionState.NotPaired, null, null, null,
                    new HeartbeatSummary(0, 0, 0, 0, 0, new Dictionary<string, int>()), [], null, [], AgentActivity.Idle, null),
                    notPaired, MainViewModel.SettingsTab);
            }
            vm.SelectedAccent = vm.AccentChoices.First(a => a.Name == "Violet");
            Shot("8-unpaired-on-the-web", connected with { Connection = ConnectionState.TokenRevoked, Activity = AgentActivity.Idle },
                paired, MainViewModel.OverviewTab);
            Check(vm.FixLabel == "Pair again", "a revoked token offers Pair again");

            vm.SetSelectedGames([]);
            Check(vm.OpenFolderTip.Contains("Explorer", StringComparison.Ordinal), "Open save folder says what it does for one game");

            using (var tray = new TrayIcon(() => { }, () => { }, () => { }))
            {
                foreach (var level in Enum.GetValues<Presentation.StatusLevel>()) tray.Show(level, vm.Tooltip, vm.TrayStatus);
                Check(tray.StatusLine == vm.TrayStatus, "the tray menu starts with the status line");
            }
            report.Add("tray icons built for every level");

            window.Quitting = true;
            window.Close();
            if (bindingErrors.Errors.Count > 0)
            {
                report.AddRange(bindingErrors.Errors.Select(e => "BINDING ERROR: " + e));
                File.WriteAllLines(Path.Combine(outDir.FullName, "self-test.log"), report);
                return 1;
            }
            report.Add("OK");
            File.WriteAllLines(Path.Combine(outDir.FullName, "self-test.log"), report);
            return 0;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            report.Add("FAILED: " + e);
            File.WriteAllLines(Path.Combine(outDir.FullName, "self-test.log"), report);
            return 1;
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException("Self-test check failed: " + what);
    }

    private static void Flush(System.Windows.Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static void Save(FrameworkElement element, string path)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        png.Save(file);
    }

    private static void Seed(AgentFiles files, string temp)
    {
        var settings = new AgentSettings
        {
            Server = "https://gametracker.example.com",
            Username = "ann",
            ComputerName = "ANN-DESKTOP",
            GameFolders = [@"D:\Games", @"E:\Emulation\Games"],
            CustomGames = [new CustomGame("Old School RPG", @"C:\Users\ann\Documents\OldSchoolRPG\Saves")],
            BackupSchedule = "6",
            AfterExitBackups = false,
            // AG-7: one link, so the Settings card renders a "Linked by you" row.
            GameLinks = [new GameLink("folder:CTRL Remastered", "Control Ultimate Edition")],
        };
        files.SaveSettings(settings);
        var state = new AgentState
        {
            UnmatchedSaves =
            [
                new UnmatchedSave("Grand Theft Auto V", 7_400_000, null),
                new UnmatchedSave("Red Dead Redemption 2", 18_200_000, null),
            ],
        };
        state.Games["folder:CTRL Remastered"] = new GameState { Name = "CTRL Remastered", Source = "folder" };
        files.SaveState(state);
        Directory.CreateDirectory(Path.Combine(temp, "none"));
    }

    private static List<GameView> SampleGames()
    {
        var now = DateTimeOffset.UtcNow;
        return
        [
            new("gog:1", "The Witcher 3: Wild Hunt", "gog", true, 412_000_000, now.AddDays(-9), GameStatus.Failed,
                "Ludusavi could not read some of this game's save files. Is the game running?", Path.GetTempPath()),
            new("steam:367520", "Hollow Knight", "steam", true, 1_900_000, now.AddDays(-3), GameStatus.Changed, null),
            new("steam:1145360", "Hades", "steam", true, 3_400_000, now.AddDays(-1), GameStatus.Changed, null),
            new("epic:abc", "Alan Wake 2", "epic", true, 22_000_000, null, GameStatus.NeverBackedUp, null),
            new("custom:Old School RPG", "Old School RPG", "custom", true, 140_000, null, GameStatus.NeverBackedUp, null),
            new("steam:1086940", "Baldur's Gate 3", "steam", true, 690_000_000, now.AddMinutes(-50), GameStatus.UpToDate, null),
            new("steam:413150", "Stardew Valley", "steam", true, 5_200_000, now.AddHours(-5), GameStatus.UpToDate, null),
            new("steam:1245620", "Elden Ring", "steam", true, 28_000_000, now.AddDays(-2), GameStatus.UpToDate, null),
            new("epic:def", "Fortnite", "epic", false, 0, null, GameStatus.NoSaves, null),
            new("steam:570", "Dota 2", "steam", false, 0, null, GameStatus.NoSaves, null),
            new("steam:730", "Counter-Strike 2", "steam", false, 0, null, GameStatus.NoSaves, null),
        ];
    }

    private static readonly string[] SampleLog =
    [
        "Scan: 11 games, 8 with saves.",
        "Backed up Baldur's Gate 3 (658 MB).",
        "Backup of The Witcher 3: Wild Hunt failed: Ludusavi could not read some of this game's save files. Is the game running?",
        "The web app asked for a backup of Hollow Knight.",
    ];

    private sealed class RefuseEverything : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("The self-test makes no network requests.");
    }

    private sealed class NoView(Application app) : IViewServices
    {
        public string? Applied { get; private set; }
        public string? PickFolder(string title) => null;
        public bool Confirm(string title, string message) => false;
        public int? PickOne(string title, string prompt, System.Collections.Generic.IReadOnlyList<string> choices, string okLabel,
            bool preselectFirst = true, string? listName = null) => null;
        public void ApplyAccent(string accent)
        {
            Applied = accent;
            Theme.ApplyAccent(app, accent);
        }
        public void OpenFolder(string folder) { }   // never opens Explorer on the runner
        public Uri? Opened { get; private set; }
        public void OpenUrl(Uri url) => Opened = url;   // never starts a browser on the runner
    }

    private sealed class BindingErrorListener : TraceListener
    {
        public List<string> Errors { get; } = [];
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (message is not null) Errors.Add(message);
        }
    }
}
