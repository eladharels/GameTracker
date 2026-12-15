using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using GameTracker.Agent.Automation;
using GameTracker.Agent.Storage;
using Microsoft.Win32;

namespace GameTracker.Agent.Install;

/// <summary>The real <see cref="IInstallSystem"/>: HKCU only, so nothing needs an administrator.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsInstallSystem : IInstallSystem
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "GameTracker Agent";   // the window's "Start with Windows"

    private readonly string _dataRoot;

    public WindowsInstallSystem(string? dataRoot = null) => _dataRoot = dataRoot ?? AgentFiles.DefaultRoot();

    public int CurrentProcessId => Environment.ProcessId;

    public Version? InstalledVersion()
    {
        using var key = Registry.CurrentUser.OpenSubKey(InstallLayout.UninstallKey);
        return Version.TryParse(key?.GetValue("DisplayVersion") as string, out var v) ? v : null;
    }

    public bool DataFolderInUse()
    {
        if (!Directory.Exists(_dataRoot)) return false;
        using var held = AgentLock.TryAcquire(new AgentFiles(_dataRoot));
        return held is null;
    }

    public IReadOnlyList<RunningProcess> Processes() => new WindowsProcessLister().List();

    public void WriteUninstallEntry(InstallLayout layout, Version version, long estimatedSizeKb)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(version);
        using var key = Registry.CurrentUser.CreateSubKey(InstallLayout.UninstallKey, writable: true);
        key.SetValue("DisplayName", InstallLayout.DisplayName, RegistryValueKind.String);
        key.SetValue("DisplayVersion", version.ToString(), RegistryValueKind.String);
        key.SetValue("Publisher", InstallLayout.Publisher, RegistryValueKind.String);
        key.SetValue("InstallLocation", layout.ProgramDir, RegistryValueKind.String);
        key.SetValue("DisplayIcon", layout.WindowPath, RegistryValueKind.String);
        key.SetValue("UninstallString", layout.UninstallCommand, RegistryValueKind.String);
        key.SetValue("QuietUninstallString", layout.UninstallCommand + " --quiet", RegistryValueKind.String);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, estimatedSizeKb), RegistryValueKind.DWord);
    }

    public void DeleteUninstallEntry() => Registry.CurrentUser.DeleteSubKeyTree(InstallLayout.UninstallKey, throwOnMissingSubKey: false);

    public void CreateShortcut(InstallLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        Directory.CreateDirectory(Path.GetDirectoryName(layout.ShortcutPath)!);
        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(layout.WindowPath);
            link.SetWorkingDirectory(layout.ProgramDir);
            link.SetDescription("Back up your game saves to GameTracker");
            link.SetIconLocation(layout.WindowPath, 0);
            ((IPersistFile)link).Save(layout.ShortcutPath, true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(link);
        }
    }

    public void DeleteShortcut(InstallLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (File.Exists(layout.ShortcutPath)) File.Delete(layout.ShortcutPath);
    }

    public void RemoveAutostartInto(string programDir)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key?.GetValue(RunValue) is string command && InstallCommands.StartsProgramIn(command, programDir))
        {
            key.DeleteValue(RunValue, throwOnMissingValue: false);
        }
    }

    public void ScheduleRemoval(IReadOnlyList<string> folders, int waitForPid)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var script = Path.Combine(Path.GetTempPath(), $"gametracker-agent-uninstall-{Guid.NewGuid():N}.cmd");
        File.WriteAllText(script, InstallCommands.RemovalScript(folders), new UTF8Encoding(false));
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        // /d: no AutoRun commands. /v:off: no delayed expansion, so "!" in a path is text
        // (InstallCommands.RemovalScript relies on it). /s: cmd strips the outer pair of quotes
        // and runs the rest as written, so the script's quoted path survives.
        var start = new ProcessStartInfo(cmd, $"/d /v:off /s /c \"\"{script}\"\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetTempPath(),
        };
        using var _ = Process.Start(start);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
