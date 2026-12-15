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

    /// <summary>Tells the server a restore is about to replace files (AG-5). From then on the
    /// owner can no longer cancel it on the web. A <c>not_found</c> answer means the request
    /// was cancelled, timed out or is not this computer's: nothing may be replaced.</summary>
    public Task<AgentCommandStatus> StartCommandAsync(long commandId, CancellationToken ct = default) =>
        SendAsync<AgentCommandStatus>(HttpMethod.Post, $"api/v2/agent/commands/{commandId}/start", null, HttpStatusCode.OK, ct);

    /// <summary>
    /// Streams a stored backup into <paramref name="destination"/>: at most
    /// <paramref name="expectedBytes"/> bytes (the size the server recorded; a longer or
    /// shorter body is refused), hashed on the way. Returns the SHA-256 of what arrived and
    /// the server's own header for it. The caller compares both with the recorded hash.
    /// </summary>
    public async Task<(string Sha256, string? HeaderSha256)> DownloadBackupAsync(long backupId, long expectedBytes, Stream destination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        using var request = new HttpRequestMessage(HttpMethod.Get, _server.Resolve($"api/v2/agent/backups/{backupId}/content"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/problem+json"));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw await ApiException.FromResponseAsync(response, ct).ConfigureAwait(false);
        }
        if (response.Content.Headers.ContentLength is { } declared && declared != expectedBytes)
        {
            throw new ApiException(HttpStatusCode.BadGateway, null, "The backup the server sent is not the size it recorded.");
        }
        var header = response.Headers.TryGetValues("X-Content-SHA256", out var values) ? values.FirstOrDefault() : null;
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > expectedBytes) throw new ApiException(HttpStatusCode.BadGateway, null, "The backup the server sent is larger than it recorded.");
            hash.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        if (total != expectedBytes) throw new ApiException(HttpStatusCode.BadGateway, null, "The backup download ended early.");
        return (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), header);
    }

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
