using System.Net;
using System.Text.Json;
using GameTracker.Agent.Api;

namespace GameTracker.Agent.Tests;

public class PairingTests
{
    private static HttpResponseMessage LoginOk(string setCookie)
    {
        var r = FakeHandler.Json(HttpStatusCode.OK, """{"session":{"username":"alice"}}""");
        r.Headers.Add("Set-Cookie", setCookie);
        return r;
    }

    [Fact]
    public async Task Signs_in_pairs_with_the_cookie_and_signs_out()
    {
        var handler = new FakeHandler(r => r.Path switch
        {
            "/api/auth/login" => LoginOk("__Host-gt_session=jwt.value; Path=/; HttpOnly; Secure; SameSite=Strict"),
            "/api/user/me/agents" => FakeHandler.Json(HttpStatusCode.Created, """{"agent":{"id":12,"name":"Gaming PC"},"token":"gt_pat_abc"}"""),
            "/api/auth/logout" => FakeHandler.Empty(HttpStatusCode.NoContent),
            _ => FakeHandler.Empty(HttpStatusCode.NotFound),
        });
        var result = await Pairing.PairAsync(new HttpClient(handler), ServerAddress.Parse("https://gt.example"), " alice ", "pw", "Gaming PC");

        Assert.Equal(new PairResult(12, "Gaming PC", "gt_pat_abc"), result);
        Assert.Equal(["/api/auth/login", "/api/user/me/agents", "/api/auth/logout"], handler.Requests.Select(r => r.Path));
        Assert.All(handler.Requests, r => Assert.Equal("GameTracker", r.Headers["X-Requested-With"]));
        var login = JsonDocument.Parse(handler.Requests[0].Body!).RootElement;
        Assert.Equal("alice", login.GetProperty("username").GetString());
        Assert.Equal("cookie", login.GetProperty("session").GetString());
        Assert.Equal("__Host-gt_session=jwt.value", handler.Requests[1].Headers["Cookie"]);
        var pair = JsonDocument.Parse(handler.Requests[1].Body!).RootElement;
        Assert.Equal("Gaming PC", pair.GetProperty("name").GetString());
        Assert.Equal("pw", pair.GetProperty("password").GetString());
        Assert.Equal("__Host-gt_session=jwt.value", handler.Requests[2].Headers["Cookie"]);
    }

    [Fact]
    public async Task Signs_out_even_when_pairing_is_refused()
    {
        var handler = new FakeHandler(r => r.Path switch
        {
            "/api/auth/login" => LoginOk("gt_session=jwt; Path=/; HttpOnly"),
            "/api/user/me/agents" => FakeHandler.Json(HttpStatusCode.Forbidden, """{"error":"Password confirmation failed."}"""),
            _ => FakeHandler.Empty(HttpStatusCode.NoContent),
        });
        await Assert.ThrowsAnyAsync<ApiException>(() =>
            Pairing.PairAsync(new HttpClient(handler), ServerAddress.Parse("http://localhost:3000"), "alice", "pw", "PC"));
        Assert.Equal("/api/auth/logout", handler.Requests[^1].Path);
    }

    [Fact]
    public async Task A_wrong_password_never_reaches_the_pairing_call()
    {
        var handler = new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.Unauthorized, """{"error":"Invalid credentials"}"""));
        await Assert.ThrowsAnyAsync<ApiException>(() =>
            Pairing.PairAsync(new HttpClient(handler), ServerAddress.Parse("https://gt.example"), "alice", "bad", "PC"));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task An_answer_without_a_token_is_refused()
    {
        var handler = new FakeHandler(r => r.Path switch
        {
            "/api/auth/login" => LoginOk("__Host-gt_session=j"),
            "/api/user/me/agents" => FakeHandler.Json(HttpStatusCode.Created, """{"agent":{"id":1,"name":"PC"},"token":"not-a-pat"}"""),
            _ => FakeHandler.Empty(HttpStatusCode.NoContent),
        });
        await Assert.ThrowsAsync<ApiException>(() =>
            Pairing.PairAsync(new HttpClient(handler), ServerAddress.Parse("https://gt.example"), "alice", "pw", "PC"));
    }

    [Theory]
    [InlineData("__Host-gt_session=abc; Path=/", "__Host-gt_session=abc")]
    [InlineData("gt_session=abc; Path=/", "gt_session=abc")]
    [InlineData("other=1; Path=/", null)]
    [InlineData("__Host-gt_session=; Max-Age=0", null)]
    public void Session_cookie_takes_only_our_cookie(string header, string? expected)
    {
        using var r = new HttpResponseMessage(HttpStatusCode.OK);
        r.Headers.Add("Set-Cookie", header);
        Assert.Equal(expected, Pairing.SessionCookie(r));
    }
}
