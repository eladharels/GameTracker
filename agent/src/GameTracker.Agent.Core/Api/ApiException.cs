using System.Net;
using System.Text.Json;

namespace GameTracker.Agent.Api;

/// <summary>
/// The server said no. <see cref="Code"/> is the v2 problem code when there is one
/// (`not_found`, `conflict`, `quota_exceeded`, ...); <see cref="Message"/> is safe to show.
/// </summary>
public class ApiException : Exception
{
    public HttpStatusCode Status { get; }
    public string? Code { get; }
    public TimeSpan? RetryAfter { get; }

    public ApiException(HttpStatusCode status, string? code, string message, TimeSpan? retryAfter = null)
        : base(message)
    {
        Status = status;
        Code = code;
        RetryAfter = retryAfter;
    }

    public ApiException() : this(0, null, "The server refused the request.") { }
    public ApiException(string message) : this(0, null, message) { }
    public ApiException(string message, Exception inner) : base(message, inner) { }

    /// <summary>True when trying again later can succeed: rate limits, 5xx.</summary>
    public bool IsTransient => Status == HttpStatusCode.TooManyRequests || (int)Status >= 500;

    internal static async Task<ApiException> FromResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string? code = null;
        string? text = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (body.Length is > 0 and < 16_384)
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    // v2: problem+json {title, detail, code}; v1: {error}.
                    code = StringProp(root, "code");
                    text = StringProp(root, "detail") ?? StringProp(root, "error") ?? StringProp(root, "title");
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (a proxy's HTML error page): the status alone describes it.
        }
        TimeSpan? retry = response.Headers.RetryAfter?.Delta;
        var status = response.StatusCode;
        var message = Sanitize(text) ?? $"The server answered {(int)status} {status}.";
        if (status == HttpStatusCode.Unauthorized)
        {
            return new TokenRejectedException(message);
        }
        return new ApiException(status, code, message, retry);
    }

    private static string? StringProp(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Server text is shown in the window: printable, one line, bounded.</summary>
    internal static string? Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // Controls AND format characters (bidi overrides such as U+202E reorder what is shown).
        var chars = text.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)
            .Take(300).ToArray();
        var s = new string(chars).Trim();
        return s.Length == 0 ? null : s;
    }
}

/// <summary>A 401: the token was revoked or the computer unpaired. Not retried; the agent
/// stops and asks to be paired again.</summary>
public sealed class TokenRejectedException : ApiException
{
    public TokenRejectedException(string message) : base(HttpStatusCode.Unauthorized, "unauthorized", message) { }
    public TokenRejectedException() : this("This computer is no longer paired.") { }
    public TokenRejectedException(string message, Exception inner) : base(message, inner) { }
}
