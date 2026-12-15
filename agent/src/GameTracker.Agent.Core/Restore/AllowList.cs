using System.Text;
using System.Text.RegularExpressions;

namespace GameTracker.Agent.Restore;

/// <summary>The user's own folders on this PC: what the manifest's placeholders stand for.</summary>
public sealed record KnownFolders(
    string Home, string AppData, string LocalAppData, string Documents, string Public, string ProgramData,
    string WindowsDir, string UserName)
{
    /// <summary>This user's folders, from Windows' own known-folder API (Documents moved to
    /// OneDrive is where Windows says it is).</summary>
    public static KnownFolders Current()
    {
        static string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f, Environment.SpecialFolderOption.DoNotVerify);
        var publicDir = Environment.GetEnvironmentVariable("PUBLIC");
        if (string.IsNullOrEmpty(publicDir))
        {
            publicDir = Path.GetDirectoryName(F(Environment.SpecialFolder.CommonDocuments)) ?? "";
        }
        return new KnownFolders(F(Environment.SpecialFolder.UserProfile), F(Environment.SpecialFolder.ApplicationData),
            F(Environment.SpecialFolder.LocalApplicationData), F(Environment.SpecialFolder.MyDocuments), publicDir,
            F(Environment.SpecialFolder.CommonApplicationData), F(Environment.SpecialFolder.Windows), Environment.UserName);
    }

    /// <summary>The same folders, each passed through <paramref name="map"/>.</summary>
    public KnownFolders Map(Func<string, string> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return this with
        {
            Home = map(Home), AppData = map(AppData), LocalAppData = map(LocalAppData), Documents = map(Documents),
            Public = map(Public), ProgramData = map(ProgramData), WindowsDir = map(WindowsDir),
        };
    }
}

/// <summary>A folder games are installed under: a Steam library (its games are in
/// <c>steamapps\common</c>) or a folder the user chose.</summary>
public sealed record RestoreRoot(string Path, bool Steam);

/// <summary>One game's entry in the manifest: its save locations (those that apply on
/// Windows) and its install-folder names.</summary>
public sealed record ManifestGame(IReadOnlyList<string> Files, IReadOnlyList<string> InstallDirs);

/// <summary>
/// Where a restore of ONE game may write (PLAN R5): the save locations the pinned manifest
/// declares for that game, resolved on this PC, plus the user's custom save folder for it.
/// A location matches a target when its segments match the target's first segments; the
/// rest of the target is inside it (Ludusavi backs a matched folder up whole). Manifest
/// globs work per segment (<c>*</c>, <c>?</c>, <c>[...]</c>, and <c>**</c> for any depth),
/// and <c>&lt;storeUserId&gt;</c> is one segment, whatever it holds.
/// </summary>
public sealed class AllowList
{
    private abstract record Seg;
    private sealed record Literal(string Text) : Seg;
    private sealed record Glob(Regex Pattern) : Seg;
    private sealed record Deep : Seg;

    private readonly List<List<Seg>> _patterns;

    /// <summary>The manifest entries dropped by the rules, with the rule (for the log).</summary>
    public IReadOnlyList<(string Path, string Rule)> Dropped { get; }

    public int Count => _patterns.Count;

    private AllowList(List<List<Seg>> patterns, List<(string, string)> dropped)
    {
        _patterns = patterns;
        Dropped = dropped;
    }

    /// <param name="mapFolder">Applied to every folder a location starts from (the known
    /// folders, the roots, the custom folder): the junction-resolved list passes the
    /// resolver here, the plain list nothing.</param>
    public static AllowList Build(ManifestRules rules, ManifestGame? game, KnownFolders folders,
        IReadOnlyList<RestoreRoot> roots, IReadOnlyList<string> customFolders, Func<string, string>? mapFolder = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(customFolders);
        var map = mapFolder ?? (s => s);
        var patterns = new List<List<Seg>>();
        var dropped = new List<(string, string)>();

        foreach (var custom in customFolders)
        {
            if (WinPath.TryNormalise(custom, out var n, out _) && WinPath.TryNormalise(map(n), out var m, out _))
            {
                patterns.Add(WinPath.Segments(m).Select(s => (Seg)new Literal(s)).ToList());
            }
        }
        if (game is null) return new AllowList(patterns, dropped);

        foreach (var file in game.Files)
        {
            var why = rules.DropReason(file);
            if (why is not null)
            {
                dropped.Add((file, why));
                continue;
            }
            foreach (var (prefix, rest) in Expand(file, folders, roots, game.InstallDirs))
            {
                if (!WinPath.TryNormalise(prefix, out var n, out _) || !WinPath.TryNormalise(map(n), out var m, out _)) continue;
                var segs = WinPath.Segments(m).Select(s => (Seg)new Literal(s)).ToList();
                if (rest.Length > 0 && !TryParse(rest, folders.UserName, segs)) continue;
                patterns.Add(segs);
            }
        }
        return new AllowList(patterns, dropped);
    }

