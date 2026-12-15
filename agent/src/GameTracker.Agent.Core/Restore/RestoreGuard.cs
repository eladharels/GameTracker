using GameTracker.Agent.Api;
using GameTracker.Agent.Ludusavi;

namespace GameTracker.Agent.Restore;

/// <summary>
/// THE security boundary of a restore (SPIKE finding 7, PLAN R5): Ludusavi does not confine
/// what a backup writes, so every target its preview lists is checked here BEFORE anything
/// is written, and one bad target refuses the whole restore (a partly applied restore is
/// worse than none). A target must be a plain Windows path (<see cref="WinPath"/>), not an
/// executable, in none of the places no save belongs (<see cref="ManifestRules"/>' segment
/// rules, the Windows folder), inside a location the pinned manifest or the user's custom
/// folder declares for THIS game, and still inside one once every junction and symbolic link
/// on the way is followed.
/// </summary>
public sealed class RestoreGuard
{
    private readonly ManifestRules _rules;
    private readonly AllowList _allowed;
    private readonly AllowList _allowedResolved;
    private readonly IPathResolver _resolver;
    private readonly string? _windowsDir;

    public RestoreGuard(ManifestRules rules, AllowList allowed, AllowList allowedResolved, IPathResolver resolver, string? windowsDir)
    {
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        _allowed = allowed ?? throw new ArgumentNullException(nameof(allowed));
        _allowedResolved = allowedResolved ?? throw new ArgumentNullException(nameof(allowedResolved));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _windowsDir = windowsDir is not null && WinPath.TryNormalise(windowsDir, out var w, out _) ? w : null;
    }

    /// <summary>Checks a `restore --preview` answer for <paramref name="title"/> and returns
    /// the set of targets it will write (normalised). Throws
    /// <see cref="RestoreFailedException"/> (unsafe_archive) naming the first refusals.</summary>
    public IReadOnlySet<string> Check(LudusaviResult preview, string title)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.Games.Count != 1 || !preview.Games.TryGetValue(title, out var game))
        {
            throw Refused(["the restore would touch a game other than this backup's"]);
        }
        if (game.Registry > 0) throw Refused(["the restore would write registry entries"]);
        var problems = new List<string>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in game.Paths ?? [])
        {
            var why = Refusal(path, out var normal);
            if (why is not null) problems.Add($"{Show(path)}: {why}");
            else targets.Add(normal);
        }
        if (problems.Count > 0) throw Refused(problems);
        return targets;
    }

    private string? Refusal(string path, out string normal)
    {
        if (!WinPath.TryNormalise(path, out normal, out var why)) return why;
        var own = Place(normal, _allowed);
        if (own is not null) return own;
        string resolved;
        try
        {
            resolved = _resolver.Resolve(normal);
        }
        catch (IOException e)
        {
            return e.Message;
        }
        if (!WinPath.TryNormalise(resolved, out var real, out why)) return $"it leads to {why}";
        return Place(real, _allowedResolved) is { } via ? $"it leads through a link to {Show(real)}, {via}" : null;
    }

    private string? Place(string normal, AllowList allowed)
    {
        if (WinPath.IsExecutable(normal)) return "a program file";
        if (_rules.TargetRefusal(normal) is { } rule) return $"a protected place ({rule})";
        if (_windowsDir is not null && WinPath.IsUnder(normal, _windowsDir)) return "the Windows folder";
        if (!allowed.Matches(normal)) return "not a save location of this game";
        return null;
    }

    private static string Show(string path) => path.Length <= 160 ? path : path[..160] + "…";

    private static RestoreFailedException Refused(List<string> problems)
    {
        var shown = string.Join("; ", problems.Take(3)) + (problems.Count > 3 ? $"; and {problems.Count - 3} more" : "");
        return new RestoreFailedException(CommandErrors.UnsafeArchive, $"This backup was refused, and nothing was restored: {shown}.");
    }
}
