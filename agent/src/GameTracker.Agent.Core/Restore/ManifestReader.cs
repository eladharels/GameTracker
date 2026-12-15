using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace GameTracker.Agent.Restore;

/// <summary>
/// Reads ONE game's entry from the pinned Ludusavi manifest (CISO, AG-5: the allow-list comes
/// from the pinned file itself, never from what Ludusavi reports after merging). The file is
/// ~18 MB, so it is read as a stream of YAML events and every other game is skipped without
/// being built. Anything but the documented shape (an anchor, a tag, a sequence where a map
/// belongs) is refused: the file is pinned by hash, so a surprise is a defect, not data.
/// </summary>
public static class ManifestReader
{
    /// <summary>The entry for <paramref name="title"/>, or null when the manifest has none.
    /// Throws <see cref="InvalidDataException"/> when the file is not the documented shape.</summary>
    public static ManifestGame? Read(TextReader yaml, string title)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentNullException.ThrowIfNull(title);
        try
        {
            var parser = new Parser(yaml);
            parser.Consume<StreamStart>();
            parser.Consume<DocumentStart>();
            parser.Consume<MappingStart>();
            ManifestGame? found = null;
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                var key = Key(parser);
                if (found is null && string.Equals(key, title, StringComparison.Ordinal))
                {
                    found = ReadGame(parser);
                }
                else
                {
                    parser.SkipThisAndNestedEvents();
                }
            }
            return found;
        }
        catch (YamlException e)
        {
            throw new InvalidDataException($"The game list is not in the expected format: {e.Message}", e);
        }
    }

    private static string Key(IParser parser)
    {
        var s = parser.Consume<Scalar>();
        if (!s.Anchor.IsEmpty || !s.Tag.IsEmpty) throw new InvalidDataException("The game list uses YAML features it never uses.");
        return s.Value;
    }

    private static ManifestGame ReadGame(IParser parser)
    {
        var files = new List<string>();
        var dirs = new List<string>();
        if (parser.TryConsume<Scalar>(out _)) return new ManifestGame(files, dirs);   // an empty entry
        parser.Consume<MappingStart>();
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            switch (Key(parser))
            {
                case "files":
                    if (parser.TryConsume<Scalar>(out _)) break;
                    parser.Consume<MappingStart>();
                    while (!parser.TryConsume<MappingEnd>(out _))
                    {
                        var path = Key(parser);
                        if (AppliesOnWindows(parser)) files.Add(path);
                    }
                    break;
                case "installDir":
                    if (parser.TryConsume<Scalar>(out _)) break;
                    parser.Consume<MappingStart>();
                    while (!parser.TryConsume<MappingEnd>(out _))
                    {
                        dirs.Add(Key(parser));
                        parser.SkipThisAndNestedEvents();
                    }
                    break;
                default:
                    parser.SkipThisAndNestedEvents();
                    break;
            }
        }
        return new ManifestGame(files, dirs);
    }

    /// <summary>Reads one file's constraints: it applies unless every `when` names another OS.</summary>
    private static bool AppliesOnWindows(IParser parser)
    {
        if (parser.TryConsume<Scalar>(out _)) return true;   // no constraints
        parser.Consume<MappingStart>();
        var whens = 0;
        var windows = false;
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            if (Key(parser) != "when")
            {
                parser.SkipThisAndNestedEvents();
                continue;
            }
            if (parser.TryConsume<Scalar>(out _)) continue;
            parser.Consume<SequenceStart>();
            while (!parser.TryConsume<SequenceEnd>(out _))
            {
                whens++;
                string? os = null;
                parser.Consume<MappingStart>();
                while (!parser.TryConsume<MappingEnd>(out _))
                {
                    if (Key(parser) == "os") os = parser.Consume<Scalar>().Value;
                    else parser.SkipThisAndNestedEvents();
                }
                if (os is null || os == "windows") windows = true;
            }
        }
        return whens == 0 || windows;
    }
}
