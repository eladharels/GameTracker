using System.Net;
using System.Text;
using GameTracker.Agent.Games;

namespace GameTracker.Agent.Tests;

/// <summary>A temporary folder, deleted after the test.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gt-agent-test-" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public string Write(string relative, string content)
    {
        var file = Combine(relative.Split('/'));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content, new UTF8Encoding(false));
        return file;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>An HTTP server in a delegate: every request is recorded and answered by the route.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    public sealed record Seen(HttpMethod Method, string Path, string? Body, byte[]? Bytes, IReadOnlyDictionary<string, string> Headers);

    private readonly Func<Seen, HttpResponseMessage> _route;
    public List<Seen> Requests { get; } = [];

    public FakeHandler(Func<Seen, HttpResponseMessage> route) => _route = route;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[]? bytes = null;
        string? body = null;
        if (request.Content is not null)
        {
            bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            if (request.Content.Headers.ContentType?.MediaType != "application/octet-stream") body = Encoding.UTF8.GetString(bytes);
        }
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        var seen = new Seen(request.Method, request.RequestUri!.PathAndQuery, body, bytes, headers);
        lock (Requests) Requests.Add(seen);
        return _route(seen);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json)
    {
        var r = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        return r;
    }

    public static HttpResponseMessage Empty(HttpStatusCode status) => new(status);
}

internal sealed class FakeRegistry : IRegistryReader
{
    public Dictionary<(bool, string), List<string>> Keys { get; } = [];
    public Dictionary<(bool, string, string), string> Values { get; } = [];

    public IReadOnlyList<string> SubKeys(bool machine, string path) =>
        Keys.TryGetValue((machine, path), out var k) ? k : [];

    public string? Value(bool machine, string path, string name) =>
        Values.TryGetValue((machine, path, name), out var v) ? v : null;
}
