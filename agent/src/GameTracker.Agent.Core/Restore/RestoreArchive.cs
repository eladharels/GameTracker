using System.IO.Compression;
using System.Text.RegularExpressions;
using GameTracker.Agent.Api;
using GameTracker.Agent.Backup;

namespace GameTracker.Agent.Restore;

/// <summary>
/// Opens a downloaded backup (the archive <see cref="BackupPacker"/> made: mapping.yaml plus
/// Ludusavi's one backup zip) into a staging folder Ludusavi can restore from (PLAN R5):
/// plain entry names only (no folder, no traversal), at most a handful of entries, and no
/// more bytes than the server recorded for the backup. Ludusavi's own zip is not extracted
/// (Ludusavi reads it), but it is opened to refuse a registry.yaml and to bound its size.
/// Every refusal is <see cref="CommandErrors.UnsafeArchive"/>.
/// </summary>
public static partial class RestoreArchive
{
    public const int MaxOuterEntries = 4;
    public const long MaxMappingBytes = 4L * 1024 * 1024;
    public const int MaxInnerEntries = 100_000;
    /// <summary>What Ludusavi's zip may expand to: saves are compressible, a bomb is not a save.</summary>
    public const long MaxInnerBytes = 8L * 1024 * 1024 * 1024;

    [GeneratedRegex(@"^backup-[0-9A-Za-z_-]{1,64}\.zip$")]
    private static partial Regex BackupZipName();

    /// <summary>What was staged: the game mapping.yaml names.</summary>
    public sealed record Staged(string GameName, string MappingPath, string ZipPath);

    public static Staged Unpack(string archivePath, string gameFolder, long maxBytes)
    {
        try
        {
            return UnpackChecked(archivePath, gameFolder, maxBytes);
        }
        catch (InvalidDataException e)
        {
            throw Unsafe($"the backup is not a readable archive ({e.Message})", e);
        }
    }

    private static Staged UnpackChecked(string archivePath, string gameFolder, long maxBytes)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        if (zip.Entries.Count > MaxOuterEntries) throw Unsafe("the backup holds more files than a backup does");
        ZipArchiveEntry? mapping = null;
        ZipArchiveEntry? inner = null;
        long total = 0;
        foreach (var e in zip.Entries)
        {
            var name = e.FullName;
            if (name.Length is 0 or > 100 || name.IndexOfAny(['/', '\\', ':']) >= 0 || name is "." or ".."
                || name.Any(char.IsControl))
            {
                throw Unsafe("the backup holds a file outside its own folder");
            }
            if (name.Equals("registry.yaml", StringComparison.OrdinalIgnoreCase)) throw Unsafe("the backup holds registry entries");
            if (e.Length < 0 || (total += e.Length) > maxBytes) throw Unsafe("the backup is larger than the server recorded");
            if (name == "mapping.yaml" && mapping is null) mapping = e;
            else if (BackupZipName().IsMatch(name) && inner is null) inner = e;
            else throw Unsafe($"the backup holds an unexpected file");
        }
        if (mapping is null || inner is null) throw Unsafe("the backup is missing Ludusavi's mapping.yaml or its backup zip");
        if (mapping.Length > MaxMappingBytes) throw Unsafe("the backup's mapping.yaml is too large");

        Directory.CreateDirectory(gameFolder);
        var mappingPath = Path.Combine(gameFolder, "mapping.yaml");
        var zipPath = Path.Combine(gameFolder, inner.FullName);
        Extract(mapping, mappingPath);
        Extract(inner, zipPath);
        CheckInner(zipPath);

        var game = BackupPacker.MappingName(mappingPath);
        if (string.IsNullOrEmpty(game)) throw Unsafe("the backup's mapping.yaml names no game");
        return new Staged(game, mappingPath, zipPath);
    }

    /// <summary>Copies exactly the entry's declared length and no more: a header that
    /// understates its data cannot write past what was counted.</summary>
    private static void Extract(ZipArchiveEntry entry, string path)
    {
        using var input = entry.Open();
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long left = entry.Length;
        int read;
        while ((read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, left + 1))) > 0)
        {
            left -= read;
            if (left < 0) throw Unsafe("a file in the backup is larger than it says");
            output.Write(buffer, 0, read);
        }
        if (left != 0) throw Unsafe("a file in the backup is shorter than it says");
    }

    private static void CheckInner(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        if (zip.Entries.Count > MaxInnerEntries) throw Unsafe("the backup holds too many files");
        long total = 0;
        foreach (var e in zip.Entries)
        {
            var leaf = e.FullName.Replace('\\', '/').TrimEnd('/');
            leaf = leaf[(leaf.LastIndexOf('/') + 1)..];
            if (leaf.Equals("registry.yaml", StringComparison.OrdinalIgnoreCase)) throw Unsafe("the backup holds registry entries");
            if (e.Length < 0 || (total += e.Length) > MaxInnerBytes) throw Unsafe("the backup expands to more than a backup may");
        }
    }

    private static RestoreFailedException Unsafe(string why, Exception? inner = null) =>
        inner is null
            ? new RestoreFailedException(CommandErrors.UnsafeArchive, $"This backup was refused: {why}.")
            : new RestoreFailedException(CommandErrors.UnsafeArchive, $"This backup was refused: {why}.", inner);
}
