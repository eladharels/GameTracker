using System.Security.Cryptography;
using System.Text.Json;

namespace GameTracker.Agent.Ludusavi;

/// <summary>
/// The one Ludusavi build this agent runs (agent/ludusavi.json, embedded at build time).
/// CI downloads the release zip, checks <see cref="ZipSha256"/>, and bundles the exe; the
/// runner checks <see cref="ExeSha256"/> before every start, so a swapped binary in the
/// install folder is refused rather than run.
/// </summary>
public sealed record LudusaviPin(string Version, string ZipUrl, string ZipSha256, string ExeSha256, ManifestPin? Manifest = null)
{
    // Declared BEFORE Embedded: static initializers run in text order, and Load() reading a
    // still-null options field deserialized case-sensitively into an all-null pin.
    private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web);

    public static LudusaviPin Embedded { get; } = Load();

    private static LudusaviPin Load()
    {
        using var stream = typeof(LudusaviPin).Assembly.GetManifestResourceStream("ludusavi.json")
            ?? throw new InvalidOperationException("ludusavi.json is not embedded in the agent.");
        var pin = JsonSerializer.Deserialize<LudusaviPin>(stream, ReadOptions)
            ?? throw new InvalidOperationException("ludusavi.json is empty.");
        return pin;
    }

    /// <summary>True when the pin names a hash (a release build must).</summary>
    public bool HasExeHash => IsSha256(ExeSha256);

    /// <summary>64 lowercase hex digits, and not the all-zero placeholder an upgrade uses on
    /// its branch until CI prints the real value (agent/README.md).</summary>
    public static bool IsSha256(string? s) =>
        s is { Length: 64 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && s.Any(c => c != '0');

    /// <summary>40 lowercase hex digits (a git commit), and not all zeros.</summary>
    public static bool IsCommit(string? s) =>
        s is { Length: 40 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && s.Any(c => c != '0');

    public static string Sha256OfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Sha256Of(stream);
    }

    public static string Sha256Of(Stream stream) => Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
}

/// <summary>
/// The one Ludusavi manifest (its list of games and where their saves are) this agent uses:
/// one commit of the official ludusavi-manifest repository and the file's SHA-256 (CISO,
/// before AG-5: the manifest decides what a backup reads, and in AG-5 it is the restore
/// allow-list, SPIKE finding 7). Ludusavi is never allowed to download a manifest itself.
/// </summary>
public sealed record ManifestPin(string Commit, string Url, string Sha256)
{
    public const string RawPrefix = "https://raw.githubusercontent.com/mtkennerly/ludusavi-manifest/";
    public const string FilePath = "/data/manifest.yaml";

    /// <summary>The URL a pin for <paramref name="commit"/> must have: the official
    /// repository's raw file AT THAT COMMIT, never a branch.</summary>
    public static string UrlFor(string commit) => RawPrefix + commit + FilePath;

    /// <summary>True only for a real commit, a real hash, and the URL of that commit. The
    /// all-zero placeholder (an unpinned build, or an upgrade in progress) is refused.</summary>
    public bool IsPinned =>
        LudusaviPin.IsCommit(Commit) && LudusaviPin.IsSha256(Sha256) && string.Equals(Url, UrlFor(Commit), StringComparison.Ordinal);
}
