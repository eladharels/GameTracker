namespace GameTracker.Agent.Api;

/// <summary>
/// The server this agent talks to. The agent token never expires and is sent on every
/// request, so the address is held to one rule: HTTPS, except to this machine itself.
/// A plain-HTTP address on the LAN would put a non-expiring credential on the wire.
/// </summary>
public sealed class ServerAddress
{
    public Uri BaseUri { get; }

    private ServerAddress(Uri baseUri) => BaseUri = baseUri;

    public static ServerAddress Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Enter the GameTracker server address.");
        }
        var trimmed = text.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "https://" + trimmed;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("That is not a web address.");
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("The address must not contain a user name or password.");
        }
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException("The address must not contain '?' or '#'.");
        }
        var https = uri.Scheme == Uri.UriSchemeHttps;
        var loopbackHttp = uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;
        if (!https && !loopbackHttp)
        {
            throw new ArgumentException(
                "The address must start with https:// (plain http is only allowed for this computer itself).");
        }
        // The API lives under the address's own path, so a server behind a sub-path works.
        var path = uri.AbsolutePath.EndsWith('/') ? uri.AbsolutePath : uri.AbsolutePath + "/";
        var builder = new UriBuilder(uri) { Path = path };
        return new ServerAddress(builder.Uri);
    }

    /// <summary>A relative API path resolved under the base. Never an absolute URL.</summary>
    public Uri Resolve(string relative)
    {
        if (relative.StartsWith('/') || relative.Contains("://", StringComparison.Ordinal))
        {
            throw new ArgumentException("API paths are relative.", nameof(relative));
        }
        return new Uri(BaseUri, relative);
    }

    public override string ToString() => BaseUri.ToString().TrimEnd('/');
}
