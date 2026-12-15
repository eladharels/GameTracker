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

    /// <summary>The pinned Ludusavi. <paramref name="unpinned"/> is for development only.</summary>
    public static LudusaviRunner Ludusavi(AgentFiles files, string? exe = null, bool unpinned = false)
    {
        ArgumentNullException.ThrowIfNull(files);
        string? pin = null;
        if (!unpinned)
        {
            var embedded = LudusaviPin.Embedded;
            pin = embedded.HasExeHash
                ? embedded.ExeSha256
                : throw new LudusaviException("This build has no pinned Ludusavi hash; use --ludusavi-unpinned for development.");
        }
        return new LudusaviRunner(exe ?? DefaultLudusaviPath(), files.LudusaviConfigDir, pin);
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

    public static AgentService Service(AgentFiles files, LudusaviRunner ludusavi, Action<string>? log) =>
        new(files, ludusavi, Registry(), EpicManifests(), log);
}
