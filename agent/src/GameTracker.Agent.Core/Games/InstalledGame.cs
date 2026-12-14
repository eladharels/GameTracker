using GameTracker.Agent.Api;

namespace GameTracker.Agent.Games;

/// <summary>
/// A game a launcher (or the user) says is installed. <see cref="Key"/> is this agent's own
/// key, stable across scans and unique in one report: `steam:&lt;appid&gt;`, `epic:&lt;app&gt;`,
/// `gog:&lt;id&gt;`, `ubisoft:&lt;id&gt;`, `folder:&lt;name&gt;`, `custom:&lt;name&gt;`.
/// </summary>
public sealed record InstalledGame(string Key, string Name, string Source, string? SteamAppId, string? InstallDir)
{
    // services/agents.js: MAX_GAME_KEY and MAX_GAME_NAME.
    public const int MaxKey = 200;
    public const int MaxName = 200;

    /// <summary>Builds a game, or null when the launcher's record cannot make a valid one
    /// (empty, too long, or a control character the server would refuse).</summary>
    public static InstalledGame? Create(string source, string id, string? name, string? steamAppId = null, string? installDir = null)
    {
        if (!GameSources.All.Contains(source)) throw new ArgumentException($"Unknown source '{source}'.", nameof(source));
        var cleanName = Clean(name);
        var cleanId = Clean(id);
        if (cleanName is null || cleanId is null) return null;
        var key = $"{source}:{cleanId}";
        if (key.Length > MaxKey) return null;
        if (cleanName.Length > MaxName) cleanName = cleanName[..MaxName].TrimEnd();
        return new InstalledGame(key, cleanName, source, steamAppId, installDir);
    }

    private static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim();
        return t.Any(c => char.IsControl(c)) ? null : t;
    }
}
