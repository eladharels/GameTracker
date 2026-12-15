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
            var vm = new MainViewModel(runtime, files, app.Dispatcher, new NoView(), new NoAutostart());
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
                games, now.AddHours(-2), [], new AgentActivity(ActivityKind.BackingUp, "Hollow Knight", 0.62), "0.31.0");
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
            Shot("2-games", connected with { Activity = AgentActivity.Idle }, paired, MainViewModel.GamesTab,
                () => vm.SelectedGame = vm.Games.First(g => g.StatusKey == nameof(GameStatus.Failed)));
            Check(window.GamesList.Items.Count == games.Count, "every game is listed");
            // The 30 s tick re-renders the same list: the selected row must survive it.
            var selected = vm.SelectedGame;
            vm.Render(connected with { Activity = AgentActivity.Idle }, paired);
            Check(selected is not null && ReferenceEquals(vm.SelectedGame, selected) && ReferenceEquals(window.GamesList.SelectedItem, selected),
                "a re-render keeps the selected game");
            Shot("3-activity", connected with { Activity = AgentActivity.Idle }, paired, MainViewModel.ActivityTab);
            Shot("4-settings-paired", connected with { Activity = AgentActivity.Idle }, paired, MainViewModel.SettingsTab);
            Shot("5-overview-unreachable", connected with
            {
                Connection = ConnectionState.CannotReachServer,
                LastHeartbeatAt = now.AddMinutes(-12),
                LastError = "No such host is known. (gametracker.example.com:443)",
                Activity = AgentActivity.Idle,
                LastScanProblems = [@"Could not read D:\SteamLibrary\steamapps\libraryfolders.vdf: access denied."],
            }, paired, MainViewModel.OverviewTab);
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
            Shot("8-unpaired-on-the-web", connected with { Connection = ConnectionState.TokenRevoked, Activity = AgentActivity.Idle },
                paired, MainViewModel.OverviewTab);
            Check(vm.FixLabel == "Pair again", "a revoked token offers Pair again");

            using (var tray = new TrayIcon(() => { }, () => { }, () => { }))
            {
                foreach (var level in Enum.GetValues<Presentation.StatusLevel>()) tray.Show(level, vm.Tooltip);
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
        };
        files.SaveSettings(settings);
        Directory.CreateDirectory(Path.Combine(temp, "none"));
    }

    private static List<GameView> SampleGames()
    {
        var now = DateTimeOffset.UtcNow;
        return
        [
            new("gog:1", "The Witcher 3: Wild Hunt", "gog", true, 412_000_000, now.AddDays(-9), GameStatus.Failed,
                "Ludusavi could not read some of this game's save files. Is the game running?"),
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

    private sealed class NoView : IViewServices
    {
        public string? PickFolder(string title) => null;
        public bool Confirm(string title, string message) => false;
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
