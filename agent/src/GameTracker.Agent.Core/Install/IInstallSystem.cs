using GameTracker.Agent.Automation;

namespace GameTracker.Agent.Install;

/// <summary>
/// What the installer needs from Windows: the registry, the Start Menu, the process table and
/// a removal that runs after this process has exited. Behind an interface so every rule in
/// <see cref="Installer"/> is tested on Linux; <see cref="WindowsInstallSystem"/> is the real one,
/// driven end to end by agent.yml.
/// </summary>
public interface IInstallSystem
{
    /// <summary>The version the uninstall entry records, or null when nothing is installed.</summary>
    Version? InstalledVersion();

    /// <summary>True when an agent holds the default data folder's lock (the window, or
    /// <c>gt-agent run</c>, wherever it was started from).</summary>
    bool DataFolderInUse();

    /// <summary>This Windows session's processes, with their executable paths.</summary>
    IReadOnlyList<RunningProcess> Processes();

    int CurrentProcessId { get; }

    void WriteUninstallEntry(InstallLayout layout, Version version, long estimatedSizeKb);

    void DeleteUninstallEntry();

    void CreateShortcut(InstallLayout layout);

    void DeleteShortcut(InstallLayout layout);

    /// <summary>Removes "Start with Windows" when it starts a program inside <paramref name="programDir"/>.</summary>
    void RemoveAutostartInto(string programDir);

    /// <summary>Deletes the folders once process <paramref name="waitForPid"/> has exited: a
    /// running program cannot delete the folder it runs from.</summary>
    void ScheduleRemoval(IReadOnlyList<string> folders, int waitForPid);
}
