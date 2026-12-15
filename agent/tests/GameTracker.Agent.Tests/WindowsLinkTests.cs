using System.Diagnostics;
using GameTracker.Agent.Api;
using GameTracker.Agent.Restore;

namespace GameTracker.Agent.Tests;

/// <summary>A test that needs Windows: skipped elsewhere, RUN (and able to fail) on the
/// windows-latest job of agent.yml, whose `dotnet test` runs the whole solution.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Needs real Windows junctions and symbolic links (agent.yml runs it).";
    }
}

/// <summary>
/// The REAL link resolver against real junctions and symbolic links (CISO review of AG-5,
/// PLAN R5): the stub-based tests prove the guard uses what the resolver says, these prove
/// what the resolver says. The folders live under the test's own output folder, not %TEMP%,
/// whose path on a runner is an 8.3 short name (RUNNER~1) that WinPath refuses.
/// </summary>
public sealed class WindowsLinkTests : IDisposable
{
    private readonly string _root;
    private readonly KnownFolders _folders;

    public WindowsLinkTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "links-" + Guid.NewGuid().ToString("N")[..8]);
        var home = Path.Combine(_root, "Users", "bob");
        _folders = new KnownFolders(home, Path.Combine(home, "AppData", "Roaming"), Path.Combine(home, "AppData", "Local"),
            Path.Combine(home, "Documents"), Path.Combine(_root, "Users", "Public"), Path.Combine(_root, "ProgramData"),
            Path.Combine(_root, "Windows"), "bob");
        Directory.CreateDirectory(Path.Combine(_root, "Elsewhere"));
    }

    public void Dispose()
    {
        // Links first, so deleting never follows one out of the test folder.
        if (!Directory.Exists(_root)) return;
        foreach (var d in Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).OrderByDescending(p => p.Length))
        {
            try
            {
                var attributes = File.GetAttributes(d);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    if (attributes.HasFlag(FileAttributes.Directory)) Directory.Delete(d); else File.Delete(d);
                }
            }
            catch (IOException) { }
        }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Saves => Path.Combine(_folders.AppData, "EldenRing", "76561198000000000");

    private static void Junction(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"mklink /J failed: {p.StandardError.ReadToEnd()}");
    }

    private string? Refusal(string target)
    {
        var rules = ManifestRules.Embedded;
        var game = ManifestReader.Read(new StringReader(RestoreFixture.Manifest), RestoreFixture.Title);
        var resolver = new FileSystemPathResolver();
        var guard = new RestoreGuard(rules,
            AllowList.Build(rules, game, _folders, [], []),
            AllowList.Build(rules, game, _folders, [], [], resolver.Resolve),
            resolver, _folders.WindowsDir);
        try
        {
            guard.Check(RestoreFixture.Preview(target), RestoreFixture.Title);
            return null;
        }
        catch (RestoreFailedException e)
        {
            Assert.Equal(CommandErrors.UnsafeArchive, e.ErrorCode);
            return e.Message;
        }
    }

    [WindowsFact]
    public void A_plain_save_folder_is_allowed()
    {
        Directory.CreateDirectory(Saves);
        Assert.Null(Refusal(Path.Combine(Saves, "ER0000.sl2")));
    }

    [WindowsFact]
    public void A_junction_inside_the_save_folder_that_leads_outside_is_refused()
    {
        Junction(Path.Combine(Saves, "sub"), Path.Combine(_root, "Elsewhere"));
        var why = Refusal(Path.Combine(Saves, "sub", "x.sl2"));
        Assert.NotNull(why);
        Assert.Contains("leads through a link", why, StringComparison.Ordinal);
    }

    [WindowsFact]
    public void A_profile_folder_that_is_a_junction_is_allowed()
    {
        // AppData moved elsewhere: the allowed folders are followed the same way.
        var moved = Path.Combine(_root, "Profiles", "bob", "AppData");
        Directory.CreateDirectory(Path.Combine(moved, "Roaming", "EldenRing", "76561198000000000"));
        Junction(Path.Combine(_folders.Home, "AppData"), moved);
        Assert.Null(Refusal(Path.Combine(Saves, "ER0000.sl2")));
    }

    [WindowsFact]
    public void A_dangling_directory_junction_is_refused()
    {
        Junction(Path.Combine(Saves, "sub"), Path.Combine(_root, "Gone"));   // Gone never exists
        Assert.NotNull(Refusal(Path.Combine(Saves, "sub", "x.sl2")));
    }

    [WindowsFact]
    public void A_dangling_file_symlink_as_the_save_file_is_refused()
    {
        // Writing the save would follow the link and create the file where it points.
        Directory.CreateDirectory(Saves);
        File.CreateSymbolicLink(Path.Combine(Saves, "ER0000.sl2"), Path.Combine(_root, "Elsewhere", "planted.txt"));
        Assert.NotNull(Refusal(Path.Combine(Saves, "ER0000.sl2")));
    }

    [WindowsFact]
    public void A_file_symlink_to_a_file_outside_is_refused()
    {
        Directory.CreateDirectory(Saves);
        var outside = Path.Combine(_root, "Elsewhere", "real.txt");
        File.WriteAllText(outside, "x");
        File.CreateSymbolicLink(Path.Combine(Saves, "ER0000.sl2"), outside);
        Assert.NotNull(Refusal(Path.Combine(Saves, "ER0000.sl2")));
    }
}
