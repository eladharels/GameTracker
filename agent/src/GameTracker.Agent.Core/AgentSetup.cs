using GameTracker.Agent.Api;
using GameTracker.Agent.Games;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent;

/// <summary>
/// What the owner sets up: pairing, the game folders and the custom games. One copy for
/// every host, so the CLI and the window (AG-3 part 2) cannot apply different rules.
/// </summary>
public static partial class AgentSetup
{
    /// <summary>Pairs, then keeps the token (DPAPI) and the pairing in settings.json.</summary>
    public static async Task<PairResult> PairAsync(
        AgentFiles files, ITokenStore tokens, HttpClient http, ServerAddress server,
        string username, string password, string computerName, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(tokens);
        var paired = await Pairing.PairAsync(http, server, username, password, computerName, ct).ConfigureAwait(false);
        try
        {
            tokens.Save(paired.Token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            throw new IOException($"The token could not be saved on this computer ({e.Message}). {Pairing.MayBePaired}", e);
        }
        var settings = files.LoadSettings();
        settings.Server = server.ToString();
        settings.ComputerName = paired.AgentName;
        settings.AgentId = paired.AgentId;
        settings.Username = username.Trim().ToLowerInvariant();
        files.SaveSettings(settings);
        return paired;
    }

    /// <summary>Adds a folder whose sub-folders are games. Returns its full path.</summary>
    public static string AddGameFolder(AgentFiles files, string folder)
    {
        ArgumentNullException.ThrowIfNull(files);
        var full = CheckFolder(folder);
        var settings = files.LoadSettings();
        if (!settings.GameFolders.Contains(full, StringComparer.OrdinalIgnoreCase)) settings.GameFolders.Add(full);
        files.SaveSettings(settings);
        return full;
    }

    /// <summary>Adds (or replaces) a custom game backed up from one save folder.</summary>
    public static CustomGame AddCustomGame(AgentFiles files, string name, string saveFolder)
    {
        ArgumentNullException.ThrowIfNull(files);
        var clean = name?.Trim() ?? "";
        if (InstalledGame.Create(GameSources.Custom, clean, clean) is null) throw new ArgumentException("That name cannot be used.");
        var game = new CustomGame(clean, CheckFolder(saveFolder));
        var settings = files.LoadSettings();
        settings.CustomGames.RemoveAll(c => string.Equals(c.Name, clean, StringComparison.Ordinal));
        settings.CustomGames.Add(game);
        files.SaveSettings(settings);
        return game;
    }

    /// <summary>Stops scanning a game folder. True when it was in the list.</summary>
    public static bool RemoveGameFolder(AgentFiles files, string folder)
    {
        ArgumentNullException.ThrowIfNull(files);
        var settings = files.LoadSettings();
        // The stored form: a removed folder may no longer exist, so it is not checked again.
        var removed = settings.GameFolders.RemoveAll(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)) > 0;
        if (removed) files.SaveSettings(settings);
        return removed;
    }

    /// <summary>Stops backing up a custom game. Its backups on the server are kept.</summary>
    public static bool RemoveCustomGame(AgentFiles files, string name)
    {
        ArgumentNullException.ThrowIfNull(files);
        var settings = files.LoadSettings();
        var removed = settings.CustomGames.RemoveAll(c => string.Equals(c.Name, name, StringComparison.Ordinal)) > 0;
        if (removed) files.SaveSettings(settings);
        return removed;
    }

    /// <summary>Links an installed game to saves Ludusavi found under another title (AG-7),
    /// replacing the game's earlier link. The title must be one the last scan found saves for,
    /// and may be linked to one game only: a wrong link would back up, and restore, another
    /// game's saves. Takes effect at the next scan.</summary>
    public static GameLink LinkGame(AgentFiles files, string gameKey, string title)
    {
        ArgumentNullException.ThrowIfNull(files);
        var state = files.LoadState();
        if (gameKey is null || !state.Games.TryGetValue(gameKey, out var game) || game.Name is null)
        {
            throw new ArgumentException("No game on this computer has that key. Run a scan, then choose one of the games it found.");
        }
        if (!GameLinks.Linkable(game.Source))
        {
            throw new ArgumentException($"{game.Name} is a custom game: its saves are the folder you chose for it, so it cannot be linked.");
        }
        if (!GameLinks.IsTitle(title)) throw new ArgumentException("Choose saves from the list the last scan found.");
        var found = (state.UnmatchedSaves ?? []).Any(u => u is not null && string.Equals(u.Title, title, StringComparison.Ordinal))
            || state.Games.Values.Any(g => g.HasSaves && GameLinks.Linkable(g.Source) && string.Equals(g.LudusaviTitle, title, StringComparison.Ordinal));
        if (!found)
        {
            throw new ArgumentException($"The last scan found no saves called \"{title}\". Run a scan, then choose from the saves it found.");
        }
        var settings = files.LoadSettings();
        settings.GameLinks ??= [];
        var other = settings.GameLinks.FirstOrDefault(l => l is not null
            && string.Equals(l.Title, title, StringComparison.Ordinal)
            && !string.Equals(l.GameKey, gameKey, StringComparison.Ordinal));
        if (other is not null)
        {
            var otherName = state.Games.GetValueOrDefault(other.GameKey ?? "")?.Name ?? other.GameKey;
            throw new ArgumentException($"\"{title}\" is already linked to {otherName}. Unlink that game first.");
        }
        settings.GameLinks.RemoveAll(l => l is null || string.Equals(l.GameKey, gameKey, StringComparison.Ordinal));
        var link = new GameLink(gameKey, title);
        settings.GameLinks.Add(link);
        files.SaveSettings(settings);
        return link;
    }

