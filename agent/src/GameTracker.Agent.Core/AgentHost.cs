using GameTracker.Agent.Api;
using GameTracker.Agent.Games;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent;

/// <summary>
/// How a host builds the agent on this computer: the token store, the launchers' records,
/// the pinned Ludusavi. One copy, so the CLI and the window cannot wire it differently (one
/// running an unpinned Ludusavi, say).
/// </summary>
public static class AgentHost
{
    /// <summary>DPAPI on Windows; an owner-only file elsewhere (development and tests).</summary>
    public static ITokenStore TokenStore(AgentFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (OperatingSystem.IsWindows()) return new DpapiTokenStore(files.TokenPath);
        return new OwnerOnlyFileTokenStore(files.TokenPath);
    }

    public static WindowsRegistryReader? Registry() => OperatingSystem.IsWindows() ? new WindowsRegistryReader() : null;

    public static string? EpicManifests()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
    }

    /// <summary>ludusavi.exe next to the host's own executable.</summary>
    public static string DefaultLudusaviPath() =>
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ludusavi.exe" : "ludusavi");

    /// <summary>The pinned Ludusavi, with the pinned manifest taken from the installer's copy
    /// next to ludusavi.exe, or fetched over <paramref name="http"/> when that copy is missing
    /// or not the pin. <paramref name="unpinned"/> (development only) skips the EXE's hash;
    /// the manifest is pinned regardless. <paramref name="log"/> hears when the installed
    /// manifest was not used.</summary>
    public static LudusaviRunner Ludusavi(AgentFiles files, HttpClient http, string? exe = null, bool unpinned = false, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(http);
        string? pin = null;
        if (!unpinned)
        {
            var embedded = LudusaviPin.Embedded;
            pin = embedded.HasExeHash
                ? embedded.ExeSha256
                : throw new LudusaviException("This build has no pinned Ludusavi hash; use --ludusavi-unpinned for development.");
        }
        var exePath = Path.GetFullPath(exe ?? DefaultLudusaviPath());
        var bundled = Path.GetDirectoryName(exePath) is { } dir ? Path.Combine(dir, Install.InstallLayout.ManifestFile) : null;
        return new LudusaviRunner(exePath, files.LudusaviConfigDir, pin,
            new ManifestStore(http, LudusaviPin.Embedded.Manifest, files.LudusaviConfigDir, bundledPath: bundled, log: log));
    }

    /// <summary>The server client, or null when this computer is not paired.</summary>
    public static AgentApi? Api(HttpClient http, AgentSettings settings, ITokenStore tokens)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(tokens);
        var token = tokens.Load();
        if (token is null || settings.Server is null) return null;
        return new AgentApi(http, ServerAddress.Parse(settings.Server), token);
    }

    /// <summary>
    /// The command "Start with Windows" stores: the window, in the tray, on this data folder.
    /// The exe path is quoted (an unquoted path with spaces is how a planted C:\Program.exe
    /// gets started), and a folder's trailing backslash is dropped, because <c>\"</c> would
    /// read as an escaped quote and hand the agent a broken path at every sign-in. Null when
    /// this process is not GameTrackerAgent.exe itself (started through dotnet.exe, say):
    /// that command would not start the agent.
    /// </summary>
    public static string? StartupCommand(string? processPath, string? dataDir)
    {
        // Split on both separators: the rule must not depend on the OS it is tested on.
        if (processPath is null || !string.Equals(processPath[(processPath.LastIndexOfAny(['\\', '/']) + 1)..], "GameTrackerAgent.exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var command = $"\"{processPath}\" --minimized";
        if (dataDir is not null)
        {
            var dir = dataDir.TrimEnd('\\', '/');
            // A drive root keeps a path after the colon: "D:" alone means D's CURRENT folder.
            if (dir.EndsWith(':')) dir += "\\.";
            command += $" --data-dir \"{dir}\"";
        }
        return command;
    }

    /// <summary>Where both hosts write their Activity lines on disk: agent.log in the data
    /// folder, bounded and masked (<see cref="FileLog"/>). One factory, so the CLI and the
    /// window cannot drift (Architect N5).</summary>
    public static Action<string> FileLogSink(AgentFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var log = new FileLog(files.LogPath);
        return log.Write;
    }

    public static AgentService Service(AgentFiles files, ILudusavi ludusavi, Action<string>? log) =>
        new(files, ludusavi, Registry(), EpicManifests(), log);
}
