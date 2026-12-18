using GameTracker.Agent.Games;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent.Tests;

// AG-7: an installed game linked by hand to saves Ludusavi found under another title (a game
// folder named differently from the game, as on the owner's PC: SAVE_DETECTION.md section 5).
public class GameLinkTests
{
    private static LudusaviGame Saves(string title, string folder) => new(title, "Processed", "New", 10, 2, false, folder);

    /// <summary>A data folder with one game folder holding the named sub-folders (folder games).</summary>
    private sealed class Rig : IDisposable
    {
        public TempDir T { get; } = new();
        public AgentFiles Files { get; }
        public StubLudusavi Ludusavi { get; } = new();
        public AgentService Service { get; }

        public Rig(params string[] folderGames)
        {
            Files = new AgentFiles(T.Combine("data"));
            Directory.CreateDirectory(T.Combine("Games"));
            foreach (var g in folderGames) Directory.CreateDirectory(T.Combine("Games", g));
            AgentSetup.AddGameFolder(Files, T.Combine("Games"));
            Service = new AgentService(Files, Ludusavi, null, null);
        }

        public void Dispose()
        {
            Service.Dispose();
            T.Dispose();
        }
    }

    [Fact]
    public async Task A_linked_folder_game_gets_the_saves_found_under_another_title()
    {
        using var rig = new Rig("GTAVEnhanced", "Other");
        rig.Ludusavi.Preview = StubLudusavi.Result(Saves("Grand Theft Auto V", rig.T.Combine("gta")));

        await rig.Service.ScanAsync(null);
        var state = rig.Files.LoadState();
        Assert.False(state.Games["folder:GTAVEnhanced"].HasSaves);
        Assert.Equal(["Grand Theft Auto V"], state.UnmatchedSaves.Select(u => u.Title));

        AgentSetup.LinkGame(rig.Files, "folder:GTAVEnhanced", "Grand Theft Auto V");
        await rig.Service.ScanAsync(null);
        state = rig.Files.LoadState();
        var game = state.Games["folder:GTAVEnhanced"];
        Assert.True(game.HasSaves);
        Assert.Equal("Grand Theft Auto V", game.LudusaviTitle);
        Assert.Empty(state.UnmatchedSaves);
        Assert.False(state.Games["folder:Other"].HasSaves);

        // Unlinked, the saves are unmatched again.
        Assert.True(AgentSetup.UnlinkGame(rig.Files, "folder:GTAVEnhanced"));
        await rig.Service.ScanAsync(null);
        state = rig.Files.LoadState();
        Assert.False(state.Games["folder:GTAVEnhanced"].HasSaves);
        Assert.Equal(["Grand Theft Auto V"], state.UnmatchedSaves.Select(u => u.Title));
    }

    [Fact]
    public async Task A_linked_title_is_never_also_matched_to_another_game_by_name()
    {
        using var rig = new Rig("Control", "Ctrl Old");
        rig.Ludusavi.Preview = StubLudusavi.Result(Saves("Control", rig.T.Combine("c")));
        await rig.Service.ScanAsync(null);
        Assert.True(rig.Files.LoadState().Games["folder:Control"].HasSaves);

        // The owner says these saves are Ctrl Old's: the link wins over the name match.
        AgentSetup.LinkGame(rig.Files, "folder:Ctrl Old", "Control");
        await rig.Service.ScanAsync(null);
        var state = rig.Files.LoadState();
        Assert.Equal("Control", state.Games["folder:Ctrl Old"].LudusaviTitle);
        Assert.False(state.Games["folder:Control"].HasSaves);
        Assert.Null(state.Games["folder:Control"].LudusaviTitle);
    }