    /// <summary>Removes a game's link (AG-7). True when it had one. Its backups on the server
    /// are kept; the next scan matches the game by name again.</summary>
    public static bool UnlinkGame(AgentFiles files, string gameKey)
    {
        ArgumentNullException.ThrowIfNull(files);
        var settings = files.LoadSettings();
        settings.GameLinks ??= [];
        var removed = settings.GameLinks.RemoveAll(l => l is not null && string.Equals(l.GameKey, gameKey, StringComparison.Ordinal)) > 0;
        if (removed) files.SaveSettings(settings);
        return removed;
    }

    /// <summary>Keeps the window's accent. Only a preset's name is stored.</summary>
    public static Presentation.AccentPreset SetAccent(AgentFiles files, string? name)
    {
        ArgumentNullException.ThrowIfNull(files);
        var preset = Presentation.Accents.Find(name);
        var settings = files.LoadSettings();
        settings.Accent = preset.Name;
        files.SaveSettings(settings);
        return preset;
    }

    /// <summary>Sets the scheduled backups (AG-6): null for off, else 1, 6, 12 or 24 hours.</summary>
    public static void SetSchedule(AgentFiles files, int? hours)
    {
        ArgumentNullException.ThrowIfNull(files);
        var stored = Automation.BackupSchedule.Store(hours);   // refuses anything else
        var settings = files.LoadSettings();
        settings.BackupSchedule = stored;
        files.SaveSettings(settings);
    }

    /// <summary>Turns backups after a game is closed (AG-6) on or off.</summary>
    public static void SetAfterExit(AgentFiles files, bool on)
    {
        ArgumentNullException.ThrowIfNull(files);
        var settings = files.LoadSettings();
        settings.AfterExitBackups = on;
        files.SaveSettings(settings);
    }

    /// <summary>Records that the "still running in the tray" hint was shown: it is shown
    /// once per computer, not once per start. True when it had not been shown before.</summary>
    public static bool MarkTrayHintShown(AgentFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var settings = files.LoadSettings();
        if (settings.TrayHintShown) return false;
        settings.TrayHintShown = true;
        files.SaveSettings(settings);
        return true;
    }

    /// <summary>The save folder "Open save folder" may open: a full local path to a folder
    /// that exists. Null otherwise: a network path is never opened (Windows would reach out
    /// to that server), nor a relative one.</summary>
    public static string? SaveFolderToOpen(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        if (folder.StartsWith(@"\\", StringComparison.Ordinal) || folder.StartsWith("//", StringComparison.Ordinal)) return null;
        if (!Path.IsPathFullyQualified(folder)) return null;
        string full;
        try
        {
            full = Path.GetFullPath(folder);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        // The check above runs on the text as typed; "/\\server\share" passes it and only
        // becomes "\\server\share" here. So the RESULT must be on a local drive (CISO N3).
        if (!IsLocalRoot(Path.GetPathRoot(full))) return null;
        // "name.{GUID}" is a shell folder Explorer opens with whatever handler registered it.
        if (ShellFolderLeaf().IsMatch(Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar)))) return null;
        return Directory.Exists(full) ? full : null;
    }

    /// <summary>A drive's root, "C:\" (on Windows); "/" elsewhere (tests).</summary>
    internal static bool IsLocalRoot(string? root, bool windows) =>
        root is not null && (windows ? DriveRoot().IsMatch(root) : root == "/");

    private static bool IsLocalRoot(string? root) => IsLocalRoot(root, OperatingSystem.IsWindows());

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z]:\\$")]
    private static partial System.Text.RegularExpressions.Regex DriveRoot();

    [System.Text.RegularExpressions.GeneratedRegex(@"\.\{[0-9A-Fa-f\-]{36}\}$")]
    internal static partial System.Text.RegularExpressions.Regex ShellFolderLeaf();

    /// <summary>A folder that exists and is not a drive, the user's whole profile, or one of
    /// the system folders: backing one of those up by mistake would upload far more than
    /// saves, and the 1 GB cap would be the only stop.</summary>
    public static string CheckFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException("Name a folder.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!Directory.Exists(full)) throw new ArgumentException($"{full} does not exist.");
        var refused = new[]
        {
            Path.GetPathRoot(full),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
        };
        foreach (var r in refused)
        {
            if (string.IsNullOrEmpty(r)) continue;
            if (string.Equals(Path.TrimEndingDirectorySeparator(r), full, StringComparison.OrdinalIgnoreCase) || full.Length <= 3)
            {
                throw new ArgumentException($"{full} is too broad. Choose the game's own folder.");
            }
        }
        return full;
    }
}
