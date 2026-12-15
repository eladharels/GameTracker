using System.Globalization;
using System.Text;

namespace GameTracker.Agent.Ludusavi;

/// <summary>A folder Ludusavi should treat as a place games are installed.</summary>
public sealed record LudusaviRoot(string Path, string Store);

/// <summary>A game Ludusavi does not know: the user pointed at its save folder.</summary>
public sealed record LudusaviCustomGame(string Name, string SaveFolder);

/// <summary>A restore redirect (SPIKE finding 6): files backed up under
/// <paramref name="Source"/> are restored under <paramref name="Target"/> instead.</summary>
public sealed record LudusaviRedirect(string Source, string Target);

/// <summary>
/// Writes Ludusavi's config.yaml. The agent owns this file (SPIKE finding 2) and rewrites it
/// before each run, so nothing a user edits there by hand changes what the agent does.
/// Only the settings the agent cares about are written; Ludusavi fills the rest with its
/// defaults. Every user-supplied string goes out as a double-quoted YAML scalar.
/// </summary>
public static class LudusaviConfig
{
    /// <summary>Ludusavi's store names for a root (its `Store` enum, lowercase).</summary>
    public static readonly IReadOnlyList<string> Stores = ["steam", "epic", "gog", "gogGalaxy", "uplay", "origin", "ea", "other"];

    public static string Render(string backupPath, IEnumerable<LudusaviRoot> roots, IEnumerable<LudusaviCustomGame> customGames,
        IEnumerable<LudusaviRedirect>? redirects = null, string? restorePath = null)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("release:\n  check: false\n");
        sb.Append("manifest:\n  enable: true\n");
        sb.Append("roots:");
        var rootList = roots.ToList();
        if (rootList.Count == 0) sb.Append(" []");
        sb.Append('\n');
        foreach (var root in rootList)
        {
            if (!Stores.Contains(root.Store)) throw new ArgumentException($"Unknown Ludusavi store '{root.Store}'.");
            // Ludusavi expands a root as a GLOB (Root::glob), like a custom game's path, so a
            // library folder named "Games [old]" is escaped the same way (CISO, AG-5).
            sb.Append("  - path: ").Append(Quote(FolderGlob(root.Path))).Append('\n');
            sb.Append("    store: ").Append(root.Store).Append('\n');
        }
        var redirectList = (redirects ?? []).ToList();
        sb.Append("redirects:");
        if (redirectList.Count == 0) sb.Append(" []");
        sb.Append('\n');
        foreach (var r in redirectList)
        {
            // Restore only: a backup never writes anywhere but where the saves are.
            sb.Append("  - kind: restore\n");
            sb.Append("    source: ").Append(Quote(r.Source.Replace('\\', '/'))).Append('\n');
            sb.Append("    target: ").Append(Quote(r.Target.Replace('\\', '/'))).Append('\n');
        }
        sb.Append("backup:\n");
        sb.Append("  path: ").Append(Quote(backupPath)).Append('\n');
        // Versions are kept on the SERVER; locally only the latest (SPIKE finding 2).
        sb.Append("  retention:\n    full: 1\n    differential: 0\n");
        sb.Append("  format:\n    chosen: zip\n");
        // Registry backup is off in v1 (PLAN R5): both hives a manifest names are ignored, and
        // AG-5's restore refuses any backup that carries a registry.yaml all the same.
        sb.Append("  filter:\n    ignoredRegistry:\n      - \"HKEY_CURRENT_USER\"\n      - \"HKEY_LOCAL_MACHINE\"\n");
        sb.Append("restore:\n");
        sb.Append("  path: ").Append(Quote(restorePath ?? backupPath)).Append('\n');
        sb.Append("customGames:");
        var games = customGames.ToList();
        if (games.Count == 0) sb.Append(" []");
        sb.Append('\n');
        foreach (var game in games)
        {
            sb.Append("  - name: ").Append(Quote(game.Name)).Append('\n');
            sb.Append("    files:\n      - ").Append(Quote(FolderGlob(game.SaveFolder))).Append('\n');
            sb.Append("    registry: []\n");
        }
        return sb.ToString();
    }

    public static void Write(string configDir, string backupPath, IEnumerable<LudusaviRoot> roots, IEnumerable<LudusaviCustomGame> customGames,
        IEnumerable<LudusaviRedirect>? redirects = null, string? restorePath = null)
    {
        Directory.CreateDirectory(configDir);
        var target = Path.Combine(configDir, "config.yaml");
        var temp = target + ".tmp";
        // configDir is AgentFiles.LudusaviConfigDir, a fixed folder under the agent's own data
        // directory; no part of it comes from the server or a scanned game. The file name is
        // a constant. (Semgrep reads a nosemgrep only on the line directly above.)
        // nosemgrep: csharp.lang.security.filesystem.unsafe-path-combine.unsafe-path-combine
        File.WriteAllText(temp, Render(backupPath, roots, customGames, redirects, restorePath), new UTF8Encoding(false));
        File.Move(temp, target, overwrite: true);
    }

    /// <summary>A save folder as Ludusavi expects it: forward slashes, no trailing slash, and
    /// the glob characters escaped as one-character classes. Ludusavi reads custom paths as
    /// GLOBS, so "Game [GOTY]" would otherwise match "Game G" and not itself. It backs up a
    /// folder recursively. A drive's root keeps its slash: "D:" alone is D's CURRENT folder.</summary>
    internal static string FolderGlob(string folder)
    {
        var sb = new StringBuilder();
        var plain = folder.Replace('\\', '/').TrimEnd('/');
        if (plain.EndsWith(':')) plain += "/";
        foreach (var c in plain)
        {
            sb.Append(c switch
            {
                '[' => "[[]",
                ']' => "[]]",
                '*' => "[*]",
                '?' => "[?]",
                _ => c.ToString(),
            });
        }
        return sb.ToString();
    }

    /// <summary>A YAML double-quoted scalar. Escapes the backslash, the quote and every
    /// control character, so a path or a name can never end the scalar early.</summary>
    internal static string Quote(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (char.IsControl(c) || c is (char)0x2028 or (char)0x2029 or (char)0x85 or (char)0xFEFF)
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}
