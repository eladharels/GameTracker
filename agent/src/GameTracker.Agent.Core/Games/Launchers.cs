using System.Runtime.Versioning;
using System.Text.Json;
using GameTracker.Agent.Api;
using Microsoft.Win32;

namespace GameTracker.Agent.Games;

/// <summary>Reads the registry. An interface so the launcher scanners are tested without one.</summary>
public interface IRegistryReader
{
    /// <summary>Sub-key names of HKLM or HKCU\<paramref name="path"/>, or empty.</summary>
    IReadOnlyList<string> SubKeys(bool machine, string path);

    /// <summary>A string value, or null.</summary>
    string? Value(bool machine, string path, string name);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsRegistryReader : IRegistryReader
{
    public IReadOnlyList<string> SubKeys(bool machine, string path)
    {
        using var key = (machine ? Registry.LocalMachine : Registry.CurrentUser).OpenSubKey(path);
        return key?.GetSubKeyNames() ?? [];
    }

    public string? Value(bool machine, string path, string name)
    {
        using var key = (machine ? Registry.LocalMachine : Registry.CurrentUser).OpenSubKey(path);
        return key?.GetValue(name) as string;
    }
}

/// <summary>
/// The launchers' own records of what is installed (PLAN: Steam's libraryfolders.vdf and
/// appmanifest_*.acf, Epic's .item manifests, GOG and Ubisoft in the registry), and the
/// folders the user picked. Each reader skips a record it cannot read rather than failing
/// the scan: one broken manifest must not hide every other game.
/// </summary>
public static class Launchers
{
    private const long MaxManifestBytes = 1024 * 1024;

    // Steam entries that are not games.
    private static readonly HashSet<string> SteamNonGames = ["228980", "1070560", "1391110", "1628350", "1493710", "2180100", "1826330"];

    public static string? SteamRoot(IRegistryReader registry) =>
        registry.Value(false, @"Software\Valve\Steam", "SteamPath")?.Replace('/', Path.DirectorySeparatorChar);

