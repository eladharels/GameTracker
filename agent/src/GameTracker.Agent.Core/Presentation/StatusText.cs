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
