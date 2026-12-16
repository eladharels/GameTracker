using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using GameTracker.Agent.Api;
using GameTracker.Agent.Automation;
using GameTracker.Agent.Install;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Presentation;
using GameTracker.Agent.Updates;

namespace GameTracker.Agent.Tests;

/// <summary>Windows, as the installer sees it, in memory: every rule of <see cref="Installer"/>
/// runs on Linux. agent.yml drives the real <see cref="WindowsInstallSystem"/> end to end.</summary>
internal sealed class FakeInstallSystem : IInstallSystem
{
    public Version? Installed { get; set; }
    public bool LockHeld { get; set; }
    public List<RunningProcess> Running { get; } = [];
    public int CurrentProcessId { get; set; } = 4242;
    public List<string> Calls { get; } = [];
    public List<string>? Scheduled { get; private set; }
    public int? ScheduledWaitFor { get; private set; }
    public long? SizeKb { get; private set; }

    public Version? InstalledVersion() => Installed;
    public bool DataFolderInUse() => LockHeld;
    public IReadOnlyList<RunningProcess> Processes() => Running;

    public void WriteUninstallEntry(InstallLayout layout, Version version, long estimatedSizeKb)
    {
        Calls.Add("entry " + version);
        Installed = version;
        SizeKb = estimatedSizeKb;
    }

    public void DeleteUninstallEntry() { Calls.Add("delete-entry"); Installed = null; }
    public void CreateShortcut(InstallLayout layout) => Calls.Add("shortcut");
    public void DeleteShortcut(InstallLayout layout) => Calls.Add("delete-shortcut");
    public void RemoveAutostartInto(string programDir) => Calls.Add("delete-autostart");

    public void ScheduleRemoval(IReadOnlyList<string> folders, int waitForPid)
    {
        Calls.Add("remove");
        Scheduled = [.. folders];
        ScheduledWaitFor = waitForPid;
    }
}

public sealed class InstallerTests : IDisposable
{
    private static readonly byte[] Ludusavi = Encoding.UTF8.GetBytes("pinned ludusavi build");
    private static readonly byte[] Manifest = Encoding.UTF8.GetBytes("Some Game:\n  files: {}\n");
    private const string ManifestCommit = "0123456789abcdef0123456789abcdef01234567";
    private static readonly LudusaviPin Pin = new("0.31.0", "https://example.invalid/l.zip", new string('a', 64),
        Convert.ToHexString(SHA256.HashData(Ludusavi)).ToLowerInvariant(),
        new ManifestPin(ManifestCommit, ManifestPin.UrlFor(ManifestCommit), Convert.ToHexString(SHA256.HashData(Manifest)).ToLowerInvariant()));

    private readonly TempDir _temp = new();
    private readonly InstallLayout _layout;
    private readonly FakeInstallSystem _system = new();

    public InstallerTests() =>
        _layout = new InstallLayout(_temp.Combine("Programs", "GameTracker Agent"), _temp.Combine("Start", "GameTracker Agent.lnk"));

    public void Dispose() => _temp.Dispose();

