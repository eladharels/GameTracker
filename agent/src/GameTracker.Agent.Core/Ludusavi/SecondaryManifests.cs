namespace GameTracker.Agent.Ludusavi;

/// <summary>
/// Ludusavi 0.31 merges a SECONDARY manifest (<c>.ludusavi.yaml</c>) from every game folder
/// under its configured roots into the pinned one, on every command, and
/// <c>--no-manifest-update</c> does not stop it (CISO B1, from Ludusavi's own source:
/// <c>config.rs</c> and <c>manifest.rs</c>). A secondary manifest can add games and EXTEND the
/// files of a pinned entry, so whoever can drop one into an install folder (a publisher, a
/// mod, an extracted download) would decide what a backup reads, and in AG-5 widen what a
/// restore may write. The agent therefore refuses to run Ludusavi while one exists: the scan
/// reports its games with saves unchecked, and names the file.
///
/// The globs are exactly Ludusavi's: <c>&lt;steam root&gt;/steamapps/common/*/.ludusavi.yaml</c>
/// for a Steam root and <c>&lt;root&gt;/*/.ludusavi.yaml</c> for any other.
/// </summary>
public static class SecondaryManifests
{
    public const string FileName = ".ludusavi.yaml";

    /// <summary>Every secondary manifest Ludusavi would merge from these roots.</summary>
    public static IReadOnlyList<string> Find(IEnumerable<LudusaviRoot> roots)
    {
        var found = new List<string>();
        foreach (var root in roots)
        {
            var parent = root.Store == "steam" ? Path.Combine(root.Path, "steamapps", "common") : root.Path;
            IEnumerable<string> folders;
            try
            {
                if (!Directory.Exists(parent)) continue;
                folders = Directory.EnumerateDirectories(parent).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A root nobody can list is one Ludusavi cannot list either.
                continue;
            }
            foreach (var folder in folders)
            {
                // Matched by enumeration, not File.Exists, so a case variant is found on a
                // case-sensitive file system as well (Ludusavi's glob is case-insensitive).
                try
                {
                    found.AddRange(Directory.EnumerateFiles(folder)
                        .Where(f => string.Equals(Path.GetFileName(f), FileName, StringComparison.OrdinalIgnoreCase)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Unreadable folder: Ludusavi cannot read a manifest from it either.
                }
            }
        }
        return found;
    }

    /// <summary>Throws when any is present, naming the first ones.</summary>
    public static void Refuse(IEnumerable<LudusaviRoot> roots)
    {
        var found = Find(roots);
        if (found.Count == 0) return;
        var named = string.Join("; ", found.Take(3)) + (found.Count > 3 ? $" and {found.Count - 3} more" : "");
        throw new LudusaviException(
            $"A game folder holds its own Ludusavi game list ({FileName}), which this agent does not trust, so saves were not checked: {named}. " +
            "Delete that file, or remove the folder from the agent's game folders.",
            LudusaviFailure.UntrustedManifest);
    }
}
