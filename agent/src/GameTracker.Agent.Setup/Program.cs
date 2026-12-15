using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using GameTracker.Agent.Install;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Presentation;
using GameTracker.Agent.Updates;

namespace GameTracker.Agent.Setup;

/// <summary>
/// GameTrackerAgentSetup.exe, published as /download/gametracker-agent.exe. Asks, installs for
/// this Windows user, says what happened. <c>--quiet</c> asks nothing and answers with an exit
/// code alone (CI): 0 installed, 2 usage, 3 no payload, 10 a newer version is installed,
/// 11 the agent is running, 12 a damaged payload, 13 cancelled, 1 anything else.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Program
{
    private const int Ok = 0, Failed = 1, Usage = 2, NoPayload = 3, Downgrade = 10, Running = 11, Damaged = 12, Cancelled = 13;

    [STAThread]
    private static int Main(string[] args)
    {
        var quiet = false;
        foreach (var a in args)
        {
            if (a is "--quiet") quiet = true;
            else return Usage;
        }
        try
        {
            using var payload = typeof(Program).Assembly.GetManifestResourceStream("payload.zip");
            if (payload is null)
            {
                if (!quiet) Show("This installer was built without the agent inside. Download it from GameTracker.", Icon.Error);
                return NoPayload;
            }
            var version = UpdateCheck.OwnVersion();
            var system = new WindowsInstallSystem();
            var layout = InstallLayout.Default();
            if (!quiet && !Ask(StatusText.InstallConfirm(version, system.InstalledVersion()))) return Cancelled;

            var result = Installer.Install(payload, version, layout, system, LudusaviPin.Embedded);
            if (!quiet)
            {
                if (result.Succeeded)
                {
                    if (Ask(StatusText.InstallResult(result) + "\n\nOpen it now?"))
                    {
                        using var _ = Process.Start(new ProcessStartInfo(layout.WindowPath) { UseShellExecute = false, WorkingDirectory = layout.ProgramDir });
                    }
                }
                else
                {
                    Show(StatusText.InstallResult(result), Icon.Warning);
                }
            }
            return result.Outcome switch
            {
                InstallOutcome.Downgrade => Downgrade,
                InstallOutcome.AgentRunning => Running,
                InstallOutcome.InvalidPayload => Damaged,
                _ => Ok,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or COMException)
        {
            if (!quiet) Show($"GameTracker Agent could not be installed: {e.Message}", Icon.Error);
            return Failed;
        }
    }

    private enum Icon : uint { Error = 0x10, Question = 0x20, Warning = 0x30, Information = 0x40 }

    private static bool Ask(string text) => NativeMethods.MessageBoxW(IntPtr.Zero, text, "GameTracker Agent", 0x4 /* MB_YESNO */ | (uint)Icon.Question) == 6 /* IDYES */;

    private static void Show(string text, Icon icon) => _ = NativeMethods.MessageBoxW(IntPtr.Zero, text, "GameTracker Agent", (uint)icon);
}

internal static class NativeMethods
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);
}
