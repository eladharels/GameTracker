using System.Text.RegularExpressions;

namespace GameTracker.Agent.Restore;

/// <summary>
/// The Windows path rules a restore target must pass (PLAN R5), as STRING rules: they read a
/// Windows path the same on every OS, so the tests run on Linux, and nothing here asks the
/// file system (junctions are <see cref="IPathResolver"/>'s job).
/// </summary>
public static partial class WinPath
{
    /// <summary>R5's list: a restore never writes a file a user could run or Windows would,
    /// including the shell's own launchers (.url, .scf, .settingcontent-ms ...) and what a game
    /// or Windows LOADS (.asi plugin loaders, .ocx, .sys, .drv). CISO review of AG-5.</summary>
    public static readonly IReadOnlySet<string> ExecutableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".psc1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".ws", ".sct", ".hta", ".lnk", ".url", ".website", ".pif", ".scr", ".msi", ".msp",
        ".mst", ".com", ".cpl", ".msc", ".jar", ".reg", ".inf", ".chm", ".xll", ".gadget", ".scf",
        ".appref-ms", ".application", ".settingcontent-ms", ".library-ms", ".searchconnector-ms",
        ".asi", ".ocx", ".sys", ".drv",
    };

    /// <summary>Longer than any save path, and a bound on the allow-list's matching, which
    /// recurses once per segment (CISO review: a 16k-segment target overflowed the stack).</summary>
    public const int MaxLength = 1024;
    public const int MaxSegments = 128;

    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$",
    };

    [GeneratedRegex(@"~\d")]
    private static partial Regex ShortName();

    /// <summary>
    /// <paramref name="raw"/> as <c>C:\a\b</c> (upper-case drive, backslashes, no empty or
    /// dot segments), or a refusal. Refused: UNC and device paths (<c>\\server</c>,
    /// <c>\\?\</c>, <c>\\.\</c>), anything not drive-absolute, a colon past the drive (an
    /// alternate data stream), a <c>..</c> segment, device names (<c>CON</c>, <c>COM1</c>,
    /// <c>nul.txt</c>...), 8.3 short names (<c>PROGRA~1</c>), a segment ending in a dot or a
    /// space, and the characters Windows does not allow in a name.
    /// </summary>
    public static bool TryNormalise(string? raw, out string normal, out string? refusal)
    {
        normal = "";
        refusal = Check(raw, out var segments);
        if (refusal is not null) return false;
        normal = segments[0] + "\\" + string.Join('\\', segments.Skip(1));
        return true;
    }

    /// <summary>The segments of a normalised path: the drive ("C:") first.</summary>
    public static IReadOnlyList<string> Segments(string normal) =>
        normal.Split('\\', StringSplitOptions.RemoveEmptyEntries);

    private static string? Check(string? raw, out List<string> segments)
    {
        segments = [];
        if (string.IsNullOrEmpty(raw)) return "an empty path";
        if (raw.Length > MaxLength) return "a path that is too long";
        foreach (var c in raw)
        {
            if (c < 0x20 || c is '<' or '>' or '"' or '|' or '?' or '*' or (char)0x7f) return "a character Windows does not allow in a path";
        }
        var p = raw.Replace('/', '\\');
        if (p.StartsWith('\\')) return "a network or device path";
        if (p.Length < 3 || !char.IsAsciiLetter(p[0]) || p[1] != ':' || p[2] != '\\') return "a path that is not on a drive";
        if (p.IndexOf(':', 2) >= 0) return "an alternate data stream";
        segments.Add(char.ToUpperInvariant(p[0]) + ":");
        foreach (var seg in p[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".") continue;
            if (seg == "..") return "a '..' segment";
            if (seg.EndsWith('.') || seg.EndsWith(' ')) return "a name ending in a dot or a space";
            var stem = seg.Split('.')[0].TrimEnd(' ');
            if (DeviceNames.Contains(stem) || IsNumberedDevice(stem)) return "a device name";
            if (ShortName().IsMatch(seg)) return "a short (8.3) name";
            segments.Add(seg);
            if (segments.Count > MaxSegments) return "a path that is too deep";
        }
        return null;
    }

    // COM1-COM9 and LPT1-LPT9, and the superscript digits Windows also treats as devices.
    private static bool IsNumberedDevice(string stem) =>
        stem.Length == 4
        && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
        && (char.IsAsciiDigit(stem[3]) || stem[3] is '\u00b9' or '\u00b2' or '\u00b3');

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or inside it.
    /// Both normalised; compared case-insensitively, on a segment boundary.</summary>
    public static bool IsUnder(string path, string folder) =>
        string.Equals(path, folder, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    public static bool IsExecutable(string path)
    {
        var name = path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
        var dot = name.LastIndexOf('.');
        return dot >= 0 && ExecutableExtensions.Contains(name[dot..]);
    }

    /// <summary>The path with forward slashes: the form the shared segment rules read.</summary>
    public static string Slashed(string normal) => normal.Replace('\\', '/');
}
