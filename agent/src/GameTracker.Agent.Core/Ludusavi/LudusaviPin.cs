using System.Security.Cryptography;
using System.Text.Json;

namespace GameTracker.Agent.Ludusavi;

/// <summary>
/// The one Ludusavi build this agent runs (agent/ludusavi.json, embedded at build time).
/// CI downloads the release zip, checks <see cref="ZipSha256"/>, and bundles the exe; the
/// runner checks <see cref="ExeSha256"/> before every start, so a swapped binary in the
/// install folder is refused rather than run.
/// </summary>
public sealed record LudusaviPin(string Version, string ZipUrl, string ZipSha256, string ExeSha256)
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

    public static string Sha256OfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Sha256Of(stream);
    }

    public static string Sha256Of(Stream stream) => Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
}
