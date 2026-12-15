using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace GameTracker.Agent.Automation;

/// <summary>A running process: its id and the full path of its executable (null when
/// Windows would not say, for an elevated or protected process).</summary>
public sealed record RunningProcess(int Id, string? ExePath);

/// <summary>The processes running now. Behind an interface so the tests stub it, as they
/// stub Ludusavi.</summary>
public interface IProcessLister
{
    IReadOnlyList<RunningProcess> List();
}

/// <summary>
/// The processes of the CURRENT Windows session (the signed-in user's desktop; another
/// user's session and the services' session 0 are left out), by executable path only. The path comes from
/// QueryFullProcessImageNameW on a PROCESS_QUERY_LIMITED_INFORMATION handle: it asks the
/// kernel for the image name and never reads the process's memory, its modules or its
/// command line (Process.MainModule does read the target's memory, through its loader
/// data, so it is not used). No WMI. A process it cannot open is listed with no path.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProcessLister : IProcessLister
{
    private const uint QueryLimitedInformation = 0x1000;

    public IReadOnlyList<RunningProcess> List()
    {
        int session;
        using (var self = Process.GetCurrentProcess()) session = self.SessionId;
        var all = Process.GetProcesses();
        var list = new List<RunningProcess>(all.Length);
        foreach (var p in all)
        {
            try
            {
                if (p.SessionId != session) continue;
                list.Add(new RunningProcess(p.Id, ImagePath(p.Id)));
            }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception)
            {
                // Exited while being listed.
            }
            finally
            {
                p.Dispose();
            }
        }
        return list;
    }

    private static string? ImagePath(int pid)
    {
        if (pid <= 4) return null;   // the idle and System processes
        var handle = OpenProcess(QueryLimitedInformation, false, (uint)pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new char[1024];
            var size = (uint)buffer.Length;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] name, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>
/// Notices a game being played and then closed (AG-6 "after exit"). A game is RUNNING while
/// any process's executable is inside its install folder; when the last one has gone, the
/// game is backed up once, <see cref="Delay"/> later, so it can finish writing its saves. A
/// relaunch inside the delay cancels it (the backup waits for the next exit). Pure: the
/// caller passes the time, the processes and the games, so the tests need no clock.
/// </summary>
public sealed class AfterExitDetector
{
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromMinutes(2);

    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _exited = new(StringComparer.Ordinal);

    public TimeSpan Delay { get; init; } = DefaultDelay;

    /// <summary>Games running at the last look.</summary>
    public IReadOnlyCollection<string> Running => _running;

    /// <summary>
    /// One look. <paramref name="installDirs"/> maps a game's key to its install folder
    /// (only games that have one, and are worth backing up). Returns the keys whose backup is
    /// due now; each is returned once per exit.
    /// </summary>
    public IReadOnlyList<string> Observe(DateTimeOffset now, IEnumerable<RunningProcess> processes, IReadOnlyDictionary<string, string> installDirs)
    {
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentNullException.ThrowIfNull(installDirs);
        var folders = installDirs
            .Select(kv => (Key: kv.Key, Dir: Folder(kv.Value)))
            .Where(f => f.Dir is not null)
            .OrderByDescending(f => f.Dir!.Length)   // the deepest folder wins a nested pair
            .ToList();

        var runningNow = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in processes)
        {
            if (string.IsNullOrEmpty(p.ExePath)) continue;
            var exe = Normal(p.ExePath);
            foreach (var (key, dir) in folders)
            {
                if (exe.StartsWith(dir!, StringComparison.OrdinalIgnoreCase))
                {
                    runningNow.Add(key);
                    break;
                }
            }
        }

        foreach (var key in runningNow) _exited.Remove(key);                 // a relaunch cancels
        foreach (var key in _running.Where(k => !runningNow.Contains(k))) _exited[key] = now;
        _running.Clear();
        _running.UnionWith(runningNow);

        var due = new List<string>();
        foreach (var (key, at) in _exited.ToList())
        {
            if (!installDirs.ContainsKey(key))
            {
                _exited.Remove(key);   // no longer installed, or no longer has saves
                continue;
            }
            if (now - at >= Delay || now < at)   // a clock that went back does not hold it forever
            {
                _exited.Remove(key);
                due.Add(key);
            }
        }
        return due;
    }

    /// <summary>Forgets everything (the setting was turned off).</summary>
    public void Reset()
    {
        _running.Clear();
        _exited.Clear();
    }

    private static string Normal(string path) => path.Replace('/', '\\');

    /// <summary>The folder with one trailing separator, so "C:\Games\Doom" does not contain
    /// "C:\Games\Doom 2\doom2.exe". Null for a folder too broad to mean one game: a drive
    /// root, or one level under it ("C:\Games").</summary>
    internal static string? Folder(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        var d = Normal(dir.Trim()).TrimEnd('\\');
        if (d.StartsWith(@"\\", StringComparison.Ordinal)) return null;   // a network share
        var depth = d.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length;
        return depth < 3 ? null : d + "\\";
    }
}
