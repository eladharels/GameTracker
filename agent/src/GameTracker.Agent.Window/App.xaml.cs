using System;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using GameTracker.Agent.Api;
using GameTracker.Agent.Ludusavi;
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

    /// <summary>Colours first (dark, or the system's high-contrast ones), then the templates
    /// that use them.</summary>
    internal static void LoadTheme(Application app)
    {
        var colors = SystemParameters.HighContrast ? "Themes/Colors.HighContrast.xaml" : "Themes/Colors.Dark.xaml";
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(colors, UriKind.Relative) });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("Themes/Controls.xaml", UriKind.Relative) });
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        LoadTheme(this);
        var args = HostArgs.Parse(e.Args);
        if (args.SelfTest is not null)
        {
            Shutdown(SelfTest.Run(this, new System.IO.DirectoryInfo(args.SelfTest)));
            return;
        }

        var files = new AgentFiles(args.DataDir ?? AgentFiles.DefaultRoot());
        var signalName = ShowSignalName(files.Root);
        _lock = AgentLock.TryAcquire(files);
        if (_lock is null)
        {
            // Another agent has this folder. If it is this window, bring it forward;
            // otherwise (gt-agent) say why nothing opened.
            if (EventWaitHandle.TryOpenExisting(signalName, out var other))
            {
                other.Set();
                other.Dispose();
            }
            else
            {
                MessageBox.Show(AgentLock.InUse, "GameTracker Agent", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            Shutdown(0);
            return;
        }

        LudusaviRunner ludusavi;
        try
        {
            ludusavi = AgentHost.Ludusavi(files, args.Ludusavi, args.Unpinned);
        }
        catch (LudusaviException ex)
        {
            MessageBox.Show(ex.Message, "GameTracker Agent", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        var log = new ActivityLog();
        _http = AgentHttp.Create();
        _service = AgentHost.Service(files, ludusavi, log.Add);
        _runtime = new AgentRuntime(files, AgentHost.TokenStore(files), _http, _service, log);
        var autostart = new RunKeyAutostart(AgentHost.StartupCommand(Environment.ProcessPath, args.DataDir is null ? null : files.Root));
        var vm = new MainViewModel(_runtime, files, Dispatcher, new ViewServices(() => _window), autostart);
        _window = new MainWindow(vm);
        _tray = new TrayIcon(Reveal, () => vm.ScanCommand.Execute(null), Quit);
        vm.Rendered += () => _tray.Show(vm.Level, vm.Tooltip);
        _tray.Show(vm.Level, vm.Tooltip);
        _tray.Visible = true;
        _window.HiddenToTray += () => _tray.Balloon("GameTracker Agent is still running",
            "It keeps backing up in the background. Open it again from this icon, or quit it from the icon's menu.");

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

    private async void Quit()
    {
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

    private sealed class ViewServices(Func<System.Windows.Window?> owner) : IViewServices
    {
        public string? PickFolder(string title)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title, Multiselect = false };
            return dialog.ShowDialog(owner()) == true ? dialog.FolderName : null;
        }

        public bool Confirm(string title, string message) =>
            MessageBox.Show(owner()!, message, title, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)
                == MessageBoxResult.OK;
    }
}
