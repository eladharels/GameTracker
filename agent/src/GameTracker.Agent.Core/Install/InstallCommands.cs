using System.Text;

namespace GameTracker.Agent.Install;

/// <summary>The two strings <see cref="WindowsInstallSystem"/> builds from paths, kept apart
/// from it (it is Windows-only) so the tests on Linux can pin them.</summary>
internal static class InstallCommands
{
    /// <summary>True when the Run command (a quoted exe, as <see cref="AgentHost.StartupCommand"/>
    /// writes it) starts a program inside <paramref name="programDir"/>.</summary>
    internal static bool StartsProgramIn(string command, string programDir)
    {
        if (!command.StartsWith('"')) return false;
        var end = command.IndexOf('"', 1);
        if (end < 0) return false;
        var exe = command[1..end];
        var dir = Path.TrimEndingDirectorySeparator(programDir) + "\\";
        return exe.StartsWith(dir, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A batch file that retries each removal for about a minute (until the
    /// uninstaller has exited and released its own files), then deletes itself.
    /// <para>Only <c>%</c> is special inside double quotes when delayed expansion is off (the
    /// script is started with <c>/v:off</c>, so <c>!</c> is plain text). Each <c>%</c> is
    /// doubled, which the batch parser turns back into ONE literal <c>%</c> and never expands
    /// again. There is no FOR loop: a FOR variable (<c>%%i</c>) is substituted AFTER that
    /// step, so a path holding <c>%i</c> would have been rewritten by the loop (CISO review).
    /// The retry is a label and a counter instead. A quote or a control character in a path
    /// is refused outright.</para></summary>
    internal static string RemovalScript(IReadOnlyList<string> folders)
    {
        var sb = new StringBuilder("@echo off\r\n");
        for (var i = 0; i < folders.Count; i++)
        {
            var raw = folders[i];
            if (raw.Contains('"', StringComparison.Ordinal) || raw.Any(char.IsControl))
            {
                throw new ArgumentException("A folder path holds a quote or a control character.", nameof(folders));
            }
            var path = raw.Replace("%", "%%", StringComparison.Ordinal);
            sb.Append("set gt_try=0\r\n")
              .Append(":retry").Append(i).Append("\r\n")
              .Append("rmdir /s /q \"").Append(path).Append("\" 2>nul\r\n")
              .Append("if not exist \"").Append(path).Append("\" goto done").Append(i).Append("\r\n")
              .Append("set /a gt_try+=1\r\n")
              .Append("if %gt_try% geq 60 goto done").Append(i).Append("\r\n")
              .Append("ping -n 2 127.0.0.1 >nul\r\n")
              .Append("goto retry").Append(i).Append("\r\n")
              .Append(":done").Append(i).Append("\r\n");
        }
        sb.Append("del \"%~f0\"\r\n");
        return sb.ToString();
    }
}
