namespace GameTracker.Agent.Restore;

/// <summary>
/// Where a path really leads (PLAN R5, SPIKE "Open": junctions and symlinks). A restore
/// target under an allowed folder can still lead elsewhere when one of its existing
/// ancestors, or the file itself, is a junction or a symbolic link. An interface so the
/// tests can stand in for the file system on any OS.
/// </summary>
public interface IPathResolver
{
    /// <summary>The normalised path with every link on an EXISTING ancestor (and the file
    /// itself) followed; the parts that do not exist yet are appended unchanged. Throws
    /// <see cref="IOException"/> when a link cannot be followed.</summary>
    string Resolve(string normalPath);
}

/// <summary>
/// The real file system's links (Windows junctions and symbolic links). Fails CLOSED (CISO
/// review of AG-5): an existing entry is examined WITHOUT following it
/// (<see cref="File.GetAttributes(string)"/>), so a dangling link is seen as the link it is
/// rather than as "nothing here yet"; a link that leads to something that does not exist, and
/// a reparse point of a kind .NET cannot follow (its LinkTarget is null), both refuse. The one
/// exception is data that only LOOKS like a reparse point to Windows: OneDrive/cloud
/// placeholders and deduplicated files, which hold the file's own bytes and lead nowhere.
/// After every link the walk starts again from the place it leads, so links in the target's
/// own ancestors are followed too.
/// </summary>
public sealed class FileSystemPathResolver : IPathResolver
{
    private const int MaxLinks = 32;

    public string Resolve(string normalPath)
    {
        var segments = WinPath.Segments(normalPath).ToList();
        var links = 0;
        var i = 1;
        var current = segments[0] + "\\";
        while (i < segments.Count)
        {
            var candidate = current.TrimEnd('\\') + "\\" + segments[i];
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(candidate);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // Nothing further exists, not even a dangling link: the rest cannot be a link yet.
                return current.TrimEnd('\\') + "\\" + string.Join('\\', segments.Skip(i));
            }
            if (!attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                current = candidate;
                i++;
                continue;
            }
            FileSystemInfo info = attributes.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(candidate) : new FileInfo(candidate);
            if (info.LinkTarget is null)
            {
                if (ReparseTags.IsPlainData(candidate))
                {
                    current = candidate;
                    i++;
                    continue;
                }
                throw new IOException("A restore path goes through a link the agent cannot follow.");
            }
            if (++links > MaxLinks) throw new IOException("Too many links in a restore path.");
            var next = info.ResolveLinkTarget(returnFinalTarget: false)
                ?? throw new IOException("A link in a restore path leads nowhere.");
            if (!WinPath.TryNormalise(next.FullName, out var followed, out var why))
            {
                throw new IOException($"A link in a restore path leads to {why}.");
            }
            if (!Exists(followed)) throw new IOException("A link in a restore path leads to something that does not exist.");
            // Start again from where it leads: that place's own ancestors may be links.
            segments = [.. WinPath.Segments(followed), .. segments.Skip(i + 1)];
            current = segments[0] + "\\";
            i = 1;
        }
        return WinPath.TryNormalise(current, out var n, out _) ? n : current;
    }

    private static bool Exists(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }
}

/// <summary>A reparse point's tag, read without following it (FindFirstFileW reports it).</summary>
internal static class ReparseTags
{
    private const uint CloudMask = 0xFFFF0FFF;   // IO_REPARSE_TAG_CLOUD and CLOUD_1..CLOUD_F
    private const uint Cloud = 0x9000001A;
    private const uint Dedup = 0x80000013;

    /// <summary>True for a OneDrive/cloud placeholder or a deduplicated file: the reparse
    /// point is how Windows stores the data, not a way somewhere else.</summary>
    public static bool IsPlainData(string path) => Of(path) is { } tag && IsPlainData(tag);

    internal static bool IsPlainData(uint tag) => (tag & CloudMask) == Cloud || tag == Dedup;

    private static uint? Of(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var handle = NativeMethods.FindFirstFileW(path, out var data);
        if (handle == NativeMethods.InvalidHandle) return null;
        NativeMethods.FindClose(handle);
        return (data.FileAttributes & 0x400) != 0 ? data.Reserved0 : null;   // FILE_ATTRIBUTE_REPARSE_POINT
    }
}
