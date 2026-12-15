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

    /// <summary>Ludusavi's zip: no registry, and what it REALLY expands to is bounded (CISO
    /// review of AG-5). .NET's reader stops each entry at the size its header declares, so
    /// counting through it cannot see a header that understates a deflate entry, while
    /// Ludusavi's own unzip may write every byte. So the entries' raw data is located from the
    /// central directory and decompressed HERE, and the real bytes are counted against the
    /// declared size and the cap.</summary>
    private static void CheckInner(string zipPath)
    {
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            if (zip.Entries.Count > MaxInnerEntries) throw Unsafe("the backup holds too many files");
            foreach (var e in zip.Entries)
            {
                var leaf = e.FullName.Replace('\\', '/').TrimEnd('/');
                leaf = leaf[(leaf.LastIndexOf('/') + 1)..];
                if (leaf.Equals("registry.yaml", StringComparison.OrdinalIgnoreCase)) throw Unsafe("the backup holds registry entries");
            }
        }
        CountRealBytes(zipPath);
    }

    private static void CountRealBytes(string zipPath)
    {
        using var file = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var (count, cdOffset, cdSize) = EndOfCentralDirectory(file);
        if (count > MaxInnerEntries) throw Unsafe("the backup holds too many files");
        if (cdOffset + cdSize > file.Length) throw Unsafe("the backup's save archive is damaged");
        var cd = new byte[cdSize];
        file.Position = cdOffset;
        file.ReadExactly(cd);
        long declaredTotal = 0;
        long realTotal = 0;
        var buffer = new byte[81920];
        var at = 0;
        for (var n = 0; n < count; n++)
        {
            if (at + 46 > cd.Length || BitConverter.ToUInt32(cd, at) != 0x02014b50) throw Unsafe("the backup's save archive is damaged");
            var flags = BitConverter.ToUInt16(cd, at + 8);
            var method = BitConverter.ToUInt16(cd, at + 10);
            long compressed = BitConverter.ToUInt32(cd, at + 20);
            long declared = BitConverter.ToUInt32(cd, at + 24);
            int nameLen = BitConverter.ToUInt16(cd, at + 28), extraLen = BitConverter.ToUInt16(cd, at + 30), commentLen = BitConverter.ToUInt16(cd, at + 32);
            long local = BitConverter.ToUInt32(cd, at + 42);
            at += 46 + nameLen + extraLen + commentLen;
            if ((flags & 1) != 0) throw Unsafe("the backup's save archive is encrypted");
            if (compressed == 0xFFFFFFFF || declared == 0xFFFFFFFF || local == 0xFFFFFFFF) throw Unsafe("a file in the backup's saves is too large");
            if ((declaredTotal += declared) > MaxInnerBytes) throw Unsafe("the backup expands to more than a backup may");

            var header = new byte[30];
            if (local + 30 > file.Length) throw Unsafe("the backup's save archive is damaged");
            file.Position = local;
            file.ReadExactly(header);
            if (BitConverter.ToUInt32(header, 0) != 0x04034b50) throw Unsafe("the backup's save archive is damaged");
            var data = local + 30 + BitConverter.ToUInt16(header, 26) + BitConverter.ToUInt16(header, 28);
            if (data + compressed > file.Length) throw Unsafe("the backup's save archive is damaged");

            long real = 0;
            file.Position = data;
            using (var raw = new Window(file, compressed))
            using (Stream input = method switch
            {
                0 => raw,
                8 => new DeflateStream(raw, CompressionMode.Decompress, leaveOpen: true),
                _ => throw Unsafe("the backup's save archive uses a compression it should not"),
            })
            {
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    real += read;
                    if (real > declared) throw Unsafe("a file in the backup's saves is larger than it says");
                    if ((realTotal += read) > MaxInnerBytes) throw Unsafe("the backup expands to more than a backup may");
                }
            }
            if (real != declared) throw Unsafe("a file in the backup's saves is shorter than it says");
        }
    }

    /// <summary>The entry count, offset and size of the central directory. ZIP64 is refused:
    /// a save archive never needs 65,535 files or 4 GB in one file.</summary>
    private static (int Count, long Offset, long Size) EndOfCentralDirectory(FileStream file)
    {
        var tail = (int)Math.Min(file.Length, 22 + 65535);
        var buf = new byte[tail];
        file.Position = file.Length - tail;
        file.ReadExactly(buf);
        for (var i = tail - 22; i >= 0; i--)
        {
            if (BitConverter.ToUInt32(buf, i) != 0x06054b50) continue;
            int count = BitConverter.ToUInt16(buf, i + 10);
            long size = BitConverter.ToUInt32(buf, i + 12);
            long offset = BitConverter.ToUInt32(buf, i + 16);
            if (count == 0xFFFF || size == 0xFFFFFFFF || offset == 0xFFFFFFFF) throw Unsafe("the backup's save archive is too large");
            return (count, offset, size);
        }
        throw Unsafe("the backup's save archive is damaged");
    }

    /// <summary>Reads at most <c>length</c> bytes from the stream's current position: a deflate
    /// stream that never ends cannot read past its own entry.</summary>
    private sealed class Window(Stream inner, long length) : Stream
    {
        private long _left = length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_left <= 0) return 0;
            var n = inner.Read(buffer, offset, (int)Math.Min(count, _left));
            _left -= n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static RestoreFailedException Unsafe(string why, Exception? inner = null) =>
        inner is null
            ? new RestoreFailedException(CommandErrors.UnsafeArchive, $"This backup was refused: {why}.")
            : new RestoreFailedException(CommandErrors.UnsafeArchive, $"This backup was refused: {why}.", inner);
}
