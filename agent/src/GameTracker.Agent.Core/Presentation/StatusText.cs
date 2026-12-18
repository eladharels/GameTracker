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
            ActivityKind.Restoring => $"Restoring {a.GameName}…",
            _ => "Idle",
        };
    }

    /// <summary>The activity, and while idle under a running loop, when the next scan is due.</summary>
    public static string Activity(AgentActivity a, DateTimeOffset? nextScanAt, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(a);
        if (a.Kind != ActivityKind.Idle || nextScanAt is not { } next) return Activity(a);
        return $"Idle · next scan {Until(next, now)}";
    }

    /// <summary>
    /// "in a moment", "in 12 min", "in 5 h": the ONE wording of a time still to come, used
    /// for the next scan and the next scheduled backup alike, so the window never says
    /// "soon" in one place and "in a moment" in another for the same distance.
    /// </summary>
    public static string Until(DateTimeOffset next, DateTimeOffset now)
    {
        var d = next - now;
        if (d < TimeSpan.FromMinutes(1)) return "in a moment";
        if (d < TimeSpan.FromMinutes(90))
            return $"in {Math.Max(1, (long)Math.Round(d.TotalMinutes, MidpointRounding.AwayFromZero))} min";
        return $"in {Math.Max(2, (long)Math.Round(d.TotalHours, MidpointRounding.AwayFromZero))} h";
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
        return a.Kind switch
        {
            ActivityKind.BackingUp =>
                $"{a.GameName} is being backed up right now. Quitting stops it, and the backup starts over the next time.\n\nQuit anyway?",
            ActivityKind.Restoring =>
                $"{a.GameName} is being restored right now. Quitting may leave its saves half replaced; the saves from before the restore are on the server.\n\nQuit anyway?",
            _ => null,
        };
    }

    /// <summary>One game in the "which game are these saves from?" list (AG-7). Games without
    /// saves say so, because they are the ones a link is for; one that has saves says what
    /// linking does to it.</summary>
    public static string LinkGameChoice(string name, string source, bool hasSaves) =>
        $"{name} · {Source(source)}" + (hasSaves ? " · already has its own saves; linking backs up these instead" : " · no saves found");

    /// <summary>One entry in Settings' "Saves found but not matched" list (AG-7).</summary>
    public static string UnmatchedSave(string title, long bytes) => $"{title} · {AgentService.FormatBytes(bytes)}";

    /// <summary>Under an empty "Saves found but not matched" list (AG-7).</summary>
    public static string UnmatchedEmpty(bool scanned) => scanned
        ? "None: every save the last scan found belongs to a game here."
        : "Scan first to see saves that no game matched.";

    /// <summary>One entry in Settings' "Linked by you" list (AG-7); the game may be gone.
    /// Words, not arrows: a screen reader says "left arrow".</summary>
    public static string GameLink(string? gameName, string title) =>
        gameName is null ? $"Saves of {title}, linked to a game that is not installed now" : $"{gameName} uses the saves of {title}";

    /// <summary>One backup in the window's restore list: when, how big, from which
    /// computer, and why it was made.</summary>
    public static string BackupChoice(Api.SaveBackup b, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(b);
        var why = b.Trigger switch
        {
            Api.SaveTriggers.BeforeRestore => " · saved before a restore",
            Api.SaveTriggers.Scheduled => " · scheduled",
            Api.SaveTriggers.AfterExit => " · after playing",
            _ => "",
        };
        return $"{b.CreatedAt.ToLocalTime():g} ({Ago(b.CreatedAt, now)}) · {AgentService.FormatBytes(b.SizeBytes)}"
            + (b.AgentName is null ? "" : $" · from {b.AgentName}") + why;
    }

    /// <summary>The "are you sure?" of a restore started here: the same effects the web
    /// app's dialog states (services/commands.js restoreSummary), for this computer.</summary>
    public static string RestoreConfirmation(string gameName, Api.SaveBackup b)
    {
        ArgumentNullException.ThrowIfNull(b);
        return $"Restore {gameName} from the backup of {b.CreatedAt.ToLocalTime():g}"
            + (b.AgentName is null ? "" : $", made on {b.AgentName}") + $" ({AgentService.FormatBytes(b.SizeBytes)})?\n\n"
            + "• The game's current saves on this computer are backed up first.\n"
            + "• Then they are replaced by this backup.\n"
            + "• Close the game before restoring.";
    }

    /// <summary>How a restore started here ended.</summary>
    public static string RestoreDone(RestoreReport r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var before = r.SafetyBackup switch
        {
            BackupOutcome.Uploaded => "Its saves from before the restore were backed up first.",
            BackupOutcome.Unchanged => "Its saves from before the restore were already on the server.",
            _ => "It had no saves before the restore.",
        };
        return $"{r.GameName} was restored ({Count(r.Files, "file")}). {before}";
    }

    public const string TrayHintTitle = "GameTracker Agent is still running";
    public const string TrayHintText =
        "It keeps backing up in the background. Open it again from this icon, or quit it from the icon's menu.";

    public static string PairButton(bool pairing) => pairing ? "Pairing…" : "Pair";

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

    /// <summary>One scheduled-backup choice, as the Settings list and `gt-agent config` show it.</summary>
    public static string Schedule(int? hours) => hours switch
    {
        null => "Off",
        1 => "Every hour",
        24 => "Once a day",
        { } h => $"Every {h} hours",
    };

    // The window's Settings card. The access keys (h, b) are checked against the tab's
    // others by WindowXamlTests.
    public const string AutomaticHeading = "Automatic backups";
    public const string ScheduleLabel = "Sc_hedule";
    public const string ScheduleListName = "Backup schedule";
    public const string ScheduleHelp =
        "While the agent is running, every game with saves is backed up this often. Unchanged saves are not uploaded again.";
    public const string AfterExitLabel = "_Back up a game after you close it";
    public const string AfterExitHelp =
        "The game is backed up about two minutes after you close it. A game counts as running while a program from its install folder is open. " +
        "Custom games are not watched: the agent only knows their save folder.";

    /// <summary>
    /// The line under the schedule, for the Settings card. It only promises a time when a
    /// backup can actually happen then: <paramref name="snapshot"/>'s NextScanAt is set only
    /// while the run loop is scheduling (the same signal <see cref="Activity(AgentActivity, DateTimeOffset?, DateTimeOffset)"/>
    /// reads), and a pass only starts while the server answers.
    /// </summary>
    public static string NextScheduled(DateTimeOffset? next, AgentSnapshot snapshot, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (next is not { } n) return "Scheduled backups are off.";
        return snapshot.Connection switch
        {
            ConnectionState.NotPaired => "Scheduled backups start once this computer is paired.",
            ConnectionState.TokenRevoked => "Scheduled backups stopped: this computer was unpaired on the server.",
            _ when snapshot.NextScanAt is null => "Scheduled backups happen only while the agent is open (window or tray).",
            ConnectionState.Connected => $"Next scheduled backup: {Until(n, now)}.",
            _ => "Scheduled backups run while the agent is connected to the server.",
        };
    }

    public static string Status(GameStatus status) => status switch
    {
        GameStatus.Failed => "Failed",
        GameStatus.Changed => "Changed since backup",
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

    /// <summary>"just now", "5 min ago", "3 h ago", "2 days ago": the web app's agentText.js
    /// ago(), threshold for threshold, so the window and the Computers page never disagree.</summary>
    public static string Ago(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is not { } t) return "never";
        var s = Math.Max(0, (long)Math.Round((now - t).TotalSeconds, MidpointRounding.AwayFromZero));
        if (s < 60) return "just now";
        var m = (long)Math.Round(s / 60.0, MidpointRounding.AwayFromZero);
        if (m < 90) return $"{m} min ago";
        var h = (long)Math.Round(m / 60.0, MidpointRounding.AwayFromZero);
        if (h < 36) return $"{h} h ago";
        var d = (long)Math.Round(h / 24.0, MidpointRounding.AwayFromZero);
        return d == 1 ? "1 day ago" : $"{d} days ago";
    }

    public static string Latency(TimeSpan? latency) =>
        latency is { } l ? $"{Math.Max(1, (int)Math.Round(l.TotalMilliseconds))} ms" : "–";

    // AG-6 part 2 (Option B): the agent never updates itself. It says a newer version is on
    // the server and the person downloads and runs the installer, which keeps the pairing.
    public static string? UpdateAvailable(Version? available) => available is null
        ? null
        : $"Version {V(available)} is available — download it from GameTracker and run it. Your pairing and settings are kept.";

    /// <summary>A version as people read it: 0.2.57, never a fourth zero.</summary>
    public static string V(Version? v) => v is null ? "?" : v.ToString(v.Build < 0 ? 2 : 3);

    /// <summary>The window's banner (UI/UX review): it has a button, so it says what the button
    /// starts. <see cref="UpdateAvailable"/> stays the CLI's line, which has none.</summary>
    public static string? UpdateBanner(Version? available) => available is null
        ? null
        : $"Version {V(available)} is available. Download the installer and run it; your pairing and settings are kept.";

    /// <summary>The banner's button: "_" marks the access key (Alt+D) in WPF.</summary>
    public const string UpdateButton = "_Download update";
    /// <summary>The same button as a screen reader names it (no access-key marker).</summary>
    public const string UpdateButtonName = "Download update";

    // The installer's and the uninstaller's messages: one place, tested with the rest.
    public static string InstallConfirm(Version version, Version? installed) => installed is null
        ? $"Install GameTracker Agent {V(version)} for this Windows user?"
        : installed == version
            ? $"GameTracker Agent {V(version)} is already installed. Install it again?"
            : $"Update GameTracker Agent from {V(installed)} to {V(version)}? Your pairing and settings are kept.";

    public static string InstallResult(Install.InstallResult r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var v = V(r.Version);
        return r.Outcome switch
        {
            Install.InstallOutcome.Installed => $"GameTracker Agent {v} is installed. Find it in the Start menu.",
            Install.InstallOutcome.Upgraded => $"GameTracker Agent is updated to {v}. Your pairing and settings are kept.",
            Install.InstallOutcome.Reinstalled => $"GameTracker Agent {v} is installed again.",
            Install.InstallOutcome.Downgrade => $"A newer GameTracker Agent ({V(r.Previous)}) is already installed. Nothing was changed.",
            Install.InstallOutcome.AgentRunning => "GameTracker Agent is running. Quit it (right-click the tray icon, then Quit) and run the installer again. Nothing was changed.",
            _ => "This installer is damaged. Download it again from GameTracker. Nothing was changed.",
        };
    }

    public const string UninstallConfirm = "Remove GameTracker Agent from this computer? Your backups stay on the GameTracker server.";
    public const string UninstallDataQuestion = "Also delete this computer's agent data (its pairing, settings and log)? Choose No to keep it for a later install.";
    public const string UninstallRunning = "GameTracker Agent is running. Quit it (right-click the tray icon, then Quit) and try again. Nothing was removed.";
    public const string UninstallDone = "GameTracker Agent is removed.";
    public static string UninstallFailed(string reason) => $"GameTracker Agent could not be removed: {reason}";

    public static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    private static string Percent(double p) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp(p, 0, 1) * 100:0}%");

    private static string HostOf(string server) =>
        Uri.TryCreate(server, UriKind.Absolute, out var u) ? u.Authority : server;
}
