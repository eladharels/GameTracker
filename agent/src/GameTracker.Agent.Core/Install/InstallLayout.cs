namespace GameTracker.Agent.Install;

/// <summary>
/// Where the installer puts the agent (AG-6 part 2, the owner's Option B: an installer, no
/// auto-update). A per-user install that needs no administrator: the program in
/// %LOCALAPPDATA%\Programs, its Start Menu shortcut, and an "Apps &amp; features" entry under
/// HKCU. The agent's DATA folder (<see cref="Storage.AgentFiles.DefaultRoot"/>) is a separate
/// folder the installer never writes to, so an upgrade keeps the pairing and every setting.
/// </summary>
public sealed record InstallLayout(string ProgramDir, string ShortcutPath)
{
    /// <summary>The window: what the shortcut, "Start with Windows" and the uninstall entry run.</summary>
    public const string WindowExe = "GameTrackerAgent.exe";
    public const string CliExe = "gt-agent.exe";
    public const string LudusaviExe = "ludusavi.exe";

    /// <summary>The pinned Ludusavi manifest, shipped with the agent so an installed agent never
    /// depends on GitHub still serving the pinned commit (upstream squashes that history on
    /// every update). Next to ludusavi.exe; <see cref="Ludusavi.ManifestStore"/> uses it only
    /// when its hash is the pin's.</summary>
    public const string ManifestFile = "ludusavi-manifest.yaml";

    /// <summary>The payload's own version, written by the build (agent.yml) from the SAME
    /// build number as the setup. The installer refuses a payload whose version is not its
    /// own, so a setup can never register one version while installing another.</summary>
    public const string VersionFile = "version.txt";

    /// <summary>The files a payload must hold, or it is not this agent and nothing is installed.</summary>
    public static IReadOnlyList<string> RequiredFiles { get; } = [WindowExe, CliExe, LudusaviExe, ManifestFile, VersionFile];

    public const string DisplayName = "GameTracker Agent";
    public const string Publisher = "GameTracker";

    /// <summary>The uninstall entry, under HKEY_CURRENT_USER.</summary>
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\GameTrackerAgent";

    public string WindowPath => Path.Combine(ProgramDir, WindowExe);

    /// <summary>The command "Apps &amp; features" runs. The path is quoted (a path with spaces).</summary>
    public string UninstallCommand => $"\"{WindowPath}\" --uninstall";

    public static InstallLayout Default() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", DisplayName),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), DisplayName + ".lnk"));
}
