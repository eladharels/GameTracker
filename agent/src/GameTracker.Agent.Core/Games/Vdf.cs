using System.Text;

namespace GameTracker.Agent.Games;

/// <summary>
/// A node of Valve's text KeyValues format (libraryfolders.vdf, appmanifest_*.acf):
/// either a string value or a map of children. Keys compare case-insensitively, as Steam's do.
/// </summary>
public sealed class VdfNode
{
    public string? Value { get; }
    public IReadOnlyDictionary<string, VdfNode> Children { get; }

    private VdfNode(string? value, Dictionary<string, VdfNode>? children)
    {
        Value = value;
        Children = children ?? new Dictionary<string, VdfNode>(StringComparer.OrdinalIgnoreCase);
    }

    internal static VdfNode Leaf(string value) => new(value, null);
    internal static VdfNode Map(Dictionary<string, VdfNode> children) => new(null, children);

    public VdfNode? this[string key] => Children.TryGetValue(key, out var n) ? n : null;

    public string? Str(string key) => this[key]?.Value;
}

/// <summary>
/// Parses Valve KeyValues text. These files come from the PC, not the server, but are still
/// input: the parser is bounded (depth, size) and never throws past <see cref="VdfException"/>.
/// </summary>
public static class Vdf
{
    private const int MaxDepth = 32;
    private const int MaxLength = 8 * 1024 * 1024;

    public static VdfNode Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxLength) throw new VdfException("The file is too large.");
        var pos = 0;
        var root = ParseMap(text, ref pos, 0, topLevel: true);
        return root;
    }

    private static VdfNode ParseMap(string s, ref int pos, int depth, bool topLevel)
    {
        if (depth > MaxDepth) throw new VdfException("The file is nested too deeply.");
        var children = new Dictionary<string, VdfNode>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            SkipTrivia(s, ref pos);
            if (pos >= s.Length)
            {
                if (topLevel) return VdfNode.Map(children);
                throw new VdfException("A '{' is never closed.");
            }
            if (s[pos] == '}')
            {
                if (topLevel) throw new VdfException("An unexpected '}'.");
                pos++;
                return VdfNode.Map(children);
            }
            var key = ReadString(s, ref pos);
            SkipTrivia(s, ref pos);
            if (pos >= s.Length) throw new VdfException($"'{key}' has no value.");
            VdfNode value;
            if (s[pos] == '{')
            {
                pos++;
                value = ParseMap(s, ref pos, depth + 1, topLevel: false);
            }
            else
            {
                value = VdfNode.Leaf(ReadString(s, ref pos));
            }
            // A repeated key keeps the first value (Steam's own behaviour for these files).
            children.TryAdd(key, value);
        }
    }

    private static void SkipTrivia(string s, ref int pos)
    {
        while (pos < s.Length)
        {
            if (char.IsWhiteSpace(s[pos])) { pos++; continue; }
            if (s[pos] == '/' && pos + 1 < s.Length && s[pos + 1] == '/')
            {
                while (pos < s.Length && s[pos] != '\n') pos++;
                continue;
            }
            // A conditional like [$WIN32] after a value: skipped.
            if (s[pos] == '[')
            {
                while (pos < s.Length && s[pos] != ']') pos++;
                pos++;
                continue;
            }
            break;
        }
    }

    private static string ReadString(string s, ref int pos)
    {
        var sb = new StringBuilder();
        if (s[pos] == '"')
        {
            pos++;
            while (true)
            {
                if (pos >= s.Length) throw new VdfException("A quoted string is never closed.");
                var c = s[pos++];
                if (c == '"') break;
                if (c == '\\' && pos < s.Length)
                {
                    var e = s[pos++];
                    sb.Append(e switch { 'n' => '\n', 't' => '\t', '\\' => '\\', '"' => '"', _ => e });
                    continue;
                }
                sb.Append(c);
            }
            return sb.ToString();
        }
        while (pos < s.Length && !char.IsWhiteSpace(s[pos]) && s[pos] is not ('{' or '}' or '"'))
        {
            sb.Append(s[pos++]);
        }
        if (sb.Length == 0) throw new VdfException($"Unexpected '{s[pos]}'.");
        return sb.ToString();
    }
}

public sealed class VdfException : Exception
{
    public VdfException(string message) : base(message) { }
    public VdfException() : this("The file is not valid KeyValues text.") { }
    public VdfException(string message, Exception inner) : base(message, inner) { }
}
