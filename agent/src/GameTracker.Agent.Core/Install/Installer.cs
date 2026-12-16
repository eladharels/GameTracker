using System.IO.Compression;
using GameTracker.Agent.Ludusavi;

namespace GameTracker.Agent.Install;

public enum InstallOutcome
{
    Installed,
    Upgraded,
    Reinstalled,
    /// <summary>A newer version is installed; nothing was changed.</summary>
    Downgrade,
    /// <summary>The agent is running; nothing was changed.</summary>
    AgentRunning,
    /// <summary>The payload is not this agent (a file missing, a Ludusavi that is not the pin,
    /// an entry outside the folder); nothing was changed.</summary>
    InvalidPayload,
}

public sealed record InstallResult(InstallOutcome Outcome, Version Version, Version? Previous, string? Detail = null)
{
    public bool Succeeded => Outcome is InstallOutcome.Installed or InstallOutcome.Upgraded or InstallOutcome.Reinstalled;
}

public enum UninstallOutcome { Removed, AgentRunning }

/// <summary>
/// Installs and uninstalls the agent (AG-6 part 2). The rules, all of which hold before any
/// file is touched:
/// <list type="bullet">
/// <item>Never a downgrade: a version older than the installed one is refused. The same
/// version again is a repair.</item>
/// <item>Never under a running agent: the window or <c>gt-agent run</c> holding the data
/// folder, or any program started from the install folder. The person is asked to close it.</item>
/// <item>The payload is checked whole before it replaces anything: every entry stays inside
/// the staging folder, the size is counted (not trusted from the zip), every file in
/// <see cref="InstallLayout.RequiredFiles"/> is there, ludusavi.exe is the pinned build, and the
/// bundled manifest is the pinned one.</item>
/// <item>The swap is two renames in one parent folder; a failure puts the old install back.</item>
/// <item>The data folder (pairing, settings, log) is never written: an upgrade keeps it, and
/// an uninstall removes it only when asked.</item>
/// </list>
/// The installer never downloads anything, and the agent never runs an installer.
/// </summary>
public static class Installer
{
    public const long MaxPayloadBytes = 1L << 30;
    public const int MaxPayloadEntries = 5000;

    public static InstallResult Install(Stream payloadZip, Version version, InstallLayout layout, IInstallSystem system, LudusaviPin pin)
    {
        ArgumentNullException.ThrowIfNull(payloadZip);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(pin);

        var installed = system.InstalledVersion();
        if (installed is not null && installed > version)
        {
            return new InstallResult(InstallOutcome.Downgrade, version, installed);
        }
        if (AgentRunning(layout, system))
        {
            return new InstallResult(InstallOutcome.AgentRunning, version, installed);
        }

        var programDir = Path.GetFullPath(layout.ProgramDir);
        var parent = Path.GetDirectoryName(programDir) ?? throw new InvalidOperationException("The install folder has no parent.");
        var name = Path.GetFileName(programDir);
        Directory.CreateDirectory(parent);
        RemoveLeftovers(parent, name, programDir);

        var staging = Path.Combine(parent, $".{name}.new-{Guid.NewGuid():N}");
        long bytes;
        try
        {
            bytes = Extract(payloadZip, staging);
            var problem = Verify(staging, pin, version);
            if (problem is not null)
            {
                TryDelete(staging);
                return new InstallResult(InstallOutcome.InvalidPayload, version, installed, problem);
            }
        }
        catch (InvalidDataException e)
        {
            TryDelete(staging);
            return new InstallResult(InstallOutcome.InvalidPayload, version, installed, e.Message);
        }
        catch
        {
            TryDelete(staging);
            throw;
        }

        string? old = null;
        if (Directory.Exists(programDir))
        {
            old = Path.Combine(parent, $".{name}.old-{Guid.NewGuid():N}");
            try
            {
                Directory.Move(programDir, old);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A file in the install folder is open: something started from it is running.
                TryDelete(staging);
                return new InstallResult(InstallOutcome.AgentRunning, version, installed, e.Message);
            }
        }
        try
        {
            Directory.Move(staging, programDir);
        }
        catch (Exception e)
        {
            TryDelete(staging);
            if (old is null) throw;
            try
            {
                Directory.Move(old, programDir);
            }
            catch (Exception restore)
            {
                // Both the failure and the failed restore are reported: the first must not be
                // hidden by the second. The previous install is still whole, at `old`, and the
                // next run's RemoveLeftovers puts it back rather than deleting it.
                throw SwapAndRestoreFailed(e, restore, old);
            }
            throw;
        }
        if (old is not null) TryDelete(old);

        system.WriteUninstallEntry(layout, version, Math.Max(1, bytes / 1024));
        system.CreateShortcut(layout);
        var outcome = installed is null ? InstallOutcome.Installed
            : installed == version ? InstallOutcome.Reinstalled
            : InstallOutcome.Upgraded;
        return new InstallResult(outcome, version, installed);
    }

