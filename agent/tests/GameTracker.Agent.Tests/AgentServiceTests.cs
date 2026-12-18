using System.Net;
using System.Text.Json;
using GameTracker.Agent.Api;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent.Tests;

public class AgentServiceTests
{
    private static AgentService Service(TempDir t, out AgentFiles files)
    {
        files = new AgentFiles(t.Combine("data"));
        return new AgentService(files, new LudusaviRunner(t.Combine("no-ludusavi"), files.LudusaviConfigDir, null), null, null);
    }

    private static (AgentApi Api, FakeHandler Handler) Api()
    {
        var handler = new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.OK, """{"id":1,"state":"failed"}"""));
        return (new AgentApi(new HttpClient(handler), ServerAddress.Parse("https://gt.example"), "gt_pat_t"), handler);
    }

    [Fact]
    public void Summary_counts_from_the_saved_state()
    {
        using var t = new TempDir();
        using var svc = Service(t, out var files);
        var state = new AgentState();
        state.Games["steam:1"] = new GameState { Name = "A", Source = "steam", HasSaves = true, LastUploadedZipSha256 = "x", Change = "Different" };
        state.Games["steam:2"] = new GameState { Name = "B", Source = "steam", HasSaves = true, LastUploadedZipSha256 = "x", Change = "Same" };
        state.Games["epic:3"] = new GameState { Name = "C", Source = "epic", HasSaves = true };
        state.Games["folder:4"] = new GameState { Name = "D", Source = "folder", HasSaves = false, LastError = "boom" };
        files.SaveState(state);

        var s = svc.Summary();
        Assert.Equal(4, s.Discovered);
        Assert.Equal(3, s.WithSaves);
        Assert.Equal(1, s.Changed);
        Assert.Equal(1, s.NeverBackedUp);
        Assert.Equal(1, s.Failed);
        Assert.Equal(2, s.BySource["steam"]);
        Assert.Equal(1, s.BySource["epic"]);
    }

    [Theory]
    [InlineData("format_disk")]      // a kind this version has never heard of
    [InlineData("Restore")]          // kinds are exact: not a restore
    public async Task A_command_this_agent_cannot_do_is_reported_failed_other(string kind)
    {
        using var t = new TempDir();
        using var svc = Service(t, out _);
        var (api, h) = Api();
        var result = await svc.ExecuteAsync(api, new AgentCommand(42, kind, 5, null));
        Assert.Equal(new CommandResult("failed", CommandErrors.Other), result);
        var sent = Assert.Single(h.Requests);
        Assert.Equal("/api/v2/agent/commands/42/result", sent.Path);
        var body = JsonDocument.Parse(sent.Body!).RootElement;
        Assert.Equal("failed", body.GetProperty("state").GetString());
        Assert.Equal("other", body.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task A_backup_of_a_game_the_scan_never_saw_is_unknown_game()
    {
        using var t = new TempDir();
        using var svc = Service(t, out _);
        var (api, _) = Api();
        var result = await svc.ExecuteAsync(api, new AgentCommand(1, "backup", null, "steam:999"));
        Assert.Equal(CommandErrors.UnknownGame, result.ErrorCode);
    }

    [Fact]
    public async Task A_backup_without_ludusavi_is_ludusavi_missing_and_recorded_on_the_game()
    {
        using var t = new TempDir();
        using var svc = Service(t, out var files);
        var state = new AgentState();
        state.Games["steam:1"] = new GameState { Name = "A", Source = "steam", HasSaves = true, LudusaviTitle = "A" };
        files.SaveState(state);
        var (api, _) = Api();
        var result = await svc.ExecuteAsync(api, new AgentCommand(1, "backup", null, "steam:1"));
        Assert.Equal(CommandErrors.LudusaviMissing, result.ErrorCode);
        Assert.StartsWith("Ludusavi is missing", files.LoadState().Games["steam:1"].LastError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("DOOM Eternal™", "Doom Eternal")]
    [InlineData("The Witcher® 3: Wild Hunt", "The Witcher 3 - Wild Hunt")]
    public void Names_match_across_punctuation_and_marks(string a, string b) =>
        Assert.Equal(AgentService.Normalise(a), AgentService.Normalise(b));

    [Fact]
    public void Every_steam_library_is_a_ludusavi_root()
    {
        // Ludusavi 0.31 does not follow libraryfolders.vdf from the main Steam folder, so a
        // game in a second library had its <base> saves missed until each library was a root.
        using var t = new TempDir();
        var steam = t.Combine("Steam");
        var second = t.Combine("Lib2");
        Directory.CreateDirectory(second);
        t.Write("Steam/steamapps/libraryfolders.vdf", $$"""
            "libraryfolders"
            {
                "0" { "path" "{{steam.Replace("\\", "\\\\")}}" }
                "1" { "path" "{{second.Replace("\\", "\\\\")}}" }
                "2" { "path" "{{t.Combine("Gone").Replace("\\", "\\\\")}}" }
                "3" { "path" "\\\\server\\share" }
            }
            """);
        var registry = new FakeRegistry();
        registry.Values[(false, @"Software\Valve\Steam", "SteamPath")] = steam;
        var folder = t.Combine("Games");
        Directory.CreateDirectory(folder);
        using var svc = new AgentService(new AgentFiles(t.Combine("data")), new StubLudusavi(), registry, null);

        var roots = svc.Roots(new AgentSettings { GameFolders = [folder] });

        // A missing library and a network path are not roots; the user's folder stays `other`.
        Assert.Equal(
            [new LudusaviRoot(steam, "steam"), new LudusaviRoot(second, "steam"), new LudusaviRoot(folder, "other")],
            roots);
    }
}

public class AgentFilesTests
{
    [Fact]
    public void Settings_round_trip_and_a_damaged_file_is_refused_not_reset()
    {
        using var t = new TempDir();
        var files = new AgentFiles(t.Path);
        files.SaveSettings(new AgentSettings { Server = "https://gt.example", GameFolders = [@"D:\Games"] });
        Assert.Equal("https://gt.example", files.LoadSettings().Server);
        File.WriteAllText(files.SettingsPath, "{ broken");
        Assert.ThrowsAny<Exception>(() => files.LoadSettings());
    }

    [Fact]
    public void The_host_token_store_never_keeps_the_token_readable_by_others()
    {
        // Runs on both: DPAPI on Windows (no plaintext on disk), an owner-only file elsewhere.
        using var t = new TempDir();
        var files = new AgentFiles(t.Combine("data"));
        var store = AgentHost.TokenStore(files);
        store.Save("gt_pat_x");
        Assert.Equal("gt_pat_x", store.Load());
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain("gt_pat_x", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(files.TokenPath)), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(files.TokenPath));
        }
        store.Delete();
        Assert.Null(store.Load());
    }

}