    /// <summary>Every Steam library folder: the root itself plus libraryfolders.vdf's.</summary>
    public static IReadOnlyList<string> SteamLibraries(string steamRoot, ICollection<string>? problems = null)
    {
        var libraries = new List<string> { steamRoot };
        var file = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(file)) return libraries;
        try
        {
            var root = Vdf.Parse(ReadBounded(file));
            var folders = root["libraryfolders"] ?? root["LibraryFolders"];
            if (folders is null) return libraries;
            foreach (var (key, entry) in folders.Children)
            {
                // Libraries are numbered; the old format also carries TimeNextStatsReport and
                // ContentStatsID beside them, which are not paths.
                if (key.Length == 0 || !key.All(char.IsAsciiDigit)) continue;
                // New format: { "path" "D:\\SteamLibrary" ... }; old format: "1" "D:\\SteamLibrary".
                var path = entry.Value ?? entry.Str("path");
                // A network or device path would make every scan reach out over SMB with the
                // user's Windows credentials: Steam's folder is often writable by all users.
                if (path is not null && (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)))
                {
                    problems?.Add($"A Steam library on a network path was skipped: {path}");
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(path) && !libraries.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    libraries.Add(path);
                }
            }
        }
        catch (Exception e) when (e is VdfException or IOException or UnauthorizedAccessException)
        {
            problems?.Add($"Steam's library list could not be read: {e.Message}");
        }
        return libraries;
    }

    public static IReadOnlyList<InstalledGame> SteamGames(IEnumerable<string> libraries, ICollection<string>? problems = null)
    {
        var games = new List<InstalledGame>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var library in libraries)
        {
            var apps = Path.Combine(library, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (var acf in SafeFiles(apps, "appmanifest_*.acf"))
            {
                try
                {
                    var state = Vdf.Parse(ReadBounded(acf))["AppState"];
                    var appId = state?.Str("appid");
                    if (state is null || appId is null || !appId.All(char.IsAsciiDigit) || appId.Length > 10) continue;
                    if (SteamNonGames.Contains(appId) || !seen.Add(appId)) continue;
                    // StateFlags bit 4 = fully installed; an update in progress keeps it.
                    if (int.TryParse(state.Str("StateFlags"), out var flags) && (flags & 4) == 0) continue;
                    var dir = state.Str("installdir");
                    var game = InstalledGame.Create(GameSources.Steam, appId, state.Str("name"), appId,
                        dir is null ? null : Path.Combine(apps, "common", dir));
                    if (game is not null) games.Add(game);
                }
                catch (Exception e) when (e is VdfException or IOException or UnauthorizedAccessException)
                {
                    problems?.Add($"{Path.GetFileName(acf)} could not be read: {e.Message}");
                }
            }
        }
        return games;
    }

    /// <summary>Epic: C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests\*.item (JSON).</summary>
    public static IReadOnlyList<InstalledGame> EpicGames(string manifestsDir, ICollection<string>? problems = null)
    {
        var games = new List<InstalledGame>();
        if (!Directory.Exists(manifestsDir)) return games;
        foreach (var item in SafeFiles(manifestsDir, "*.item"))
        {
            try
            {
                using var doc = JsonDocument.Parse(ReadBounded(item));
                var r = doc.RootElement;
                if (Bool(r, "bIsIncompleteInstall")) continue;
                var app = Str(r, "AppName");
                var main = Str(r, "MainGameAppName");
                // An add-on's manifest names its base game: only the base game is a game.
                if (app is null || (main is not null && !string.Equals(main, app, StringComparison.Ordinal))) continue;
                var game = InstalledGame.Create(GameSources.Epic, app, Str(r, "DisplayName"), null, Str(r, "InstallLocation"));
                if (game is not null) games.Add(game);
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                problems?.Add($"{Path.GetFileName(item)} could not be read: {e.Message}");
            }
        }
        return games;
    }

    /// <summary>GOG Galaxy and offline installers: HKLM\SOFTWARE\WOW6432Node\GOG.com\Games\&lt;id&gt;.</summary>
    public static IReadOnlyList<InstalledGame> GogGames(IRegistryReader registry)
    {
        const string root = @"SOFTWARE\WOW6432Node\GOG.com\Games";
        var games = new List<InstalledGame>();
        foreach (var id in registry.SubKeys(true, root))
        {
            var path = $@"{root}\{id}";
            var gameId = registry.Value(true, path, "gameID") ?? id;
            // A DLC's key names its base game in dependsOn.
            if (!string.IsNullOrEmpty(registry.Value(true, path, "dependsOn"))) continue;
            var game = InstalledGame.Create(GameSources.Gog, gameId, registry.Value(true, path, "gameName"), null, registry.Value(true, path, "path"));
            if (game is not null) games.Add(game);
        }
        return games;
    }

    /// <summary>Ubisoft Connect: HKLM\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\&lt;id&gt;\InstallDir.
    /// The launcher records no title there, so the install folder's name stands in.</summary>
    public static IReadOnlyList<InstalledGame> UbisoftGames(IRegistryReader registry)
    {
        const string root = @"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs";
        var games = new List<InstalledGame>();
        foreach (var id in registry.SubKeys(true, root))
        {
            var dir = registry.Value(true, $@"{root}\{id}", "InstallDir");
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var name = Path.GetFileName(dir.Replace('/', '\\').TrimEnd('\\').Split('\\')[^1]);
            var game = InstalledGame.Create(GameSources.Ubisoft, id, name, null, dir);
            if (game is not null) games.Add(game);
        }
        return games;
    }

    /// <summary>A folder the user picked: every sub-folder is a game (PLAN).</summary>
    public static IReadOnlyList<InstalledGame> FolderGames(IEnumerable<string> folders, ICollection<string>? problems = null)
    {
        var games = new List<InstalledGame>();
        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder))
            {
                problems?.Add($"The folder {folder} does not exist.");
                continue;
            }
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(folder).Order(StringComparer.OrdinalIgnoreCase))
                {
                    var info = new DirectoryInfo(dir);
                    if (info.Name.StartsWith('.') || (info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                    var game = InstalledGame.Create(GameSources.Folder, info.Name, info.Name, null, dir);
                    if (game is not null) games.Add(game);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problems?.Add($"The folder {folder} could not be read: {e.Message}");
            }
        }
        return games;
    }

    private static List<string> SafeFiles(string dir, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(dir, pattern).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string ReadBounded(string file)
    {
        var info = new FileInfo(file);
        if (info.Length > MaxManifestBytes) throw new IOException("the file is unexpectedly large");
        return File.ReadAllText(file);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
