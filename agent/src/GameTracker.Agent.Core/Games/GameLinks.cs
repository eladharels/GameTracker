using GameTracker.Agent.Api;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent.Games;

/// <summary>
/// The ONE rule for games linked by hand to a Ludusavi title (AG-7). A wrong link is worse
/// than none: a backup is stored under the game's key, and a restore writes that title's
/// saves. So anything that is not exactly one game to exactly one title links nothing, and
/// a linked title belongs to its game alone: no automatic match may hand it to another.
/// </summary>
public static class GameLinks
{
    /// <summary>services/agents.js accepts a ludusaviTitle of at most 200 characters.</summary>
    public const int MaxTitle = 200;

    /// <summary>A title the agent may store and pass to Ludusavi (after `--`, as a name).</summary>
    public static bool IsTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) && title.Length <= MaxTitle && !title.Any(char.IsControl);

    /// <summary>Whether a game from this source may be linked: every launcher and folder game,
    /// never a custom game (it is its own Ludusavi title, with its own save folder).</summary>
    public static bool Linkable(string? source) => source is not null && source != GameSources.Custom;

    /// <summary>The links in force: game key to title, for the linkable games installed now.
    /// A link is ignored when it is malformed, names a game that is not installed, takes a
    /// title in <paramref name="reservedTitles"/> (a custom game's own), or shares its game or
    /// its title with another link (only a hand-edited settings.json holds those:
    /// <see cref="AgentSetup.LinkGame"/> refuses them).</summary>
    public static Dictionary<string, string> Active(IEnumerable<GameLink?>? links, IReadOnlySet<string> linkableKeys,
        IReadOnlySet<string>? reservedTitles = null)
    {
        ArgumentNullException.ThrowIfNull(linkableKeys);
        var valid = (links ?? [])
            .Where(l => l is not null && l.GameKey is not null && linkableKeys.Contains(l.GameKey) && IsTitle(l.Title)
                        && reservedTitles?.Contains(l.Title) != true)
            .Select(l => l!)
            .ToList();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var l in valid)
        {
            var oneGame = valid.Count(o => string.Equals(o.GameKey, l.GameKey, StringComparison.Ordinal)) == 1;
            var oneTitle = valid.Count(o => string.Equals(o.Title, l.Title, StringComparison.Ordinal)) == 1;
            if (oneGame && oneTitle) result[l.GameKey] = l.Title;
        }
        return result;
    }
}
