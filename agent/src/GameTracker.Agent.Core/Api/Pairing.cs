using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace GameTracker.Agent.Api;

public sealed record PairResult(long AgentId, string AgentName, string Token);

/// <summary>
/// Pairs this computer with an account. The server mints an agent token only on
/// `POST /api/user/me/agents` with a BROWSER session and the password (tier browser-session,
/// agent/PLAN.md R4), so the agent does what a browser does: signs in for a cookie session,
/// pairs, and signs out. The password is used for those two calls and never stored; the
/// session cookie lives in a local variable and is discarded.
/// </summary>
public static class Pairing
{
    // services/session.js: CSRF_HEADER / CSRF_VALUE, and the two cookie names.
    private const string CsrfHeader = "X-Requested-With";
    private const string CsrfValue = "GameTracker";
    private static readonly string[] CookieNames = ["__Host-gt_session", "gt_session"];

    /// <summary>The server committed the pairing but its answer could not be used: the token
    /// it minted is live and never expires, so the user must be told to remove it.</summary>
    public const string MayBePaired =
        "The server's answer could not be read, but it may have paired this computer anyway. " +
        "If it is listed on the web app's Computers page, unpair it there, then pair again.";

    public static async Task<PairResult> PairAsync(
        HttpClient http, ServerAddress server, string username, string password, string computerName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(server);
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("Enter your GameTracker user name and password.");
        }

        var cookie = await SignInAsync(http, server, username.Trim(), password, ct).ConfigureAwait(false);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, server.Resolve("api/user/me/agents"))
            {
                Content = JsonContent.Create(new { name = computerName, password }, options: Wire.Options),
            };
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add(CsrfHeader, CsrfValue);
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Created)
            {
                throw await Explain(response, "pair this computer", ct).ConfigureAwait(false);
            }
            try
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                var root = doc.RootElement;
                var token = root.GetProperty("token").GetString();
                var agent = root.GetProperty("agent");
                if (string.IsNullOrEmpty(token) || !token.StartsWith("gt_pat_", StringComparison.Ordinal))
                {
                    throw new ApiException(MayBePaired);
                }
                return new PairResult(agent.GetProperty("id").GetInt64(), agent.GetProperty("name").GetString() ?? computerName, token);
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw new ApiException(MayBePaired, e);
            }
        }
        finally
        {
            await SignOutAsync(http, server, cookie).ConfigureAwait(false);
        }
    }

    private static async Task<string> SignInAsync(HttpClient http, ServerAddress server, string username, string password, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, server.Resolve("api/auth/login"))
        {
            Content = JsonContent.Create(new { username, password, session = "cookie" }, options: Wire.Options),
        };
        request.Headers.Add(CsrfHeader, CsrfValue);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw await Explain(response, "sign in", ct).ConfigureAwait(false);
        }
        var cookie = SessionCookie(response);
        return cookie ?? throw new ApiException(
            "The server did not start a session. Is this a GameTracker server, and is it up to date?");
    }

    /// <summary>The `name=value` of the session cookie in a Set-Cookie answer, or null.</summary>
    internal static string? SessionCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) return null;
        foreach (var header in values)
        {
            var pair = header.Split(';', 2)[0].Trim();
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0) continue;
            var name = pair[..eq];
            if (CookieNames.Contains(name, StringComparer.Ordinal) && eq < pair.Length - 1)
            {
                return pair;
            }
        }
        return null;
    }

    private static async Task SignOutAsync(HttpClient http, ServerAddress server, string cookie)
    {
        // Best effort: the session expires on its own in 12 hours, and a failure here must not
        // hide the pairing result. Not cancellable, so an abandoned pairing still signs out.
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, server.Resolve("api/auth/logout"));
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add(CsrfHeader, CsrfValue);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var _ = await http.SendAsync(request, cts.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException) { }
        catch (OperationCanceledException) { }
    }

    private static async Task<ApiException> Explain(HttpResponseMessage response, string what, CancellationToken ct)
    {
        var error = await ApiException.FromResponseAsync(response, ct).ConfigureAwait(false);
        var friendly = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Wrong user name or password.",
            HttpStatusCode.Forbidden when what == "pair this computer" => $"Could not {what}: {error.Message}",
            HttpStatusCode.TooManyRequests => "Too many attempts. Wait a few minutes and try again.",
            HttpStatusCode.ServiceUnavailable => $"The server cannot check your password right now: {error.Message}",
            HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect =>
                "The server redirected the request. Use the exact https:// address of GameTracker.",
            _ => $"Could not {what}: {error.Message}",
        };
        // Never a TokenRejectedException here: a 401 at sign-in is a wrong password, not a
        // revoked token.
        return new ApiException(response.StatusCode, error.Code, friendly, error.RetryAfter);
    }
}
