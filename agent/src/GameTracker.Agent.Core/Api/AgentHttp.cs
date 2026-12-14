using System.Net;
using System.Reflection;

namespace GameTracker.Agent.Api;

/// <summary>The one way the agent builds an HttpClient.</summary>
public static class AgentHttp
{
    public static string Version { get; } =
        typeof(AgentHttp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] ?? "0.0.0";

    public static HttpClient Create(TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            // A redirect is refused, not followed: the token must only ever go to the address
            // the owner typed, and a 3xx from a proxy is a configuration error to show.
            AllowAutoRedirect = false,
            // Cookies are handled by hand in pairing alone; nothing else may carry one.
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(100) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"GameTracker-Agent/{Version}");
        return client;
    }
}
