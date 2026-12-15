using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using GameTracker.Agent.Presentation;

namespace GameTracker.Agent.Window;

/// <summary>
/// The notification-area icon: its colour AND shape are the top bar's state, its tooltip the
/// state in words, and its menu starts with that state (ENABLED, so a screen reader does not
/// skip it as unavailable; choosing it opens the window, where the state is explained), then
/// opens the window, scans, or quits. Each item has a mnemonic. The icons are drawn again when
/// the display settings change, so a new scaling picks a sharp size.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private Dictionary<StatusLevel, Icon> _icons = TrayIcons.TrayIconsByLevel();
    private StatusLevel _level = StatusLevel.Attention;
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _status;
    private string _statusLine = "GameTracker Agent";

    public TrayIcon(Action open, Action scan, Action quit)
    {
        _status = new ToolStripMenuItem(_statusLine, null, (_, _) => open());
        _menu.Items.Add(_status);
        _menu.Items.Add(new ToolStripSeparator());
        var openItem = new ToolStripMenuItem("&Open GameTracker Agent", null, (_, _) => open()) { Font = new Font(SystemFonts.MenuFont ?? Control.DefaultFont, FontStyle.Bold) };
        _menu.Items.Add(openItem);
        _menu.Items.Add(new ToolStripMenuItem("&Scan now", null, (_, _) => scan()));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("&Quit", null, (_, _) => quit()));
        _icon = new NotifyIcon
        {
            Icon = _icons[StatusLevel.Attention],
            Text = "GameTracker Agent",
            ContextMenuStrip = _menu,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) open(); };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
    }

    // A new scaling (or a monitor change) changes the size the notification area wants.
    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        if (_menu.InvokeRequired)
        {
            _menu.BeginInvoke(() => OnDisplayChanged(sender, e));
            return;
        }
        var old = _icons;
        _icons = TrayIcons.TrayIconsByLevel();
        _icon.Icon = _icons[_level];
        foreach (var i in old.Values) i.Dispose();
    }

    public bool Visible
    {
        get => _icon.Visible;
        set => _icon.Visible = value;
    }

    /// <summary>The status line as given (the menu shows it with any "&" doubled, so a name
    /// cannot become a mnemonic).</summary>
    public string StatusLine => _statusLine;

    public void Show(StatusLevel level, string tooltip, string statusLine)
    {
        _level = level;
        _icon.Icon = _icons[level];
        _statusLine = statusLine;
        _status.Text = statusLine.Replace("&", "&&", StringComparison.Ordinal);
        // NotifyIcon.Text throws past 127 characters; StatusText.Tooltip already bounds it.
        _icon.Text = tooltip.Length <= 127 ? tooltip : tooltip[..127];
    }

    public void Balloon(string title, string text) => _icon.ShowBalloonTip(5000, title, text, ToolTipIcon.None);

    public void Dispose()
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        foreach (var i in _icons.Values) i.Dispose();
    }
}
