using System;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using GameTracker.Agent.Api;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Presentation;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent.Window;

internal sealed partial class App : Application, IDisposable
{
    private AgentLock? _lock;
    private EventWaitHandle? _showSignal;
    private RegisteredWaitHandle? _showWait;
    private HttpClient? _http;
    private AgentService? _service;
    private AgentRuntime? _runtime;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private string? _accent;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Theme.Load(this, null);
        var args = HostArgs.Parse(e.Args);
        if (args.SelfTest is not null)
        {
            Shutdown(SelfTest.Run(this, new System.IO.DirectoryInfo(args.SelfTest)));
            return;
        }
        if (args.Uninstall)
        {
            Shutdown(Uninstall(args));
            return;
        }

        var files = new AgentFiles(args.DataDir ?? AgentFiles.DefaultRoot());
        var signalName = ShowSignalName(files.Root);
        _lock = AgentLock.TryAcquire(files);
        if (_lock is null)
        {
            // Another agent has this folder. If it is this window, bring it forward;
            // otherwise (gt-agent) say why nothing opened.
            if (!SignalOtherWindow(signalName))
            {
                MessageBox.Show(AgentLock.InUse, "GameTracker Agent", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            Shutdown(0);
            return;
        }
        _accent = SafeAccent(files);
        if (_accent is not null) Theme.ApplyAccent(this, _accent);
        // Windows' high contrast turned on or off, or its colours changed: re-colour at once.
        SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        _http = AgentHttp.Create();
        var log = new ActivityLog();
        // agent.log in the data folder: the Activity tab, kept across restarts (bounded).
        var toFile = AgentHost.FileLogSink(files);
        log.Added += entry => toFile(entry.Text);
        LudusaviRunner ludusavi;
        try
        {
            ludusavi = AgentHost.Ludusavi(files, _http, args.Ludusavi, args.Unpinned, log.Add);
        }
        catch (LudusaviException ex)
        {
            MessageBox.Show(ex.Message, "GameTracker Agent", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        _service = AgentHost.Service(files, ludusavi, log.Add);
        _runtime = new AgentRuntime(files, AgentHost.TokenStore(files), _http, _service, log);
        var autostart = new RunKeyAutostart(AgentHost.StartupCommand(Environment.ProcessPath, args.DataDir is null ? null : files.Root));
        var vm = new MainViewModel(_runtime, files, Dispatcher, new ViewServices(() => _window, a => { _accent = a; Theme.ApplyAccent(this, a); }), autostart);
        _window = new MainWindow(vm);
        _tray = new TrayIcon(Reveal, () => vm.ScanCommand.Execute(null), Quit);
        vm.Rendered += () => _tray.Show(vm.Level, vm.Tooltip, vm.TrayStatus);
        _tray.Show(vm.Level, vm.Tooltip, vm.TrayStatus);
        _tray.Visible = true;
        // A restore the web app asked for is news on this PC even with the window closed (AG-5).
        _service.Notice += (title, text) => Dispatcher.BeginInvoke(() => _tray?.Balloon(title, text));
        // Once per computer, not once per start: it is a hint, not news.
        _window.HiddenToTray += () =>
        {
            bool first;
            try
            {
                first = AgentSetup.MarkTrayHintShown(files);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
            {
                first = false;
            }
            if (first) _tray.Balloon(StatusText.TrayHintTitle, StatusText.TrayHintText);
        };

        try
        {
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, signalName);
            _showWait = ThreadPool.RegisterWaitForSingleObject(_showSignal, (_, _) => Dispatcher.BeginInvoke(Reveal), null, Timeout.Infinite, false);
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
        {
            // Another program took the name (CISO, AG-3 part 2). The lock still keeps one
            // agent per folder; only "a second launch brings this window forward" is lost.
            log.Add("Another program is using this agent's window signal; opening it a second time will not bring it forward.");
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            // A defect in the window must not take the backups down with it: say what broke.
            log.Add($"The window hit an error: {ex.Exception.GetBaseException().Message}");
            ex.Handled = true;
        };

        _runtime.Start();
        var paired = _runtime.Pairing().Paired;
        if (!args.Minimized || !paired)
        {
            // An unpaired agent starts with its pairing form, even at sign-in: it cannot do
            // anything until it is paired.
            if (!paired) vm.SelectedTab = MainViewModel.SettingsTab;
            _window.Show();
        }
    }

    private void Reveal() => _window?.Reveal();

    /// <summary>Windows' "Uninstall" (AG-6 part 2). Refuses while the agent runs (it holds its
    /// data folder); removes the program folder, the shortcut, start-with-Windows and the
    /// uninstall entry; the data folder (pairing, settings, logs) only when asked. Exit 0 done,
    /// 1 failed, 11 the agent is running, 13 cancelled.</summary>
    private static int Uninstall(HostArgs args)
    {
        const string title = "Uninstall GameTracker Agent";
        var quiet = args.Quiet;
        if (!quiet && MessageBox.Show(StatusText.UninstallConfirm, title, MessageBoxButton.OKCancel, MessageBoxImage.Question,
                MessageBoxResult.Cancel) != MessageBoxResult.OK)
        {
            return 13;
        }
        var removeData = args.RemoveData || (!quiet && MessageBox.Show(StatusText.UninstallDataQuestion, title, MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);
        var dataRoot = args.DataDir ?? AgentFiles.DefaultRoot();
        try
        {
            var outcome = GameTracker.Agent.Install.Installer.Uninstall(GameTracker.Agent.Install.InstallLayout.Default(),
                new GameTracker.Agent.Install.WindowsInstallSystem(dataRoot), removeData ? dataRoot : null);
            if (outcome == GameTracker.Agent.Install.UninstallOutcome.AgentRunning)
            {
                if (!quiet) MessageBox.Show(StatusText.UninstallRunning, title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return 11;
            }
            if (!quiet) MessageBox.Show(StatusText.UninstallDone, title, MessageBoxButton.OK, MessageBoxImage.Information);
            return 0;
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException
            or System.Runtime.InteropServices.COMException)
        {
            if (!quiet) MessageBox.Show(StatusText.UninstallFailed(e.Message), title, MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    /// <summary>The window's lock was taken a moment before its show signal exists: a second
    /// launch in that gap retries briefly rather than read "another agent is running"
    /// (Architect, AG-3 part 2). False when no window answers: a gt-agent holds the folder.</summary>
    private static bool SignalOtherWindow(string signalName)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (EventWaitHandle.TryOpenExisting(signalName, out var other))
            {
                other.Set();
                other.Dispose();
                return true;
            }
            Thread.Sleep(100);
        }
        return false;
    }

    private static string? SafeAccent(AgentFiles files)
    {
        try
        {
            return files.LoadSettings().Accent;
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
        {
            return null;
        }
    }

    private void OnSystemParameterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast)) Dispatcher.BeginInvoke(() => Theme.Reload(this, _accent));
    }

    private void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        // High-contrast colours are system colours: a new scheme arrives as Color/General.
        if (e.Category is Microsoft.Win32.UserPreferenceCategory.Color or Microsoft.Win32.UserPreferenceCategory.General
            or Microsoft.Win32.UserPreferenceCategory.Accessibility)
        {
            Dispatcher.BeginInvoke(() => Theme.Reload(this, _accent));
        }
    }

    private async void Quit()
    {
        // An upload under way is lost by quitting: ask first (StatusText.QuitWarning).
        var warning = _service is null ? null : StatusText.QuitWarning(_service.Snapshot().Activity);
        if (warning is not null && MessageBox.Show(warning, "Quit GameTracker Agent?", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }
        _tray!.Visible = false;
        if (_window is not null)
        {
            _window.Quitting = true;
            _window.Close();
        }
        if (_runtime is not null) await _runtime.DisposeAsync().ConfigureAwait(true);
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Dispose();
        base.OnExit(e);
    }

    /// <summary>Called from OnExit: an Application ends exactly once, when it exits.</summary>
    public void Dispose()
    {
        SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _showWait?.Unregister(null);
        _showSignal?.Dispose();
        _tray?.Dispose();
        _service?.Dispose();
        _http?.Dispose();
        _lock?.Dispose();
    }

    /// <summary>One name per data folder and Windows session, so a second launch finds the
    /// first window of the same agent and no other.</summary>
    internal static string ShowSignalName(string root)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant()));
        return @"Local\GameTrackerAgent.Show." + Convert.ToHexString(hash.AsSpan(0, 8));
    }

    private sealed class ViewServices(Func<System.Windows.Window?> owner, Action<string> applyAccent) : IViewServices
    {
        public void ApplyAccent(string accent) => applyAccent(accent);

        /// <summary>Explorer, through the shell, on a folder AgentSetup.SaveFolderToOpen
        /// checked: a local, existing directory. A folder is opened, never a file run.</summary>
        public void OpenFolder(string folder)
        {
            // Checked again here, not only where the path was chosen: this is the line that
            // hands a path to the shell (CISO N3).
            if (AgentSetup.SaveFolderToOpen(folder) is not { } checkedFolder) return;
            folder = checkedFolder;
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = folder.EndsWith(System.IO.Path.DirectorySeparatorChar) ? folder : folder + System.IO.Path.DirectorySeparatorChar,
                UseShellExecute = true,
                Verb = "open",
            });
        }

        /// <summary>The browser, at the paired server's installer (AG-6 part 2). http(s) only:
        /// the shell runs whatever a URI names, and this one is only ever a web page.</summary>
        public void OpenUrl(Uri url)
        {
            if (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp) return;
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url.AbsoluteUri,
                UseShellExecute = true,
            });
        }

        public string? PickFolder(string title)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title, Multiselect = false };
            return dialog.ShowDialog(owner()) == true ? dialog.FolderName : null;
        }

        public bool Confirm(string title, string message) =>
            MessageBox.Show(owner()!, message, title, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)
                == MessageBoxResult.OK;

        /// <summary>A small modal list: the prompt, the choices, OK and Cancel. Built in code
        /// (no bindings) and styled by the application's implicit styles.</summary>
        public int? PickOne(string title, string prompt, System.Collections.Generic.IReadOnlyList<string> choices, string okLabel,
            bool preselectFirst = true, string? listName = null)
        {
            var list = new System.Windows.Controls.ListBox { MinHeight = 160, MaxHeight = 320, Margin = new Thickness(0, 8, 0, 12) };
            System.Windows.Automation.AutomationProperties.SetName(list, listName ?? prompt);
            foreach (var c in choices) list.Items.Add(c);
            list.SelectedIndex = preselectFirst ? 0 : -1;
            var ok = new System.Windows.Controls.Button { Content = okLabel, IsDefault = true, Margin = new Thickness(0, 0, 10, 0), MinWidth = 96 };
            // Nothing chosen: OK waits for a pick, so Enter on opening cannot choose for the person.
            ok.IsEnabled = list.SelectedIndex >= 0;
            list.SelectionChanged += (_, _) => ok.IsEnabled = list.SelectedIndex >= 0;
            if (TryFindResource("PrimaryButton") is Style primary) ok.Style = primary;
            var cancel = new System.Windows.Controls.Button { Content = "Cancel", IsCancel = true, MinWidth = 96 };
            var buttons = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new System.Windows.Controls.TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(list);
            panel.Children.Add(buttons);
            var dialog = new System.Windows.Window
            {
                Title = title, Content = panel, Owner = owner(), Width = 520, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            };
            if (TryFindResource("Surface0") is System.Windows.Media.Brush bg) dialog.Background = bg;
            ok.Click += (_, _) => dialog.DialogResult = list.SelectedIndex >= 0;
            list.MouseDoubleClick += (_, _) => { if (list.SelectedIndex >= 0) dialog.DialogResult = true; };
            dialog.Loaded += (_, _) => list.Focus();
            return dialog.ShowDialog() == true ? list.SelectedIndex : null;
        }

        private static object? TryFindResource(string key) => Application.Current?.TryFindResource(key);
    }
}
