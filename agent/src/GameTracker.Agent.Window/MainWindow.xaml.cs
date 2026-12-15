using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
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
        // The first empty field: with the server and account already known (unpaired on the
        // web), that is the password.
        vm.FocusPairRequested += () => Dispatcher.BeginInvoke(() =>
        {
            Control first = ServerBox.Text.Length == 0 ? ServerBox : UserBox.Text.Length == 0 ? UserBox : PasswordBox;
            first.Focus();
        }, System.Windows.Threading.DispatcherPriority.Input);
        vm.PairPasswordClearRequested += () => PasswordBox.Clear();
        // A rebuilt list keeps every row that was selected, not only the first.
        vm.GamesRebuilt += rows =>
        {
            _restoring = true;
            try
            {
                foreach (var r in rows) if (!GamesList.SelectedItems.Contains(r)) GamesList.SelectedItems.Add(r);
            }
            finally
            {
                _restoring = false;
            }
            _vm.SetSelectedGames(GamesList.SelectedItems.OfType<GameRow>());
        };
        AnnounceLiveRegions();
    }

    // WPF never raises LiveRegionChanged by itself: without this, a screen reader is told
    // nothing when the connection changes or a pairing fails (UI/UX, AG-3 part 2).
    private void AnnounceLiveRegions()
    {
        var text = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
        foreach (var block in Descendants(this).OfType<TextBlock>()
                     .Where(b => AutomationProperties.GetLiveSetting(b) != AutomationLiveSetting.Off))
        {
            string? last = null;
            text.AddValueChanged(block, (_, _) =>
            {
                // Nothing to say when an error clears. And "Backing up X… 61%, 62%, …" is one
                // announcement, not one per percent: compare the text without its digits.
                var now = new string(block.Text.Where(ch => !char.IsDigit(ch)).ToArray());
                if (block.Text.Length == 0 || now == last) { last = block.Text.Length == 0 ? null : now; return; }
                last = now;
                if (!AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)) return;
                var peer = UIElementAutomationPeer.FromElement(block) ?? UIElementAutomationPeer.CreatePeerForElement(block);
                peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            });
        }
    }

    // The LOGICAL tree: a tab's content exists there before the tab is first shown.
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var d in Descendants(child)) yield return d;
        }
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

    private bool _restoring;

    // A ListView's SelectedItems cannot be bound: the view reports them.
    private void GamesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_restoring) return;
        _vm.SetSelectedGames(GamesList.SelectedItems.OfType<GameRow>());
    }

    // Enter in any field of the pairing form pairs.
    private void PairField_KeyDown(object sender, KeyEventArgs e)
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
