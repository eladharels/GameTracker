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
    /// uninstaller has exited and released its own files), then deletes itself. Paths are our
    /// own layout's, inside double quotes, where only <c>%</c> is special in a batch file.</summary>
    internal static string RemovalScript(IReadOnlyList<string> folders)
    {
        var sb = new StringBuilder("@echo off\r\n");
        for (var i = 0; i < folders.Count; i++)
        {
            var path = folders[i].Replace("%", "%%", StringComparison.Ordinal);
            if (path.Contains('"', StringComparison.Ordinal)) throw new ArgumentException("A folder path holds a quote.", nameof(folders));
            sb.Append("for /l %%i in (1,1,60) do (\r\n")
              .Append(" rmdir /s /q \"").Append(path).Append("\" 2>nul\r\n")
              .Append(" if not exist \"").Append(path).Append("\" goto done").Append(i).Append("\r\n")
              .Append(" ping -n 2 127.0.0.1 >nul\r\n")
              .Append(")\r\n")
              .Append(":done").Append(i).Append("\r\n");
        }
        sb.Append("del \"%~f0\"\r\n");
        return sb.ToString();
    }
}
