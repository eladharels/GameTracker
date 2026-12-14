using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace GameTracker.Agent.Api;

/// <summary>
/// The paired computer's own API, /api/v2/agent/* (tier pat-agent). Every call acts as the
/// token's computer: nothing here sends an agent id.
/// </summary>
public sealed class AgentApi
{
    private readonly HttpClient _http;
    private readonly ServerAddress _server;
    private readonly string _token;

    public AgentApi(HttpClient http, ServerAddress server, string token)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _server = server ?? throw new ArgumentNullException(nameof(server));
        if (string.IsNullOrEmpty(token)) throw new ArgumentException("A token is required.", nameof(token));
        _token = token;
    }

    public ServerAddress Server => _server;

    public Task<AgentSelf> MeAsync(CancellationToken ct = default) =>
        SendAsync<AgentSelf>(HttpMethod.Get, "api/v2/agent/me", null, HttpStatusCode.OK, ct);

    public Task<HeartbeatResult> HeartbeatAsync(HeartbeatRequest body, CancellationToken ct = default) =>
        SendAsync<HeartbeatResult>(HttpMethod.Post, "api/v2/agent/heartbeat", JsonContent.Create(body, options: Wire.Options), HttpStatusCode.OK, ct);

    public async Task ReportGamesAsync(IReadOnlyList<ReportedGame> games, CancellationToken ct = default)
    {
        using var content = JsonContent.Create(new { games }, options: Wire.Options);
        await SendAsync<JsonElement>(HttpMethod.Put, "api/v2/agent/games", content, HttpStatusCode.OK, ct).ConfigureAwait(false);
    }

    public Task<SaveUpload> CreateUploadAsync(SaveUploadCreate body, CancellationToken ct = default) =>
        SendAsync<SaveUpload>(HttpMethod.Post, "api/v2/agent/uploads", JsonContent.Create(body, options: Wire.Options), HttpStatusCode.Created, ct);

    public async Task PutChunkAsync(string uploadId, int index, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
    {
        using var content = new ReadOnlyMemoryContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        await SendAsync<JsonElement?>(HttpMethod.Put, $"api/v2/agent/uploads/{Id32(uploadId)}/chunks/{index}", content, HttpStatusCode.NoContent, ct)
            .ConfigureAwait(false);
    }

    public Task<SaveBackup> CompleteUploadAsync(string uploadId, CancellationToken ct = default) =>
        SendAsync<SaveBackup>(HttpMethod.Post, $"api/v2/agent/uploads/{Id32(uploadId)}/complete", null, HttpStatusCode.Created, ct);

    public async Task AbortUploadAsync(string uploadId, CancellationToken ct = default) =>
        await SendAsync<JsonElement?>(HttpMethod.Delete, $"api/v2/agent/uploads/{Id32(uploadId)}", null, HttpStatusCode.NoContent, ct)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<SaveBackup>> ListBackupsAsync(string? gameKey = null, CancellationToken ct = default)
    {
        var path = "api/v2/agent/backups" + (gameKey is null ? "" : "?gameKey=" + Uri.EscapeDataString(gameKey));
        var page = await SendAsync<BackupPage>(HttpMethod.Get, path, null, HttpStatusCode.OK, ct).ConfigureAwait(false);
        return page.Data;
    }

    public Task<JsonElement> ReportCommandResultAsync(long commandId, CommandResult result, CancellationToken ct = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, $"api/v2/agent/commands/{commandId}/result",
            JsonContent.Create(result, options: Wire.Options), HttpStatusCode.OK, ct);

    private sealed record BackupPage(IReadOnlyList<SaveBackup> Data);

    /// <summary>An upload id is server-made 32-hex; anything else never reaches a URL.</summary>
    private static string Id32(string id) =>
        id.Length == 32 && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            ? id
            : throw new ApiException("The server sent an upload id this agent does not accept.");

    private async Task<T> SendAsync<T>(HttpMethod method, string path, HttpContent? content, HttpStatusCode expected, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, _server.Resolve(path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode != expected)
        {
            throw await ApiException.FromResponseAsync(response, ct).ConfigureAwait(false);
        }
        if (expected == HttpStatusCode.NoContent) return default!;
        try
        {
            var value = await response.Content.ReadFromJsonAsync<T>(Wire.Options, ct).ConfigureAwait(false);
            return value ?? throw new ApiException(response.StatusCode, null, "The server sent an empty answer.");
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            // A proxy or captive portal answering 200 with a web page: not the server.
            throw new ApiException(HttpStatusCode.BadGateway, null, "The server's answer was not what GameTracker sends. Is a proxy in the way?");
        }
    }
}
