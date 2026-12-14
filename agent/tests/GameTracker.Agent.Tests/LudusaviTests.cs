using GameTracker.Agent.Ludusavi;

namespace GameTracker.Agent.Tests;

public class LudusaviConfigTests
{
    [Theory]
    [InlineData(@"C:\Saves\Game", "C:/Saves/Game")]
    [InlineData(@"C:\Saves\Game\", "C:/Saves/Game")]
    [InlineData(@"C:\Saves\Game [GOTY]", "C:/Saves/Game [[]GOTY[]]")]
    [InlineData(@"C:\What?\*", "C:/What[?]/[*]")]
    public void Folder_glob_escapes_every_glob_character(string folder, string expected) =>
        Assert.Equal(expected, LudusaviConfig.FolderGlob(folder));

    [Theory]
    [InlineData("plain", "\"plain\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData(@"C:\x", "\"C:\\\\x\"")]
    [InlineData("line\nbreak", "\"line\\nbreak\"")]
    [InlineData("bell\u0007", "\"bell\\u0007\"")]
    [InlineData("sep\u2028x", "\"sep\\u2028x\"")]
    [InlineData("nel\u0085x", "\"nel\\u0085x\"")]
    public void Quote_can_never_end_the_scalar_early(string value, string expected) =>
        Assert.Equal(expected, LudusaviConfig.Quote(value));

    [Fact]
    public void Render_names_every_value_quoted_and_custom_games_by_glob()
    {
        var yaml = LudusaviConfig.Render(@"C:\work\backups",
            [new LudusaviRoot(@"C:\Steam", "steam")],
            [new LudusaviCustomGame("My \"Game\"\nmanifest:", @"D:\Saves\[x]")]);
        Assert.Contains("path: \"C:\\\\work\\\\backups\"", yaml, StringComparison.Ordinal);
        Assert.Contains("store: steam\n", yaml, StringComparison.Ordinal);
        // A crafted name stays one scalar: no new top-level key appears.
        Assert.Contains("name: \"My \\\"Game\\\"\\nmanifest:\"", yaml, StringComparison.Ordinal);
        Assert.Contains("\"D:/Saves/[[]x[]]\"", yaml, StringComparison.Ordinal);
        Assert.Contains("check: false", yaml, StringComparison.Ordinal);
        Assert.Equal(1, yaml.Split('\n').Count(l => l.StartsWith("manifest:", StringComparison.Ordinal)));
    }
}

public class LudusaviParseTests
{
    [Fact]
    public void Parses_games_sizes_failures_and_unknown_games()
    {
        var r = LudusaviRunner.Parse("""
            {
              "errors": { "someGamesFailed": true, "unknownGames": ["Nope"] },
              "overall": {},
              "games": {
                "Celeste": {
                  "decision": "Processed", "change": "Different",
                  "files": { "C:/a": { "bytes": 100, "change": "Same" }, "C:/b": { "bytes": 23, "failed": true } },
                  "registry": {}
                },
                "Hades": { "decision": "Processed", "change": "Same", "files": {} }
              }
            }
            """);
        Assert.True(r.SomeGamesFailed);
        Assert.Equal(["Nope"], r.UnknownGames);
        var c = r.Games["Celeste"];
        Assert.Equal(123, c.Bytes);
        Assert.Equal(2, c.Files);
        Assert.True(c.Failed);
        Assert.Equal("Different", c.Change);
        Assert.Equal(0, r.Games["Hades"].Files);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    public void An_empty_or_broken_answer_is_an_error(string stdout) =>
        Assert.Throws<LudusaviException>(() => LudusaviRunner.Parse(stdout));

    [Fact]
    public async Task A_binary_whose_hash_differs_from_the_pin_is_never_run()
    {
        using var t = new TempDir();
        var exe = t.Write("ludusavi.exe", "pretend binary");
        var runner = new LudusaviRunner(exe, t.Combine("cfg"), new string('0', 64));
        var e = await Assert.ThrowsAsync<LudusaviException>(() => runner.VersionAsync());
        Assert.Contains("not the version", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_binary_says_so()
    {
        var runner = new LudusaviRunner("/nonexistent/ludusavi", "/nonexistent/cfg", null);
        var e = await Assert.ThrowsAsync<LudusaviException>(() => runner.VersionAsync());
        Assert.StartsWith("Ludusavi is missing", e.Message, StringComparison.Ordinal);
    }
}