    [Fact]
    public async Task Linking_refuses_what_could_back_up_the_wrong_saves()
    {
        using var rig = new Rig("A", "B");
        Directory.CreateDirectory(rig.T.Combine("mine"));
        AgentSetup.AddCustomGame(rig.Files, "Mine", rig.T.Combine("mine"));
        rig.Ludusavi.Preview = StubLudusavi.Result(Saves("Found Title", rig.T.Combine("x")), Saves("Mine", rig.T.Combine("mine")));
        await rig.Service.ScanAsync(null);

        Assert.Throws<ArgumentException>(() => AgentSetup.LinkGame(rig.Files, "folder:Nope", "Found Title"));   // not a game here
        Assert.Throws<ArgumentException>(() => AgentSetup.LinkGame(rig.Files, "custom:Mine", "Found Title"));   // a custom game
        Assert.Throws<ArgumentException>(() => AgentSetup.LinkGame(rig.Files, "folder:A", "Never Found"));      // no such saves
        Assert.Throws<ArgumentException>(() => AgentSetup.LinkGame(rig.Files, "folder:A", "Mine"));             // a custom game's own
        Assert.Throws<ArgumentException>(() => AgentSetup.LinkGame(rig.Files, "folder:A", "Bad\u0001Title"));

        AgentSetup.LinkGame(rig.Files, "folder:A", "Found Title");
        var twice = Assert.Throws<ArgumentException>(() => AgentSetup.LinkGame(rig.Files, "folder:B", "Found Title"));
        Assert.Contains("already linked to A", twice.Message, StringComparison.Ordinal);

        // Linking the same game again replaces its link rather than adding a second one.
        AgentSetup.LinkGame(rig.Files, "folder:A", "Found Title");
        var link = Assert.Single(rig.Files.LoadSettings().GameLinks);
        Assert.Equal(new GameLink("folder:A", "Found Title"), link);

        Assert.True(AgentSetup.UnlinkGame(rig.Files, "folder:A"));
        Assert.False(AgentSetup.UnlinkGame(rig.Files, "folder:A"));
        Assert.Empty(rig.Files.LoadSettings().GameLinks);
    }

    [Fact]
    public void Only_one_game_to_one_title_is_in_force()
    {
        var installed = new HashSet<string>(StringComparer.Ordinal) { "folder:A", "folder:B", "folder:C", "folder:D", "folder:E" };
        GameLink?[] links =
        [
            null,
            new GameLink("folder:A", "Shared"), new GameLink("folder:B", "Shared"),   // one title, two games
            new GameLink("folder:C", "One"), new GameLink("folder:C", "Two"),         // one game, two titles
            new GameLink("folder:D", "Fine"),
            new GameLink("folder:E", "Bad\u0001"),                                     // not a title
            new GameLink("folder:Gone", "Elsewhere"),                                  // not installed
        ];

        var active = GameLinks.Active(links, installed);

        var only = Assert.Single(active);
        Assert.Equal("folder:D", only.Key);
        Assert.Equal("Fine", only.Value);

        // A custom game's own title is never taken by a link, even one a hand edit put there.
        var reserved = new HashSet<string>(StringComparer.Ordinal) { "Fine" };
        Assert.Empty(GameLinks.Active(links, installed, reserved));
    }

    [Fact]
    public void The_window_says_which_games_a_link_is_for()
    {
        Assert.Equal("GTAVEnhanced · Folder · no saves found",
            GameTracker.Agent.Presentation.StatusText.LinkGameChoice("GTAVEnhanced", "folder", false));
        Assert.Equal("Control · Steam · already has its own saves; linking backs up these instead",
            GameTracker.Agent.Presentation.StatusText.LinkGameChoice("Control", "steam", true));
        Assert.Equal("GTAVEnhanced uses the saves of Grand Theft Auto V",
            GameTracker.Agent.Presentation.StatusText.GameLink("GTAVEnhanced", "Grand Theft Auto V"));
        Assert.Equal("Saves of Grand Theft Auto V, linked to a game that is not installed now",
            GameTracker.Agent.Presentation.StatusText.GameLink(null, "Grand Theft Auto V"));
    }

    [Fact]
    public void Custom_games_are_never_linkable()
    {
        Assert.False(GameLinks.Linkable(GameTracker.Agent.Api.GameSources.Custom));
        Assert.False(GameLinks.Linkable(null));
        Assert.True(GameLinks.Linkable(GameTracker.Agent.Api.GameSources.Folder));
        Assert.True(GameLinks.Linkable(GameTracker.Agent.Api.GameSources.Steam));
    }
}