    private static MemoryStream Payload(Action<ZipArchive>? also = null, byte[]? ludusavi = null, string? omit = null, string marker = "v1", string? version = null, byte[]? manifest = null)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, byte[] bytes)
            {
                if (name == omit) return;
                using var s = zip.CreateEntry(name).Open();
                s.Write(bytes);
            }
            Add(InstallLayout.WindowExe, Encoding.UTF8.GetBytes("window " + marker));
            Add(InstallLayout.CliExe, Encoding.UTF8.GetBytes("cli " + marker));
            Add(InstallLayout.LudusaviExe, ludusavi ?? Ludusavi);
            Add(InstallLayout.ManifestFile, manifest ?? Manifest);
            // The version the test installs, as agent.yml writes it (with a line ending).
            Add(InstallLayout.VersionFile, Encoding.UTF8.GetBytes((version ?? "0.2.10") + "\r\n"));
            Add("runtimes/win-x64/native/thing.dll", Encoding.UTF8.GetBytes("native"));
            also?.Invoke(zip);
        }
        ms.Position = 0;
        return ms;
    }

    private InstallResult Install(string version, MemoryStream? payload = null, string marker = "v1") =>
        Installer.Install(payload ?? Payload(marker: marker, version: version), Version.Parse(version), _layout, _system, Pin);

    private string Program(string file) => Path.Combine(_layout.ProgramDir, file);

    [Fact]
    public void A_fresh_install_unpacks_the_programs_and_registers_them()
    {
        var r = Install("0.2.10");
        Assert.Equal(InstallOutcome.Installed, r.Outcome);
        Assert.True(r.Succeeded);
        Assert.Null(r.Previous);
        Assert.True(File.Exists(Program(InstallLayout.WindowExe)));
        Assert.True(File.Exists(Program(Path.Combine("runtimes", "win-x64", "native", "thing.dll"))));
        Assert.Equal(["entry 0.2.10", "shortcut"], _system.Calls);
        Assert.True(_system.SizeKb >= 1);
    }

    [Fact]
    public void An_upgrade_replaces_the_programs_and_never_touches_the_data_folder()
    {
        var data = _temp.Write("data/settings.json", "{\"server\":\"https://gt.example\"}");
        var token = _temp.Write("data/token.bin", "sealed");
        Install("0.2.10");
        File.WriteAllText(Program("stale-from-0.2.10.dll"), "old");

        var r = Install("0.2.11", marker: "v2");

        Assert.Equal(InstallOutcome.Upgraded, r.Outcome);
        Assert.Equal(new Version(0, 2, 10), r.Previous);
        Assert.Equal("window v2", File.ReadAllText(Program(InstallLayout.WindowExe)));
        Assert.False(File.Exists(Program("stale-from-0.2.10.dll")));   // a clean folder, not a merge
        Assert.Equal("{\"server\":\"https://gt.example\"}", File.ReadAllText(data));
        Assert.Equal("sealed", File.ReadAllText(token));
        // Nothing left beside the install folder.
        Assert.Equal(["GameTracker Agent"], Directory.GetDirectories(_temp.Combine("Programs")).Select(Path.GetFileName));
    }

    [Fact]
    public void The_same_version_again_is_a_repair()
    {
        Install("0.2.10");
        File.Delete(Program(InstallLayout.CliExe));
        var r = Install("0.2.10");
        Assert.Equal(InstallOutcome.Reinstalled, r.Outcome);
        Assert.True(File.Exists(Program(InstallLayout.CliExe)));
    }

    [Fact]
    public void A_downgrade_is_refused_before_anything_is_touched()
    {
        Install("0.2.10");
        _system.Calls.Clear();
        var r = Install("0.2.9", marker: "older");
        Assert.Equal(InstallOutcome.Downgrade, r.Outcome);
        Assert.False(r.Succeeded);
        Assert.Equal(new Version(0, 2, 10), r.Previous);
        Assert.Equal("window v1", File.ReadAllText(Program(InstallLayout.WindowExe)));
        Assert.Empty(_system.Calls);
        Assert.Contains("newer", StatusText.InstallResult(r), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_running_agent_holding_the_data_folder_is_refused()
    {
        Install("0.2.10");
        _system.LockHeld = true;
        var r = Install("0.2.11", marker: "v2");
        Assert.Equal(InstallOutcome.AgentRunning, r.Outcome);
        Assert.Equal("window v1", File.ReadAllText(Program(InstallLayout.WindowExe)));
        Assert.Contains("Quit", StatusText.InstallResult(r), StringComparison.Ordinal);
    }

    [Fact]
    public void A_program_running_from_the_install_folder_is_refused_but_not_this_process_or_a_neighbour()
    {
        Install("0.2.10");
        // A sibling folder whose name starts the same is NOT inside it.
        _system.Running.Add(new RunningProcess(7, _layout.ProgramDir + " Old" + Path.DirectorySeparatorChar + "x.exe"));
        _system.Running.Add(new RunningProcess(8, null));
        _system.Running.Add(new RunningProcess(_system.CurrentProcessId, Program(InstallLayout.WindowExe)));
        Assert.False(Installer.AgentRunning(_layout, _system));

        _system.Running.Add(new RunningProcess(9, Program(InstallLayout.CliExe)));
        Assert.True(Installer.AgentRunning(_layout, _system));
        Assert.Equal(InstallOutcome.AgentRunning, Install("0.2.11").Outcome);
    }

    [Theory]
    [InlineData("../escaped.txt")]
    [InlineData("sub/../../escaped.txt")]
    [InlineData("/rooted.txt")]
    [InlineData("C:/Windows/evil.dll")]
    [InlineData("./dot.txt")]
    public void An_entry_outside_the_folder_refuses_the_whole_payload(string name)
    {
        var r = Install("0.2.10", Payload(zip =>
        {
            using var s = zip.CreateEntry(name).Open();
            s.Write("x"u8);
        }));
        Assert.Equal(InstallOutcome.InvalidPayload, r.Outcome);
        Assert.False(Directory.Exists(_layout.ProgramDir));
        Assert.False(File.Exists(_temp.Combine("Programs", "escaped.txt")));
        Assert.False(File.Exists(_temp.Combine("escaped.txt")));
        Assert.Empty(_system.Calls);
        // No staging folder is left behind.
        Assert.Empty(Directory.GetDirectories(_temp.Combine("Programs")));
    }

    [Fact]
    public void A_missing_program_or_an_unpinned_ludusavi_refuses_and_keeps_the_old_install()
    {
        Install("0.2.10");
        var missing = Install("0.2.11", Payload(omit: InstallLayout.CliExe, version: "0.2.11"));
        Assert.Equal(InstallOutcome.InvalidPayload, missing.Outcome);
        Assert.Contains(InstallLayout.CliExe, missing.Detail, StringComparison.Ordinal);

        var swapped = Install("0.2.11", Payload(ludusavi: "a different build"u8.ToArray(), version: "0.2.11"));
        Assert.Equal(InstallOutcome.InvalidPayload, swapped.Outcome);
        Assert.Contains("pinned", swapped.Detail, StringComparison.Ordinal);

        var noPin = Installer.Install(Payload(version: "0.2.11"), new Version(0, 2, 11), _layout, _system, Pin with { ExeSha256 = new string('0', 64) });
        Assert.Equal(InstallOutcome.InvalidPayload, noPin.Outcome);

        Assert.Equal("window v1", File.ReadAllText(Program(InstallLayout.WindowExe)));
        Assert.Equal(new Version(0, 2, 10), _system.Installed);
    }

    [Fact]
    public void A_payload_without_the_pinned_game_list_refuses_and_keeps_the_old_install()
    {
        Install("0.2.10");
        var missing = Install("0.2.11", Payload(omit: InstallLayout.ManifestFile, version: "0.2.11"));
        Assert.Equal(InstallOutcome.InvalidPayload, missing.Outcome);
        Assert.Contains(InstallLayout.ManifestFile, missing.Detail, StringComparison.Ordinal);

        var other = Install("0.2.11", Payload(manifest: "Evil:\n  files: {}\n"u8.ToArray(), version: "0.2.11"));
        Assert.Equal(InstallOutcome.InvalidPayload, other.Outcome);
        Assert.Contains("game list", other.Detail, StringComparison.Ordinal);

        var noPin = Installer.Install(Payload(version: "0.2.11"), new Version(0, 2, 11), _layout, _system, Pin with { Manifest = null });
        Assert.Equal(InstallOutcome.InvalidPayload, noPin.Outcome);

        Assert.Equal("window v1", File.ReadAllText(Program(InstallLayout.WindowExe)));
        Assert.Equal(new Version(0, 2, 10), _system.Installed);
    }

    [Fact]
    public void The_pinned_game_list_is_installed_next_to_ludusavi()
    {
        Assert.True(Install("0.2.10").Succeeded);
        Assert.Equal(Manifest, File.ReadAllBytes(Program(InstallLayout.ManifestFile)));
    }

    [Fact]
    public void A_payload_of_another_version_than_the_setup_is_refused()
    {
        // agent.yml builds the payload and the setup with ONE build number; a mismatch would
        // register one version while installing another (Architect review).
        var r = Install("0.2.11", Payload(version: "0.2.10"));
        Assert.Equal(InstallOutcome.InvalidPayload, r.Outcome);
        Assert.Contains("0.2.10", r.Detail, StringComparison.Ordinal);
        Assert.Equal(InstallOutcome.InvalidPayload, Install("0.2.11", Payload(version: "not a version")).Outcome);
        Assert.Equal(InstallOutcome.InvalidPayload, Install("0.2.11", Payload(omit: InstallLayout.VersionFile, version: "0.2.11")).Outcome);
        Assert.False(Directory.Exists(_layout.ProgramDir));
    }

    [Fact]
    public void The_only_copy_of_an_interrupted_upgrade_is_moved_back_not_deleted()
    {
        // Stopped between its two renames: the install folder is gone and the old one is
        // beside it. Even an install that then fails puts it back.
        var old = _temp.Write("Programs/.GameTracker Agent.old-abc/GameTrackerAgent.exe", "the only copy");
        _temp.Write("Programs/.GameTracker Agent.new-def/partial.dll", "half");
        var r = Install("0.2.11", Payload(version: "0.2.10"));
        Assert.Equal(InstallOutcome.InvalidPayload, r.Outcome);
        Assert.Equal("the only copy", File.ReadAllText(Program(InstallLayout.WindowExe)));
        Assert.Equal(["GameTracker Agent"], Directory.GetDirectories(_temp.Combine("Programs")).Select(Path.GetFileName));
        Assert.False(File.Exists(old));
    }

    [Fact]
    public void A_failed_swap_reports_the_original_error_and_leaves_no_staging_folder()
    {
        // A FILE where the install folder belongs: the final rename fails, there is nothing
        // to put back, and the error is the rename's own.
        Directory.CreateDirectory(_temp.Combine("Programs"));
        File.WriteAllText(_layout.ProgramDir, "in the way");
        Assert.ThrowsAny<IOException>(() => Install("0.2.10"));
        Assert.Equal(["GameTracker Agent"], Directory.EnumerateFileSystemEntries(_temp.Combine("Programs")).Select(Path.GetFileName));
        Assert.Empty(_system.Calls);
    }

    [Fact]
    public void A_failed_rollback_does_not_hide_the_original_error()
    {
        var original = new IOException("access denied to the new folder");
        var restore = new IOException("the old folder is locked");
        var e = Installer.SwapAndRestoreFailed(original, restore, @"C:\P\.GameTracker Agent.old-1");
        Assert.Contains("access denied to the new folder", e.Message);
        Assert.Contains("the old folder is locked", e.Message);
        Assert.Contains(@"C:\P\.GameTracker Agent.old-1", e.Message);
        var both = Assert.IsType<AggregateException>(e.InnerException);
        Assert.Equal([original, restore], both.InnerExceptions);
    }

    [Fact]
    public void Not_a_zip_is_an_invalid_payload()
    {
        var r = Install("0.2.10", new MemoryStream("not a zip"u8.ToArray()));
        Assert.Equal(InstallOutcome.InvalidPayload, r.Outcome);
        Assert.False(Directory.Exists(_layout.ProgramDir));
    }

    [Fact]
    public void Too_many_entries_are_refused()
    {
        var r = Install("0.2.10", Payload(zip =>
        {
            for (var i = 0; i < Installer.MaxPayloadEntries; i++) zip.CreateEntry($"many/{i}.txt");
        }));
        Assert.Equal(InstallOutcome.InvalidPayload, r.Outcome);
    }

    [Fact]
    public void The_size_is_counted_while_unpacking_not_read_from_the_zip()
    {
        using var payload = Payload();
        var staging = _temp.Combine("staging");
        // The real cap is 1 GiB; the same counter with a small cap.
        Assert.Throws<InvalidDataException>(() => Installer.Extract(payload, staging, maxBytes: 16));
        payload.Position = 0;
        Assert.True(Installer.Extract(payload, _temp.Combine("staging2")) > 16);
    }

    [Fact]
    public void Leftovers_of_an_interrupted_install_are_removed_and_nothing_else()
    {
        var parent = _temp.Combine("Programs");
        Directory.CreateDirectory(Path.Combine(parent, ".GameTracker Agent.new-abc"));
        Directory.CreateDirectory(Path.Combine(parent, ".GameTracker Agent.old-def"));
        Directory.CreateDirectory(Path.Combine(parent, ".GameTracker Agent.keep"));
        Directory.CreateDirectory(Path.Combine(parent, "Other App"));
        Install("0.2.10");
        Assert.Equal([".GameTracker Agent.keep", "GameTracker Agent", "Other App"],
            Directory.GetDirectories(parent).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Uninstall_removes_the_program_and_keeps_the_data_unless_asked()
    {
        Install("0.2.10");
        _system.Calls.Clear();
        Assert.Equal(UninstallOutcome.Removed, Installer.Uninstall(_layout, _system));
        Assert.Equal(["delete-autostart", "delete-shortcut", "delete-entry", "remove"], _system.Calls);
        Assert.Equal([Path.GetFullPath(_layout.ProgramDir)], _system.Scheduled);
        Assert.Equal(_system.CurrentProcessId, _system.ScheduledWaitFor);

        var data = _temp.Combine("data");
        Installer.Uninstall(_layout, _system, data);
        Assert.Equal([Path.GetFullPath(_layout.ProgramDir), Path.GetFullPath(data)], _system.Scheduled);
    }

    [Fact]
    public void Uninstall_refuses_while_the_agent_runs()
    {
        Install("0.2.10");
        _system.Calls.Clear();
        _system.LockHeld = true;
        Assert.Equal(UninstallOutcome.AgentRunning, Installer.Uninstall(_layout, _system, _temp.Combine("data")));
        Assert.Empty(_system.Calls);
    }

    [Fact]
    public void The_autostart_rule_matches_only_a_program_inside_the_install_folder()
    {
        const string dir = @"C:\Users\ann\AppData\Local\Programs\GameTracker Agent";
        Assert.True(InstallCommands.StartsProgramIn("\"" + dir + "\\GameTrackerAgent.exe\" --minimized", dir));
        Assert.True(InstallCommands.StartsProgramIn("\"" + dir.ToUpperInvariant() + "\\GAMETRACKERAGENT.EXE\"", dir));
        Assert.False(InstallCommands.StartsProgramIn("\"" + dir + " Old\\GameTrackerAgent.exe\"", dir));
        Assert.False(InstallCommands.StartsProgramIn(dir + "\\GameTrackerAgent.exe", dir));   // unquoted: not ours
        Assert.False(InstallCommands.StartsProgramIn("\"C:\\dev\\GameTrackerAgent.exe\"", dir));
        Assert.False(InstallCommands.StartsProgramIn("\"unterminated", dir));
    }

    [Fact]
    public void The_removal_script_quotes_each_folder_and_escapes_percent()
    {
        var script = InstallCommands.RemovalScript([@"C:\P\GameTracker Agent", @"C:\Users\a%TEMP%b\GameTrackerAgent"]);
        Assert.Contains("rmdir /s /q \"C:\\P\\GameTracker Agent\"", script, StringComparison.Ordinal);
        Assert.Contains("C:\\Users\\a%%TEMP%%b\\GameTrackerAgent", script, StringComparison.Ordinal);
        Assert.DoesNotContain("a%TEMP%b", script, StringComparison.Ordinal);
        Assert.EndsWith("del \"%~f0\"\r\n", script, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => InstallCommands.RemovalScript(["C:\\a\" & calc & \""]));
        Assert.Throws<ArgumentException>(() => InstallCommands.RemovalScript(["C:\\a\r\ndel C:\\x"]));
    }

    [Theory]
    [InlineData(@"C:\Users\bob%i\AppData\Local\Programs\GameTracker Agent")]
    [InlineData(@"C:\Users\%gt_try%\GameTracker Agent")]
    [InlineData(@"C:\Users\a!b!\GameTracker Agent")]
    public void A_path_cannot_reach_the_scripts_own_variables(string path)
    {
        // No FOR loop at all: a FOR variable (%%i) is substituted after %% is undone, so a
        // path holding "%i" was rewritten by the loop (CISO review). The counter is a plain
        // %gt_try%, and the path's own % are doubled, which the parser undoes ONCE.
        var script = InstallCommands.RemovalScript([path]);
        Assert.DoesNotContain("for ", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("%%i", script.Replace(path.Replace("%", "%%", StringComparison.Ordinal), "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("rmdir /s /q \"" + path.Replace("%", "%%", StringComparison.Ordinal) + "\"", script, StringComparison.Ordinal);
        // Every % in the script outside the escaped path is one of the script's own.
        var rest = script.Replace(path.Replace("%", "%%", StringComparison.Ordinal), "", StringComparison.Ordinal);
        Assert.Equal(["%gt_try%", "%~f0"], System.Text.RegularExpressions.Regex.Matches(rest, "%[^%\\s\"]*%?").Select(m => m.Value).Distinct());
    }

    [Fact]
    public void The_layout_is_per_user_and_the_uninstall_entry_runs_the_installed_window()
    {
        var layout = new InstallLayout(@"C:\Users\ann\AppData\Local\Programs\GameTracker Agent", "x.lnk");
        Assert.StartsWith("\"", layout.UninstallCommand, StringComparison.Ordinal);
        Assert.EndsWith("GameTrackerAgent.exe\" --uninstall", layout.UninstallCommand, StringComparison.Ordinal);
        Assert.StartsWith(@"Software\", InstallLayout.UninstallKey, StringComparison.Ordinal);   // HKCU-relative, never HKLM
    }
}

public sealed class UpdateCheckTests
{
    private static readonly ServerAddress Server = ServerAddress.Parse("https://gt.example.com/app");
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData("{\"version\":\"0.2.57\",\"sha256\":\"" + Hash + "\"}", "0.2.57")]
    [InlineData("{\"version\":\"1.0.0\",\"sha256\":\"" + Hash + "\",\"extra\":1}", "1.0.0")]
    [InlineData("{\"version\":\"1.0\",\"sha256\":\"" + Hash + "\"}", null)]       // three parts, always
    [InlineData("{\"version\":\"1.0.0.0\",\"sha256\":\"" + Hash + "\"}", null)]
    [InlineData("{\"version\":\"1.-1.0\",\"sha256\":\"" + Hash + "\"}", null)]
    [InlineData("{\"version\":\"0.2.57\",\"sha256\":\"short\"}", null)]
    [InlineData("{\"version\":\"0.2.57\",\"sha256\":\"" + "zz" + "23456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" + "\"}", null)]
    [InlineData("{\"version\":\"not a version\",\"sha256\":\"" + Hash + "\"}", null)]
    [InlineData("{\"version\":2,\"sha256\":\"" + Hash + "\"}", null)]
    [InlineData("{\"sha256\":\"" + Hash + "\"}", null)]
    [InlineData("[]", null)]
    [InlineData("not json", null)]
    public void The_published_file_is_parsed_strictly(string json, string? expected)
    {
        var parsed = UpdateCheck.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal(expected, parsed?.Version.ToString());
    }

    [Fact]
    public async Task A_newer_version_is_announced_and_the_server_is_asked_at_most_every_six_hours()
    {
        var published = "0.2.57";
        var handler = new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.OK, $"{{\"version\":\"{published}\",\"sha256\":\"{Hash}\"}}"));
        using var http = new HttpClient(handler);
        var clock = new Clock();
        var check = new UpdateCheck(http, new Version(0, 2, 50), clock);

        Assert.Equal(new Version(0, 2, 57), await check.CheckIfDueAsync(Server, default));
        Assert.Equal("/app/download/gametracker-agent.json", Assert.Single(handler.Requests).Path);
        Assert.False(handler.Requests[0].Headers.ContainsKey("Authorization"));   // public file, no token

        published = "0.2.58";
        clock.Now = clock.Now.AddHours(5);
        Assert.Equal(new Version(0, 2, 57), await check.CheckIfDueAsync(Server, default));
        Assert.Single(handler.Requests);
        clock.Now = clock.Now.AddHours(2);
        Assert.Equal(new Version(0, 2, 58), await check.CheckIfDueAsync(Server, default));
        Assert.Equal(2, handler.Requests.Count);
        // A clock moved backwards asks again rather than waiting for hours.
        clock.Now = clock.Now.AddHours(-1);
        await check.CheckIfDueAsync(Server, default);
        Assert.Equal(3, handler.Requests.Count);
        Assert.False(check.IsDue);
        clock.Now = clock.Now.AddHours(6);
        Assert.True(check.IsDue);
        clock.Now = clock.Now.AddHours(-6);
        // `gt-agent status` forces it.
        await check.CheckIfDueAsync(Server, default, force: true);
        Assert.Equal(4, handler.Requests.Count);
    }

    [Theory]
    [InlineData("0.2.50")]
    [InlineData("0.2.49")]
    public async Task The_same_or_an_older_version_is_no_notice(string published)
    {
        var handler = new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.OK, $"{{\"version\":\"{published}\",\"sha256\":\"{Hash}\"}}"));
        using var http = new HttpClient(handler);
        Assert.Null(await new UpdateCheck(http, new Version(0, 2, 50)).CheckIfDueAsync(Server, default));
    }

    [Fact]
    public async Task A_failure_keeps_the_last_answer()
    {
        var status = HttpStatusCode.OK;
        var throws = false;
        var handler = new FakeHandler(_ => throws
            ? throw new HttpRequestException("down")
            : status == HttpStatusCode.OK
                ? FakeHandler.Json(status, $"{{\"version\":\"0.3.0\",\"sha256\":\"{Hash}\"}}")
                : FakeHandler.Empty(status));
        using var http = new HttpClient(handler);
        var check = new UpdateCheck(http, new Version(0, 2, 50));
        Assert.Equal(new Version(0, 3, 0), await check.CheckIfDueAsync(Server, default, force: true));
        status = HttpStatusCode.NotFound;
        Assert.Equal(new Version(0, 3, 0), await check.CheckIfDueAsync(Server, default, force: true));
        throws = true;
        Assert.Equal(new Version(0, 3, 0), await check.CheckIfDueAsync(Server, default, force: true));
    }

    [Fact]
    public async Task An_oversized_answer_is_ignored()
    {
        var big = "{\"version\":\"9.0\",\"sha256\":\"" + Hash + "\",\"pad\":\"" + new string('x', UpdateCheck.MaxManifestBytes) + "\"}";
        var handler = new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.OK, big));
        using var http = new HttpClient(handler);
        Assert.Null(await new UpdateCheck(http, new Version(0, 2, 50)).CheckIfDueAsync(Server, default));
    }

    [Fact]
    public void The_button_points_at_the_installer_on_the_paired_server()
    {
        Assert.Equal("https://gt.example.com/app/download/gametracker-agent.exe", UpdateCheck.InstallerUri(Server).AbsoluteUri);
        // With the version: a URL the browser has not cached an older installer under.
        Assert.Equal("https://gt.example.com/app/download/gametracker-agent.exe?v=0.2.57",
            UpdateCheck.InstallerUri(Server, new Version(0, 2, 57)).AbsoluteUri);
    }

    [Fact]
    public void The_notice_says_what_to_do_and_that_nothing_is_lost()
    {
        Assert.Null(StatusText.UpdateAvailable(null));
        Assert.Equal("Version 0.2.57 is available — download it from GameTracker and run it. Your pairing and settings are kept.",
            StatusText.UpdateAvailable(new Version(0, 2, 57)));
        Assert.StartsWith("Version 1.0 is available", StatusText.UpdateAvailable(new Version(1, 0)), StringComparison.Ordinal);
        Assert.Equal("Version 0.2.57 is available. Download the installer and run it; your pairing and settings are kept.",
            StatusText.UpdateBanner(new Version(0, 2, 57)));
        Assert.Null(StatusText.UpdateBanner(null));
        Assert.Equal("_Download update", StatusText.UpdateButton);
        Assert.Equal("Download update", StatusText.UpdateButtonName);
        Assert.Equal("GameTracker Agent could not be removed: Access is denied.", StatusText.UninstallFailed("Access is denied."));
        Assert.Contains("already installed", StatusText.InstallConfirm(new Version(0, 2, 5), new Version(0, 2, 5)), StringComparison.Ordinal);
        Assert.Contains("for this Windows user", StatusText.InstallConfirm(new Version(0, 2, 5), null), StringComparison.Ordinal);
        Assert.Contains("Nothing was removed", StatusText.UninstallRunning, StringComparison.Ordinal);
    }
}
