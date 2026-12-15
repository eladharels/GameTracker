using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using GameTracker.Agent.Presentation;

namespace GameTracker.Agent.Window;

/// <summary>
/// The notification-area icon: its colour AND shape are the top bar's state, its tooltip the
/// state in words, and its menu starts with that state (a line that does nothing when
/// clicked), then opens the window, scans, or quits.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly Dictionary<StatusLevel, Icon> _icons = TrayIcons.TrayIconsByLevel();
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _status = new("GameTracker Agent") { Enabled = false };

    public TrayIcon(Action open, Action scan, Action quit)
    {
        _menu.Items.Add(_status);
        _menu.Items.Add(new ToolStripSeparator());
        var openItem = new ToolStripMenuItem("Open GameTracker Agent", null, (_, _) => open()) { Font = new Font(SystemFonts.MenuFont ?? Control.DefaultFont, FontStyle.Bold) };
        _menu.Items.Add(openItem);
        _menu.Items.Add(new ToolStripMenuItem("Scan now", null, (_, _) => scan()));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("Quit", null, (_, _) => quit()));
        _icon = new NotifyIcon
        {
            Icon = _icons[StatusLevel.Attention],
            Text = "GameTracker Agent",
            ContextMenuStrip = _menu,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) open(); };
    }

    public bool Visible
    {
        get => _icon.Visible;
        set => _icon.Visible = value;
    }

    public string StatusLine => _status.Text ?? "";

    public void Show(StatusLevel level, string tooltip, string statusLine)
    {
        _icon.Icon = _icons[level];
        _status.Text = statusLine;
        // NotifyIcon.Text throws past 127 characters; StatusText.Tooltip already bounds it.
        _icon.Text = tooltip.Length <= 127 ? tooltip : tooltip[..127];
    }

    public void Balloon(string title, string text) => _icon.ShowBalloonTip(5000, title, text, ToolTipIcon.None);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        foreach (var i in _icons.Values) i.Dispose();
    }
}
