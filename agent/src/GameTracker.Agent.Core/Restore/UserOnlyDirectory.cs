using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace GameTracker.Agent.Restore;

/// <summary>A new folder only the current user (and SYSTEM, on Windows) can open: where a
/// downloaded backup is unpacked before Ludusavi restores it (PLAN R5).</summary>
public static class UserOnlyDirectory
{
    public static string Create(string parent)
    {
        Directory.CreateDirectory(parent);
        var path = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
        {
            CreateWindows(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    [SupportedOSPlatform("windows")]
    private static void CreateWindows(string path)
    {
        var security = new DirectorySecurity();
        // Not inherited from the parent: exactly these two entries, for this folder and all in it.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var user = WindowsIdentity.GetCurrent().User ?? throw new IOException("The current user has no security identifier.");
        const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
    }
}
