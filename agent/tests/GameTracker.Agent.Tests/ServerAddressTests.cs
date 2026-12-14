using GameTracker.Agent.Api;

namespace GameTracker.Agent.Tests;

public class ServerAddressTests
{
    [Theory]
    [InlineData("https://games.example.com", "https://games.example.com/")]
    [InlineData("games.example.com", "https://games.example.com/")]
    [InlineData("  https://games.example.com/gt  ", "https://games.example.com/gt/")]
    [InlineData("http://localhost:3000", "http://localhost:3000/")]
    [InlineData("http://127.0.0.1:8080/", "http://127.0.0.1:8080/")]
    public void Accepts_https_and_loopback_http(string input, string expected) =>
        Assert.Equal(expected, ServerAddress.Parse(input).BaseUri.ToString());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://games.example.com")]          // a non-expiring token in clear text on the LAN
    [InlineData("http://192.168.1.10:8080")]
    [InlineData("ftp://games.example.com")]
    [InlineData("https://user:pw@games.example.com")]
    [InlineData("https://games.example.com/?next=x")]
    [InlineData("https://games.example.com/#frag")]
    public void Refuses_everything_else(string? input) =>
        Assert.Throws<ArgumentException>(() => ServerAddress.Parse(input));

    [Fact]
    public void Resolves_api_paths_under_a_sub_path()
    {
        var s = ServerAddress.Parse("https://example.com/gt");
        Assert.Equal("https://example.com/gt/api/v2/agent/me", s.Resolve("api/v2/agent/me").ToString());
    }

    [Theory]
    [InlineData("/api/v2/agent/me")]
    [InlineData("https://evil.example/api")]
    public void Resolve_refuses_anything_that_could_leave_the_base(string path) =>
        Assert.Throws<ArgumentException>(() => ServerAddress.Parse("https://example.com/gt").Resolve(path));
}
