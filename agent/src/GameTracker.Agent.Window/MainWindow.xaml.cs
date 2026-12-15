using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace GameTracker.Agent.Window;

internal sealed partial class MainWindow : System.Windows.Window
{
    private readonly MainViewModel _vm;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Icon = TrayIcons.WindowImage();
        vm.FocusPairRequested += () => Dispatcher.BeginInvoke(() => ServerBox.Focus(), System.Windows.Threading.DispatcherPriority.Input);
        vm.PairPasswordClearRequested += () => PasswordBox.Clear();
    }

    /// <summary>True only when the application is quitting; otherwise closing hides to the tray.</summary>
    public bool Quitting { get; set; }

    /// <summary>Raised the first time closing hides the window, so the tray can say where it went.</summary>
    public event System.Action? HiddenToTray;

    private bool _toldAboutTray;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (Quitting) return;
        e.Cancel = true;
        Hide();
        // A password typed for a pairing that failed is not kept while nobody is looking.
        PasswordBox.Clear();
        if (_toldAboutTray) return;
        _toldAboutTray = true;
        HiddenToTray?.Invoke();
    }

    private void PasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (_vm.PairCommand.CanExecute(PasswordBox)) _vm.PairCommand.Execute(PasswordBox);
        e.Handled = true;
    }

    /// <summary>Brings the window back from the tray (or another launch), in front.</summary>
    public void Reveal()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        // Activate alone does not always win the foreground from another process.
        Topmost = true;
        Topmost = false;
        Focus();
    }
}