    /// <summary>The folders a manifest path starts from, each with the rest of the path.</summary>
    private static IEnumerable<(string Prefix, string Tail)> Expand(string file, KnownFolders f,
        IReadOnlyList<RestoreRoot> roots, IReadOnlyList<string> installDirs)
    {
        var end = file.IndexOf('>', StringComparison.Ordinal);
        var head = file[..(end + 1)];
        var rest = file[(end + 1)..].TrimStart('/');
        string? known = head.ToLowerInvariant() switch
        {
            "<home>" => f.Home,
            "<winappdata>" => f.AppData,
            "<winlocalappdata>" => f.LocalAppData,
            "<windocuments>" => f.Documents,
            "<winpublic>" => f.Public,
            "<winprogramdata>" => f.ProgramData,
            _ => null,
        };
        if (known is not null)
        {
            yield return (known, rest);
            yield break;
        }
        // Only an install-folder NAME may follow a root: one plain segment.
        var dirs = installDirs.Where(d => d.Length > 0 && d.IndexOfAny(['/', '\\', ':', '*', '?', '[', ']', '<', '>']) < 0 && d is not "." and not "..").ToList();
        static string GamesOf(RestoreRoot r) => r.Steam ? Path.Join(r.Path, "steamapps", "common") : r.Path;
        if (head.Equals("<base>", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var r in roots)
            {
                foreach (var d in dirs) yield return (GamesOf(r).Replace('/', '\\') + "\\" + d, rest);
            }
        }
        else if (head.Equals("<root>", StringComparison.OrdinalIgnoreCase))
        {
            if (rest.StartsWith("<game>", StringComparison.OrdinalIgnoreCase))
            {
                var after = rest["<game>".Length..].TrimStart('/');
                foreach (var r in roots)
                {
                    foreach (var d in dirs) yield return (GamesOf(r).Replace('/', '\\') + "\\" + d, after);
                }
            }
            else
            {
                foreach (var r in roots) yield return (r.Path, rest);
            }
        }
    }

    /// <summary>Appends the manifest path's remaining segments. False for one it cannot read.</summary>
    private static bool TryParse(string rest, string userName, List<Seg> into)
    {
        foreach (var raw in rest.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw == "**")
            {
                into.Add(new Deep());
                continue;
            }
            var hasGlob = raw.IndexOfAny(['*', '?', '[']) >= 0 || raw.Contains("<storeUserId>", StringComparison.OrdinalIgnoreCase);
            if (!hasGlob)
            {
                var text = Regex.Replace(raw, "<osUserName>", userName.Replace("$", "$$", StringComparison.Ordinal), RegexOptions.IgnoreCase);
                if (text.Contains('<', StringComparison.Ordinal)) return false;
                into.Add(new Literal(text));
                continue;
            }
            var regex = GlobRegex(raw, userName);
            if (regex is null) return false;
            into.Add(new Glob(regex));
        }
        return true;
    }

    /// <summary>One segment of a manifest glob as a regex over one segment of a path.</summary>
    internal static Regex? GlobRegex(string segment, string userName)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (c == '<')
            {
                var close = segment.IndexOf('>', i);
                if (close < 0) return null;
                var name = segment[(i + 1)..close];
                if (name.Equals("storeUserId", StringComparison.OrdinalIgnoreCase)) sb.Append(".*");
                else if (name.Equals("osUserName", StringComparison.OrdinalIgnoreCase)) sb.Append(Regex.Escape(userName));
                else return null;
                i = close;
            }
            else if (c == '*')
            {
                sb.Append(".*");
            }
            else if (c == '?')
            {
                sb.Append('.');
            }
            else if (c == '[')
            {
                // [abc], [!abc], [a-z]; a ']' first in the class is literal ("[]]").
                var j = i + 1;
                var negate = j < segment.Length && segment[j] == '!';
                if (negate) j++;
                var start = j;
                if (j < segment.Length && segment[j] == ']') j++;
                while (j < segment.Length && segment[j] != ']') j++;
                if (j >= segment.Length)
                {
                    sb.Append(Regex.Escape("["));
                    continue;
                }
                var body = segment[start..j];
                sb.Append('[');
                if (negate) sb.Append('^');
                foreach (var ch in body)
                {
                    sb.Append(ch is '\\' or ']' or '[' or '^' ? "\\" + ch : ch.ToString());
                }
                sb.Append(']');
                i = j;
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    /// <summary>True when the (normalised) target is one of the locations or inside one.</summary>
    public bool Matches(string normalTarget)
    {
        var target = WinPath.Segments(normalTarget);
        return _patterns.Any(p => Match(target, 0, p, 0));
    }

    private static bool Match(IReadOnlyList<string> t, int i, List<Seg> p, int j)
    {
        if (j == p.Count) return true;
        switch (p[j])
        {
            case Deep:
                if (Match(t, i, p, j + 1)) return true;
                return i < t.Count && Match(t, i + 1, p, j);
            case Literal l:
                return i < t.Count && string.Equals(t[i], l.Text, StringComparison.OrdinalIgnoreCase) && Match(t, i + 1, p, j + 1);
            case Glob g:
                return i < t.Count && g.Pattern.IsMatch(t[i]) && Match(t, i + 1, p, j + 1);
            default:
                return false;
        }
    }
}
