using GameTracker.Agent.Api;
using GameTracker.Agent.Games;

namespace GameTracker.Agent.Tests;

public class VdfTests
{
    [Fact]
    public void Parses_nested_maps_escapes_comments_and_conditionals()
    {
        var root = Vdf.Parse("""
            // a comment
            "AppState"
            {
                "appid"     "570"
                "name"      "Dota \"2\""
                "installdir" "C:\\Games\\dota 2 beta"
                "StateFlags" "4" [$WIN32]
                "UserConfig" { "language" "english" }
            }
            """);
        var app = root["AppState"]!;
        Assert.Equal("570", app.Str("appid"));
        Assert.Equal("Dota \"2\"", app.Str("name"));
        Assert.Equal(@"C:\Games\dota 2 beta", app.Str("installdir"));
        Assert.Equal("4", app.Str("StateFlags"));
        Assert.Equal("english", app["UserConfig"]!.Str("language"));
    }

    [Theory]
    [InlineData("\"a\" { \"b\" \"c\"")]       // unclosed map
    [InlineData("\"a\" \"b")]                  // unclosed string
    [InlineData("}")]
    public void Refuses_broken_text(string text) => Assert.Throws<VdfException>(() => Vdf.Parse(text));

    [Fact]
    public void Refuses_runaway_nesting()
    {
        var text = string.Concat(Enumerable.Repeat("\"a\" {", 100)) + string.Concat(Enumerable.Repeat("}", 100));
        Assert.Throws<VdfException>(() => Vdf.Parse(text));
    }
}

public class LauncherTests
{
    [Fact]
    public void Steam_reads_both_library_formats_and_skips_non_games_and_partial_installs()
    {
        using var t = new TempDir();
        var root = t.Combine("Steam");
        var second = t.Combine("Lib2");
        t.Write("Steam/steamapps/libraryfolders.vdf", $$"""
            "libraryfolders"
            {
                "0" { "path" "{{root.Replace("\\", "\\\\")}}" }
                "1" { "path" "{{second.Replace("\\", "\\\\")}}" }
            }
            """);
        t.Write("Steam/steamapps/appmanifest_570.acf", "\"AppState\" { \"appid\" \"570\" \"name\" \"Dota 2\" \"StateFlags\" \"4\" \"installdir\" \"dota 2 beta\" }");
        t.Write("Steam/steamapps/appmanifest_228980.acf", "\"AppState\" { \"appid\" \"228980\" \"name\" \"Steamworks Common Redistributables\" \"StateFlags\" \"4\" }");
        t.Write("Lib2/steamapps/appmanifest_10.acf", "\"AppState\" { \"appid\" \"10\" \"name\" \"Counter-Strike\" \"StateFlags\" \"1030\" }");
        t.Write("Lib2/steamapps/appmanifest_20.acf", "\"AppState\" { \"appid\" \"20\" \"name\" \"Downloading\" \"StateFlags\" \"1026\" }");
        t.Write("Lib2/steamapps/appmanifest_30.acf", "\"AppState\" { broken");

        var problems = new List<string>();
        var libraries = Launchers.SteamLibraries(root, problems);
        Assert.Equal(2, libraries.Count);
        var games = Launchers.SteamGames(libraries, problems);

        Assert.Equal(["steam:10", "steam:570"], games.Select(g => g.Key).Order(StringComparer.Ordinal));
        var dota = games.Single(g => g.Key == "steam:570");
        Assert.Equal("Dota 2", dota.Name);
        Assert.Equal("570", dota.SteamAppId);
        Assert.Equal(GameSources.Steam, dota.Source);
        // One broken manifest is reported, and does not hide the others.
        Assert.Single(problems);
        Assert.Contains("appmanifest_30.acf", problems[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Steam_reads_the_old_library_format()
    {
        using var t = new TempDir();
        t.Write("Steam/steamapps/libraryfolders.vdf", "\"LibraryFolders\" { \"TimeNextStatsReport\" \"1690000000\" \"ContentStatsID\" \"-123\" \"1\" \"D:\\\\SteamLibrary\" }");
        var libraries = Launchers.SteamLibraries(t.Combine("Steam"));
        Assert.Equal([t.Combine("Steam"), @"D:\SteamLibrary"], libraries);
    }

    [Fact]
    public void Epic_skips_add_ons_incomplete_installs_and_broken_manifests()
    {
        using var t = new TempDir();
        t.Write("m/a.item", """{"AppName":"Fortnite","MainGameAppName":"Fortnite","DisplayName":"Fortnite","InstallLocation":"C:\\Epic\\Fortnite"}""");
        t.Write("m/b.item", """{"AppName":"DLC1","MainGameAppName":"Fortnite","DisplayName":"Some DLC"}""");
        t.Write("m/c.item", """{"AppName":"Half","DisplayName":"Half Installed","bIsIncompleteInstall":true}""");
        t.Write("m/d.item", "not json");
        var problems = new List<string>();
        var games = Launchers.EpicGames(t.Combine("m"), problems);
        var g = Assert.Single(games);
        Assert.Equal("epic:Fortnite", g.Key);
        Assert.Single(problems);
    }

    [Fact]
    public void Gog_and_ubisoft_come_from_the_registry()
    {
        var reg = new FakeRegistry();
        const string gog = @"SOFTWARE\WOW6432Node\GOG.com\Games";
        reg.Keys[(true, gog)] = ["1207658924", "1", "2"];
        reg.Values[(true, gog + @"\1207658924", "gameName")] = "Unreal Tournament 2004";
        reg.Values[(true, gog + @"\1207658924", "path")] = @"C:\GOG\UT2004";
        reg.Values[(true, gog + @"\1", "gameName")] = "Some DLC";
        reg.Values[(true, gog + @"\1", "dependsOn")] = "1207658924";
        var games = Launchers.GogGames(reg);
        Assert.Equal("gog:1207658924", Assert.Single(games).Key);

        const string ubi = @"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs";
        reg.Keys[(true, ubi)] = ["720"];
        reg.Values[(true, ubi + @"\720", "InstallDir")] = "C:/Ubisoft/Rayman Origins/";
        var ubiGames = Launchers.UbisoftGames(reg);
        var r = Assert.Single(ubiGames);
        Assert.Equal("ubisoft:720", r.Key);
        Assert.Equal("Rayman Origins", r.Name);
    }

    [Fact]
    public void Folder_games_are_each_subfolder_and_skip_hidden_ones()
    {
        using var t = new TempDir();
        Directory.CreateDirectory(t.Combine("Games", "Celeste"));
        Directory.CreateDirectory(t.Combine("Games", ".cache"));
        var games = Launchers.FolderGames([t.Combine("Games"), t.Combine("missing")]);
        var g = Assert.Single(games);
        Assert.Equal("folder:Celeste", g.Key);
        Assert.Equal(GameSources.Folder, g.Source);
    }

    [Theory]
    [InlineData("", "name")]
    [InlineData("id", "")]
    [InlineData("id", "bad\u0007name")]
    public void A_game_the_server_would_refuse_is_never_built(string id, string name) =>
        Assert.Null(InstalledGame.Create(GameSources.Steam, id, name));

    [Fact]
    public void Keys_stay_within_the_servers_limit()
    {
        Assert.Null(InstalledGame.Create(GameSources.Custom, new string('a', 200), "x"));
        var long_name = InstalledGame.Create(GameSources.Custom, "a", new string('n', 300))!;
        Assert.Equal(200, long_name.Name.Length);
    }
}
