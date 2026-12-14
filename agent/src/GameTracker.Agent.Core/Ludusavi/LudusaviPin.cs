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
    public static LudusaviPin Embedded { get; } = Load();

    private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web);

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

    public static bool IsSha256(string? s) =>
        s is { Length: 64 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static string Sha256OfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
