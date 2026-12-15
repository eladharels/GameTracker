using System.Globalization;

namespace GameTracker.Agent.Presentation;

/// <summary>The tray icon's colour.</summary>
public enum StatusLevel
{
    Good,
    Attention,
    Problem,
}

/// <summary>What the top bar's button does for the current state.</summary>
public enum FixAction
{
    None,
    Pair,
    Retry,
}

/// <summary>The tray badge's SHAPE: each level differs by shape as well as colour, so the
/// state reads without colour vision (UI/UX, AG-3 part 2).</summary>
public enum BadgeShape
{
    /// <summary>A round dot: all is well.</summary>
    Dot,
    /// <summary>A triangle: look when you can.</summary>
    Triangle,
    /// <summary>A square with a cross: something is broken.</summary>
    Cross,
}

public sealed record ConnectionView(string Title, string Detail, StatusLevel Level, FixAction Fix, string? FixLabel);

/// <summary>
/// The words and colours the window and tray show. Plain functions of a snapshot, so they
/// are tested without a window, and the tray and the top bar cannot describe one state two
/// ways.
/// </summary>
public static class StatusText
{
    public static ConnectionView Connection(AgentSnapshot s, PairingInfo pairing)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(pairing);
        var server = pairing.Server is null ? "the server" : HostOf(pairing.Server);
        return s.Connection switch
        {
            ConnectionState.NotPaired => new("Not paired",
                "Pair this computer with your GameTracker account to back up its saves.",
                StatusLevel.Problem, FixAction.Pair, "Pair this computer"),
            ConnectionState.Connecting => new("Connecting…", $"Reaching {server}.", StatusLevel.Attention, FixAction.None, null),
            ConnectionState.Connected => s.Summary.Failed > 0
                ? new("Connected", $"{Count(s.Summary.Failed, "game")} failed to back up last time.", StatusLevel.Attention, FixAction.None, null)
                : new("Connected", $"Connected to {server}.", StatusLevel.Good, FixAction.None, null),
            ConnectionState.CannotReachServer => new("Can't reach the server",
                s.LastError ?? $"{server} did not answer.", StatusLevel.Attention, FixAction.Retry, "Try again"),
            ConnectionState.TokenRevoked => new("Unpaired",
                "This computer was unpaired on the web app, or its token was revoked. Pair it again to continue.",
                StatusLevel.Problem, FixAction.Pair, "Pair again"),
            _ => new("Unknown", "", StatusLevel.Problem, FixAction.None, null),
        };
    }

    public static string Activity(AgentActivity a)
    {
        ArgumentNullException.ThrowIfNull(a);
        return a.Kind switch
        {
            ActivityKind.Scanning => "Scanning for games and saves…",
            ActivityKind.BackingUp when a.Progress is { } p => $"Backing up {a.GameName}… {Percent(p)}",
            ActivityKind.BackingUp => $"Backing up {a.GameName}…",
            _ => "Idle",
        };
    }

    /// <summary>The activity, and while idle under a running loop, when the next scan is due.</summary>
    public static string Activity(AgentActivity a, DateTimeOffset? nextScanAt, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(a);
        if (a.Kind != ActivityKind.Idle || nextScanAt is not { } next) return Activity(a);
        var d = next - now;
        var when = d < TimeSpan.FromMinutes(1) ? "in a moment"
            : d < TimeSpan.FromMinutes(90) ? $"in {Math.Max(1, (int)Math.Round(d.TotalMinutes))} min"
            : $"in {(int)Math.Round(d.TotalHours)} h";
        return $"Idle · next scan {when}";
    }

    public static BadgeShape Badge(StatusLevel level) => level switch
    {
        StatusLevel.Good => BadgeShape.Dot,
        StatusLevel.Attention => BadgeShape.Triangle,
        _ => BadgeShape.Cross,
    };

    /// <summary>The first line of the tray menu: the state, and what is happening.</summary>
    public static string TrayStatusLine(AgentSnapshot s, PairingInfo pairing)
    {
        ArgumentNullException.ThrowIfNull(s);
        var line = Connection(s, pairing).Title;
        if (s.Activity.Kind != ActivityKind.Idle) line += " · " + Activity(s.Activity);
        return line.Length <= 80 ? line : line[..79] + "…";
    }

    /// <summary>What Quit asks first, or null when quitting loses nothing. Only an upload is
    /// worth a question: a scan is simply run again.</summary>
    public static string? QuitWarning(AgentActivity a)
    {
        ArgumentNullException.ThrowIfNull(a);
        return a.Kind == ActivityKind.BackingUp
            ? $"{a.GameName} is being backed up right now. Quitting stops it, and the backup starts over the next time.\n\nQuit anyway?"
            : null;
    }

    public const string TrayHintTitle = "GameTracker Agent is still running";
    public const string TrayHintText =
        "It keeps backing up in the background. Open it again from this icon, or quit it from the icon's menu.";

    public static string PairButton(bool pairing) => pairing ? "Pairing…" : "Pair";

    /// <summary>A game worth backing up now: it has saves and is not up to date.</summary>
    public static bool NeedsBackup(GameView g)
    {
        ArgumentNullException.ThrowIfNull(g);
        return g.HasSaves && g.Status is GameStatus.Changed or GameStatus.NeverBackedUp or GameStatus.Failed;
    }

    /// <summary>One sentence for a backup of several games.</summary>
    public static string BackupSummary(int uploaded, int unchanged, int noSaves, int failed)
    {
        var parts = new List<string>();
        if (uploaded > 0) parts.Add($"{Count(uploaded, "game")} backed up");
        if (unchanged > 0) parts.Add($"{unchanged} unchanged");
        if (noSaves > 0) parts.Add($"{noSaves} without saves");
        if (failed > 0) parts.Add($"{failed} failed (the Games list shows why)");
        return parts.Count == 0 ? "Nothing was backed up." : string.Join(", ", parts) + ".";
    }

    /// <summary>The tray tooltip. Windows cuts a NotifyIcon's text at 127 characters.</summary>
    public static string Tooltip(AgentSnapshot s, PairingInfo pairing)
    {
        ArgumentNullException.ThrowIfNull(s);
        var c = Connection(s, pairing);
        var text = $"GameTracker Agent: {c.Title}";
        if (s.Activity.Kind != ActivityKind.Idle) text += $"\n{Activity(s.Activity)}";
        // An amber or red icon says why, not only that something is wrong.
        else if (c.Level != StatusLevel.Good && c.Detail.Length > 0) text += $"\n{c.Detail}";
        else if (s.Connection == ConnectionState.Connected)
            text += $"\n{Count(s.Summary.Discovered, "game")}, {s.Summary.WithSaves} with saves";
        return text.Length <= 127 ? text : text[..126] + "…";
    }

    public static string Status(GameStatus status) => status switch
    {
        GameStatus.Failed => "Failed",
        GameStatus.Changed => "Changed",
        GameStatus.NeverBackedUp => "Never backed up",
        GameStatus.UpToDate => "Up to date",
        GameStatus.NoSaves => "No saves found",
        _ => status.ToString(),
    };

    public static string Source(string source) => source switch
    {
        "steam" => "Steam",
        "epic" => "Epic",
        "gog" => "GOG",
        "ubisoft" => "Ubisoft",
        "ea" => "EA",
        "folder" => "Folder",
        "custom" => "Custom",
        _ => source,
    };

    /// <summary>"just now", "5 min ago", "3 h ago", "yesterday", or the date.</summary>
    public static string Ago(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is not { } t) return "never";
        var d = now - t;
        if (d < TimeSpan.FromSeconds(45)) return "just now";
        if (d < TimeSpan.FromMinutes(90)) return $"{Math.Max(1, (int)Math.Round(d.TotalMinutes))} min ago";
        if (d < TimeSpan.FromHours(24)) return $"{(int)Math.Round(d.TotalHours)} h ago";
        if (d < TimeSpan.FromHours(48)) return "yesterday";
        return t.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture);
    }

    public static string Latency(TimeSpan? latency) =>
        latency is { } l ? $"{Math.Max(1, (int)Math.Round(l.TotalMilliseconds))} ms" : "–";

    public static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    private static string Percent(double p) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp(p, 0, 1) * 100:0}%");

    private static string HostOf(string server) =>
        Uri.TryCreate(server, UriKind.Absolute, out var u) ? u.Authority : server;
}
