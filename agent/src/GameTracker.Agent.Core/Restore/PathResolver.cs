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

/// <summary>The real file system's links (Windows junctions and symbolic links).</summary>
public sealed class FileSystemPathResolver : IPathResolver
{
    private const int MaxLinks = 32;

    public string Resolve(string normalPath)
    {
        var segments = WinPath.Segments(normalPath);
        var current = segments[0] + "\\";
        var links = 0;
        for (var i = 1; i < segments.Count; i++)
        {
            var candidate = current.TrimEnd('\\') + "\\" + segments[i];
            FileSystemInfo? info = Directory.Exists(candidate) ? new DirectoryInfo(candidate)
                : File.Exists(candidate) ? new FileInfo(candidate)
                : null;
            if (info is null)
            {
                // Nothing further exists: the rest cannot be a link yet.
                return current.TrimEnd('\\') + "\\" + string.Join('\\', segments.Skip(i));
            }
            if (info.LinkTarget is not null)
            {
                if (++links > MaxLinks) throw new IOException("Too many links in a restore path.");
                var final = info.ResolveLinkTarget(returnFinalTarget: true)
                    ?? throw new IOException("A link in a restore path leads nowhere.");
                if (!WinPath.TryNormalise(final.FullName, out var followed, out var why))
                {
                    throw new IOException($"A link in a restore path leads to {why}.");
                }
                current = followed;
                continue;
            }
            current = candidate;
        }
        return WinPath.TryNormalise(current, out var n, out _) ? n : current;
    }
}
