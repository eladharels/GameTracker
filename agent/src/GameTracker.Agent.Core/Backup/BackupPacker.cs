using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace GameTracker.Agent.Backup;

/// <summary>One game's backup, ready to upload.</summary>
public sealed record PackedBackup(string Path, long SizeBytes, string Sha256, string ZipSha256);

/// <summary>
/// SPIKE finding 4: Ludusavi writes `&lt;dir&gt;/&lt;game&gt;/mapping.yaml` plus one
/// `backup-*.zip`, and restores only a folder that has its mapping.yaml. The UPLOAD unit is
/// that pair, packed into one archive. Packing is deterministic (fixed entry order and
/// timestamps, no compression of an already-compressed zip), so the same backup always packs
/// to the same bytes and the same SHA-256.
/// </summary>
public static class BackupPacker
{
    public const long MaxUploadBytes = 1024L * 1024 * 1024; // services/saves.js: 1 GiB
    private static readonly DateTimeOffset FixedTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The folder Ludusavi made for <paramref name="title"/>: the sub-folder of
    /// <paramref name="backupDir"/> whose mapping.yaml names exactly that game. Ludusavi
    /// escapes characters in folder names, so the folder name alone is not trusted.</summary>
    public static string? FindGameFolder(string backupDir, string title)
    {
        if (!Directory.Exists(backupDir)) return null;
        foreach (var dir in Directory.EnumerateDirectories(backupDir))
        {
            var mapping = System.IO.Path.Combine(dir, "mapping.yaml");
            if (File.Exists(mapping) && string.Equals(MappingName(mapping), title, StringComparison.Ordinal))
            {
                return dir;
            }
        }
        return null;
    }

    /// <summary>The top-level `name:` of a mapping.yaml: plain, single- or double-quoted.</summary>
    internal static string? MappingName(string mappingPath)
    {
        foreach (var raw in File.ReadLines(mappingPath).Take(50))
        {
            if (!raw.StartsWith("name:", StringComparison.Ordinal)) continue;
            var v = raw["name:".Length..].Trim();
            if (v.Length >= 2 && v[0] == '\'' && v[^1] == '\'') return v[1..^1].Replace("''", "'", StringComparison.Ordinal);
            if (v.Length >= 2 && v[0] == '"' && v[^1] == '"') return UnescapeDoubleQuoted(v[1..^1]);
            return v;
        }
        return null;
    }

    private static string UnescapeDoubleQuoted(string s)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                var e = s[++i];
                sb.Append(e switch { 'n' => '\n', 't' => '\t', '"' => '"', '\\' => '\\', _ => e });
            }
            else
            {
                sb.Append(s[i]);
            }
        }
        return sb.ToString();
    }

    /// <summary>The newest backup zip in a game folder (with retention 1 there is one).</summary>
    public static string? NewestZip(string gameFolder) =>
        Directory.EnumerateFiles(gameFolder, "backup-*.zip").Order(StringComparer.Ordinal).LastOrDefault();

    public static PackedBackup Pack(string gameFolder, string outputPath)
    {
        var mapping = System.IO.Path.Combine(gameFolder, "mapping.yaml");
        var zip = NewestZip(gameFolder) ?? throw new FileNotFoundException("Ludusavi made no backup zip for this game.");
        if (!File.Exists(mapping)) throw new FileNotFoundException("Ludusavi's mapping.yaml is missing for this game.");
        var zipSha = Sha256(zip);

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outputPath)!);
        var temp = outputPath + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                Add(archive, mapping, "mapping.yaml");
                Add(archive, zip, System.IO.Path.GetFileName(zip));
            }
            File.Move(temp, outputPath, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
        var size = new FileInfo(outputPath).Length;
        if (size > MaxUploadBytes)
        {
            File.Delete(outputPath);
            throw new InvalidOperationException("This game's saves are larger than the 1 GB a backup may be.");
        }
        return new PackedBackup(outputPath, size, Sha256(outputPath), zipSha);
    }

    private static void Add(ZipArchive archive, string file, string name)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        entry.LastWriteTime = FixedTime;
        using var input = File.OpenRead(file);
        using var output = entry.Open();
        input.CopyTo(output);
    }

    public static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