    /// <summary>Removes the program, its shortcut, its uninstall entry and "Start with
    /// Windows". The data folder goes only with <paramref name="dataFolder"/>.</summary>
    public static UninstallOutcome Uninstall(InstallLayout layout, IInstallSystem system, string? dataFolder = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(system);
        if (AgentRunning(layout, system)) return UninstallOutcome.AgentRunning;
        system.RemoveAutostartInto(layout.ProgramDir);
        system.DeleteShortcut(layout);
        system.DeleteUninstallEntry();
        var folders = new List<string> { Path.GetFullPath(layout.ProgramDir) };
        if (dataFolder is not null) folders.Add(Path.GetFullPath(dataFolder));
        system.ScheduleRemoval(folders, system.CurrentProcessId);
        return UninstallOutcome.Removed;
    }

    /// <summary>An agent holds the data folder, or a program from the install folder runs
    /// (other than this process: the uninstaller is the installed window itself).</summary>
    public static bool AgentRunning(InstallLayout layout, IInstallSystem system)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(system);
        if (system.DataFolderInUse()) return true;
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(layout.ProgramDir)) + Path.DirectorySeparatorChar;
        return system.Processes().Any(p => p.Id != system.CurrentProcessId && Inside(p.ExePath, dir));
    }

    private static bool Inside(string? exe, string dir)
    {
        if (string.IsNullOrEmpty(exe)) return false;
        try
        {
            return Path.GetFullPath(exe).StartsWith(dir, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Unpacks into a new folder. Every entry must stay inside it (no rooted path, no
    /// "..", no drive), and the bytes are COUNTED while copying: a zip's declared sizes are
    /// not trusted. Returns the bytes written.</summary>
    internal static long Extract(Stream payloadZip, string staging, long maxBytes = MaxPayloadBytes)
    {
        Directory.CreateDirectory(staging);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(staging)) + Path.DirectorySeparatorChar;
        using var zip = new ZipArchive(payloadZip, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > MaxPayloadEntries) throw new InvalidDataException("The installer's payload has too many files.");
        long total = 0;
        var buffer = new byte[81920];
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (name.Length == 0 || name.StartsWith('/') || name.Contains(':', StringComparison.Ordinal)
                || name.Split('/').Any(part => part is ".." or "."))
            {
                throw new InvalidDataException($"The installer's payload names a file outside its folder: {entry.FullName}");
            }
            var target = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"The installer's payload names a file outside its folder: {entry.FullName}");
            }
            if (name.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes) throw new InvalidDataException("The installer's payload is larger than 1 GiB.");
                output.Write(buffer, 0, read);
            }
        }
        return total;
    }

    /// <summary>The reason the unpacked payload is not this agent, or null.</summary>
    internal static string? Verify(string staging, LudusaviPin pin, Version version)
    {
        foreach (var file in InstallLayout.RequiredFiles)
        {
            if (!File.Exists(Path.Combine(staging, file))) return $"The installer's payload has no {file}.";
        }
        var text = File.ReadAllText(Path.Combine(staging, InstallLayout.VersionFile)).Trim();
        if (!Version.TryParse(text, out var payloadVersion) || payloadVersion != version)
        {
            return $"The installer's payload is version {text}, not {version}.";
        }
        if (!pin.HasExeHash) return "This build has no Ludusavi pin.";
        var hash = LudusaviPin.Sha256OfFile(Path.Combine(staging, InstallLayout.LudusaviExe));
        if (!string.Equals(hash, pin.ExeSha256, StringComparison.OrdinalIgnoreCase))
        {
            return "The installer's ludusavi.exe is not the pinned build.";
        }
        if (pin.Manifest is not { IsPinned: true } manifest) return "This build has no pinned game list.";
        var manifestHash = LudusaviPin.Sha256OfFile(Path.Combine(staging, InstallLayout.ManifestFile));
        return string.Equals(manifestHash, manifest.Sha256, StringComparison.OrdinalIgnoreCase)
            ? null
            : "The installer's game list is not the pinned one.";
    }

    // A staging or old folder an interrupted install left behind. When the install folder
    // itself is missing, an old-* folder is the ONLY copy of the program (an install stopped
    // between its two renames): it is moved back, never deleted (Architect review).
    private static void RemoveLeftovers(string parent, string name, string programDir)
    {
        var leftovers = Directory.EnumerateDirectories(parent, $".{name}.*")
            .Select(dir => (dir, suffix: Path.GetFileName(dir)[(name.Length + 2)..]))
            .Where(d => d.suffix.StartsWith("new-", StringComparison.Ordinal) || d.suffix.StartsWith("old-", StringComparison.Ordinal))
            .ToList();
        if (!Directory.Exists(programDir))
        {
            var only = leftovers.Where(d => d.suffix.StartsWith("old-", StringComparison.Ordinal))
                .OrderByDescending(d => Directory.GetLastWriteTimeUtc(d.dir)).FirstOrDefault();
            if (only.dir is not null)
            {
                Directory.Move(only.dir, programDir);
                leftovers.Remove(only);
            }
        }
        foreach (var (dir, _) in leftovers) TryDelete(dir);
    }

    // The error for a swap whose rollback failed too: it names both, keeps both (the ORIGINAL
    // first), and says where the previous version is (Architect review).
    internal static IOException SwapAndRestoreFailed(Exception original, Exception restore, string old) => new(
        $"The new version could not be put in place ({original.Message}), and the previous one could not be moved back ({restore.Message}). It is kept at {old}; running the installer again restores it.",
        new AggregateException(original, restore));

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the next install's RemoveLeftovers.
        }
    }
}
