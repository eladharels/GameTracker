using System.Net;
using System.Text.Json;
using GameTracker.Agent.Api;
using GameTracker.Agent.Backup;
using GameTracker.Agent.Games;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent.Tests;

/// <summary>Pins for the CISO and Architect review of AG-3 part 1.</summary>
public class ReviewFixTests
{
    private static AgentApi Api(FakeHandler h) => new(new HttpClient(h), ServerAddress.Parse("https://gt.example"), "gt_pat_t");

    [Fact]
    public void The_embedded_pin_is_the_repo_file_and_holds_real_hashes()
    {
        var pin = LudusaviPin.Embedded;
        var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "agent", "ludusavi.json"))).RootElement;
        Assert.Equal(file.GetProperty("exeSha256").GetString(), pin.ExeSha256);
        Assert.Equal(file.GetProperty("version").GetString(), pin.Version);
        Assert.True(pin.HasExeHash);
    }

    [Fact]
    public void The_all_zero_placeholder_is_not_a_hash() => Assert.False(LudusaviPin.IsSha256(new string('0', 64)));

    [Fact]
    public async Task The_worker_survives_a_failure_and_every_claimed_command_is_answered()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        File.WriteAllText(files.SettingsPath, "{ damaged");   // every scan now throws InvalidDataException
        var beats = 0;
        var results = new List<(string Path, string Body)>();
        var done = new TaskCompletionSource();
        var handler = new FakeHandler(r =>
        {
            if (r.Path == "/api/v2/agent/heartbeat")
            {
                var n = Interlocked.Increment(ref beats);
                var cmd = n <= 2 ? $$"""[{"id":{{n}},"kind":"rescan","backupId":null,"gameKey":null}]""" : "[]";
                return FakeHandler.Json(HttpStatusCode.OK, $$"""{"serverTime":"2026-12-14T00:00:00Z","commands":{{cmd}}}""");
            }
            lock (results)
            {
                results.Add((r.Path, r.Body!));
                if (results.Count == 2) done.TrySetResult();
            }
            return FakeHandler.Json(HttpStatusCode.OK, """{"id":1}""");
        });
        using var svc = new AgentService(files, new LudusaviRunner(t.Combine("none"), files.LudusaviConfigDir, null), null, null)
        {
            HeartbeatEvery = TimeSpan.FromMilliseconds(50),
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = svc.RunAsync(Api(handler), cts.Token);
        await done.Task.WaitAsync(cts.Token);
        await cts.CancelAsync();
        await run;

        Assert.Equal(["/api/v2/agent/commands/1/result", "/api/v2/agent/commands/2/result"], results.Select(r => r.Path).Order(StringComparer.Ordinal));
        Assert.All(results, r => Assert.Equal("other", JsonDocument.Parse(r.Body).RootElement.GetProperty("errorCode").GetString()));
    }

    [Fact]
    public async Task A_heartbeat_answered_with_a_web_page_is_an_api_error_not_a_crash()
    {
        var h = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>login</html>") });
        await Assert.ThrowsAsync<ApiException>(() => Api(h).MeAsync());
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(int.MaxValue, 1)]
    [InlineData(-4, -3)]
    public async Task An_implausible_upload_plan_is_refused_before_any_allocation(int chunkSize, int chunkCount)
    {
        using var t = new TempDir();
        var path = t.Write("p.gtsave", "0123456789");
        var h = new FakeHandler(r => r.Method == HttpMethod.Delete
            ? FakeHandler.Empty(HttpStatusCode.NoContent)
            : FakeHandler.Json(HttpStatusCode.Created,
                $$"""{"uploadId":"0123456789abcdef0123456789abcdef","chunkSize":{{chunkSize}},"chunkCount":{{chunkCount}},"expiresAt":"2026-12-14T01:00:00Z"}"""));
        await Assert.ThrowsAsync<ApiException>(() =>
            new Uploader(Api(h)).UploadAsync(new PackedBackup(path, 10, BackupPacker.Sha256(path), "z"), "steam:1", "G", "manual", null));
        Assert.DoesNotContain(h.Requests, r => r.Path.Contains("/chunks/", StringComparison.Ordinal));
    }

    [Fact]
    public void A_damaged_state_file_is_set_aside_not_fatal()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Path);
        File.WriteAllText(files.StatePath, "");
        Assert.Empty(files.LoadState().Games);
        Assert.Single(Directory.GetFiles(t.Path, "state.json.damaged-*"));
        // settings.json holds the owner's choices: never reset.
        File.WriteAllText(files.SettingsPath, "{");
        Assert.Throws<InvalidDataException>(() => files.LoadSettings());
    }

    [Fact]
    public void Server_text_loses_bidi_overrides() =>
        Assert.Equal("abc", ApiException.Sanitize("a‮b​c"));

    [Fact]
    public async Task A_pairing_answer_without_an_agent_says_the_computer_may_be_paired()
    {
        var h = new FakeHandler(r =>
        {
            if (r.Path == "/api/auth/login")
            {
                var ok = FakeHandler.Json(HttpStatusCode.OK, "{}");
                ok.Headers.Add("Set-Cookie", "gt_session=j");
                return ok;
            }
            return r.Path == "/api/user/me/agents"
                ? FakeHandler.Json(HttpStatusCode.Created, """{"token":"gt_pat_x"}""")
                : FakeHandler.Empty(HttpStatusCode.NoContent);
        });
        var e = await Assert.ThrowsAsync<ApiException>(() =>
            Pairing.PairAsync(new HttpClient(h), ServerAddress.Parse("https://gt.example"), "a", "p", "PC"));
        Assert.Equal(Pairing.MayBePaired, e.Message);
    }

    [Fact]
    public void A_steam_library_on_a_network_path_is_skipped()
    {
        using var t = new TempDir();
        t.Write("Steam/steamapps/libraryfolders.vdf", "\"libraryfolders\" { \"1\" { \"path\" \"\\\\\\\\evil\\\\share\" } \"2\" { \"path\" \"//evil/share\" } }");
        var problems = new List<string>();
        Assert.Equal([t.Combine("Steam")], Launchers.SteamLibraries(t.Combine("Steam"), problems));
        Assert.Equal(2, problems.Count);
    }

    [Fact]
    public void A_drive_or_the_whole_profile_is_too_broad_for_a_save_folder()
    {
        Assert.Throws<ArgumentException>(() => AgentSetup.CheckFolder(Path.GetPathRoot(Path.GetTempPath())));
        Assert.Throws<ArgumentException>(() => AgentSetup.CheckFolder(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        using var t = new TempDir();
        Assert.Equal(t.Path, AgentSetup.CheckFolder(t.Path + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void A_failed_pack_leaves_no_temp_file()
    {
        using var t = new TempDir();
        t.Write("g/mapping.yaml", "name: x\n");
        t.Write("g/backup-1.zip", "zip");
        Directory.CreateDirectory(t.Combine("out", "o.gtsave"));   // the final rename cannot replace a folder
        // Linux says IOException, Windows UnauthorizedAccessException: either is the failure.
        var e = Record.Exception(() => BackupPacker.Pack(t.Combine("g"), t.Combine("out", "o.gtsave")));
        Assert.True(e is IOException or UnauthorizedAccessException, e?.GetType().Name);
        Assert.False(File.Exists(t.Combine("out", "o.gtsave.tmp")));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "agent", "ludusavi.json"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}

public class CommandTimeoutTests
{
    // A stand-in for Ludusavi (POSIX shell): `backup --path P -- G` lays out what the real one
    // writes for game G; anything else answers an empty preview.
    internal const string FakeLudusavi = """
        #!/bin/sh
        path=""; title=""; prev=""; after=0
        for a in "$@"; do
          if [ "$after" = 1 ]; then title="$a"; fi
          [ "$a" = "--" ] && after=1
          [ "$prev" = "--path" ] && path="$a"
          prev="$a"
        done
        if [ -n "$path" ]; then
          mkdir -p "$path/G"
          printf 'name: G\n' > "$path/G/mapping.yaml"
          printf 'zipdata' > "$path/G/backup-20260101T000000Z.zip"
          printf '{"errors":{},"games":{"G":{"decision":"Processed","change":"New","files":{"/s/a":{"bytes":7}}}}}'
        else
          printf '{"errors":{},"games":{}}'
        fi
        """;

    [Fact]
    public async Task A_backup_whose_upload_times_out_is_still_answered_backup_failed()
    {
        if (OperatingSystem.IsWindows()) return;   // the script is POSIX; agent.yml runs the real Ludusavi
        using var t = new TempDir();
        var exe = t.Write("ludusavi", FakeLudusavi.Replace("\r", "", StringComparison.Ordinal));
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var files = new AgentFiles(t.Combine("data"));
        var state = new AgentState();
        state.Games["custom:G"] = new GameState { Name = "G", Source = "custom", HasSaves = true, LudusaviTitle = "G" };
        files.SaveState(state);

        string? report = null;
        var handler = new FakeHandler(r =>
        {
            if (r.Path == "/api/v2/agent/uploads")
                return FakeHandler.Json(HttpStatusCode.Created,
                    """{"uploadId":"0123456789abcdef0123456789abcdef","chunkSize":8388608,"chunkCount":1,"expiresAt":"2026-12-14T01:00:00Z"}""");
            if (r.Path.Contains("/chunks/", StringComparison.Ordinal))
                throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout", new TimeoutException());
            if (r.Path.EndsWith("/result", StringComparison.Ordinal)) report = r.Body;
            return r.Method == HttpMethod.Delete ? FakeHandler.Empty(HttpStatusCode.NoContent) : FakeHandler.Json(HttpStatusCode.OK, """{"id":9}""");
        });
        using var svc = new AgentService(files, new LudusaviRunner(exe, files.LudusaviConfigDir, null), null, null);
        var api = new AgentApi(new HttpClient(handler), ServerAddress.Parse("https://gt.example"), "gt_pat_t");

        var result = await svc.ExecuteAsync(api, new AgentCommand(9, "backup", null, "custom:G"));

        Assert.Equal(new CommandResult("failed", CommandErrors.BackupFailed), result);
        Assert.NotNull(report);
        Assert.Equal("backup_failed", JsonDocument.Parse(report).RootElement.GetProperty("errorCode").GetString());
        Assert.NotNull(files.LoadState().Games["custom:G"].LastError);
    }
}
