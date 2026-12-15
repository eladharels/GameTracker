namespace GameTracker.Agent.Window;

/// <summary>The window's command line: --minimized (start in the tray, as at sign-in),
/// --data-dir, --ludusavi, --ludusavi-unpinned (development), --self-test &lt;folder&gt; (CI),
/// --uninstall [--quiet] [--remove-data] (Windows' "Installed apps" calls it, AG-6 part 2).</summary>
internal sealed record HostArgs(bool Minimized, string? DataDir, string? Ludusavi, bool Unpinned, string? SelfTest,
    bool Uninstall = false, bool Quiet = false, bool RemoveData = false)
{
    public static HostArgs Parse(string[] args)
    {
        bool minimized = false, unpinned = false, uninstall = false, quiet = false, removeData = false;
        string? dataDir = null, ludusavi = null, selfTest = null;
        for (var i = 0; i < args.Length; i++)
        {
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (args[i])
            {
                case "--minimized": minimized = true; break;
                case "--ludusavi-unpinned": unpinned = true; break;
                case "--data-dir": dataDir = Next(); break;
                case "--ludusavi": ludusavi = Next(); break;
                case "--self-test": selfTest = Next() ?? "."; break;
                case "--uninstall": uninstall = true; break;
                case "--quiet": quiet = true; break;
                case "--remove-data": removeData = true; break;
            }
        }
        return new HostArgs(minimized, dataDir, ludusavi, unpinned, selfTest, uninstall, quiet, removeData);
    }
}
