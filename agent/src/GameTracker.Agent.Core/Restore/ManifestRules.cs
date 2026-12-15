using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameTracker.Agent.Restore;

/// <summary>
/// The rules in agent/manifest-rules.json, embedded at build time: which manifest save
/// locations a restore may never write to, and which places no restore target may be in.
/// ONE copy, read the same way by agent/ci/audit-manifest.js (every regex, case-insensitive).
/// </summary>
public sealed class ManifestRules
{
    public sealed record Rule(string Id, Regex Pattern);

    public IReadOnlyList<Rule> EntryRules { get; }
    public IReadOnlyList<Rule> SegmentRules { get; }
    public IReadOnlyList<string> DropExamples { get; }
    public IReadOnlyList<string> KeepExamples { get; }

    private ManifestRules(IReadOnlyList<Rule> entry, IReadOnlyList<Rule> segment, IReadOnlyList<string> drop, IReadOnlyList<string> keep)
    {
        EntryRules = entry;
        SegmentRules = segment;
        DropExamples = drop;
        KeepExamples = keep;
    }

    private static readonly Lazy<ManifestRules> EmbeddedRules = new(() =>
    {
        using var stream = typeof(ManifestRules).Assembly.GetManifestResourceStream("manifest-rules.json")
            ?? throw new InvalidOperationException("This build has no manifest-rules.json.");
        return Parse(stream);
    });

    public static ManifestRules Embedded => EmbeddedRules.Value;

    internal static ManifestRules Parse(Stream json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        static List<Rule> Rules(JsonElement list) => list.EnumerateArray()
            .Select(r => new Rule(r.GetProperty("id").GetString()!,
                new Regex(r.GetProperty("regex").GetString()!, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))))
            .ToList();
        static List<string> Strings(JsonElement list) => list.EnumerateArray().Select(e => e.GetString()!).ToList();
        var examples = root.GetProperty("examples");
        return new ManifestRules(Rules(root.GetProperty("entryRules")), Rules(root.GetProperty("segmentRules")),
            Strings(examples.GetProperty("drop")), Strings(examples.GetProperty("keep")));
    }

    /// <summary>The first rule that drops this manifest path, or null when it may be used.</summary>
    public string? DropReason(string manifestPath)
    {
        foreach (var r in EntryRules.Concat(SegmentRules))
        {
            if (r.Pattern.IsMatch(manifestPath)) return r.Id;
        }
        return null;
    }

    /// <summary>The first segment rule a restore target (normalised) breaks, or null.</summary>
    public string? TargetRefusal(string normalTarget)
    {
        var slashed = WinPath.Slashed(normalTarget);
        foreach (var r in SegmentRules)
        {
            if (r.Pattern.IsMatch(slashed)) return r.Id;
        }
        return null;
    }
}
