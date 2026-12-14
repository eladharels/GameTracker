using System.IO.Compression;
using System.Net;
using System.Text.Json;
using GameTracker.Agent.Api;
using GameTracker.Agent.Backup;

namespace GameTracker.Agent.Tests;

public class BackupPackerTests
{
    private static string GameFolder(TempDir t, string name, string mappingName, string zipContent = "zip bytes")
    {
        t.Write($"backups/{name}/mapping.yaml", $"---\nname: {mappingName}\ndrives: {{}}\nbackups: []\n");
        t.Write($"backups/{name}/backup-20260101T000000Z.zip", zipContent);
        return t.Combine("backups", name);
    }

    [Theory]
    [InlineData("Celeste", "Celeste")]
    [InlineData("'It''s Here'", "It's Here")]
    [InlineData("\"Say \\\"Hi\\\"\"", "Say \"Hi\"")]
    public void Mapping_name_reads_plain_and_quoted_forms(string yamlValue, string expected)
    {
        using var t = new TempDir();
        var file = t.Write("mapping.yaml", $"---\nname: {yamlValue}\n");
        Assert.Equal(expected, BackupPacker.MappingName(file));
    }

    [Fact]
    public void The_game_folder_is_found_by_its_mapping_not_its_folder_name()
    {
        using var t = new TempDir();
        GameFolder(t, "Q2VsZXN0ZQ", "Celeste");
        GameFolder(t, "Celeste", "Not Celeste");
        Assert.Equal(t.Combine("backups", "Q2VsZXN0ZQ"), BackupPacker.FindGameFolder(t.Combine("backups"), "Celeste"));
        Assert.Null(BackupPacker.FindGameFolder(t.Combine("backups"), "Hades"));
    }

    [Fact]
    public void Packing_is_deterministic_and_holds_exactly_the_mapping_and_the_zip()
    {
        using var t = new TempDir();
        var folder = GameFolder(t, "g", "Game");
        var a = BackupPacker.Pack(folder, t.Combine("out", "a.gtsave"));
        Thread.Sleep(1100);
        File.SetLastWriteTimeUtc(Path.Combine(folder, "mapping.yaml"), DateTime.UtcNow);
        var b = BackupPacker.Pack(folder, t.Combine("out", "b.gtsave"));
        // Same content, same bytes: an unchanged game hashes the same on the server.
        Assert.Equal(a.Sha256, b.Sha256);
        Assert.Equal(a.SizeBytes, new FileInfo(a.Path).Length);
        using var zip = ZipFile.OpenRead(a.Path);
        Assert.Equal(["mapping.yaml", "backup-20260101T000000Z.zip"], zip.Entries.Select(e => e.FullName));
        Assert.False(File.Exists(a.Path + ".tmp"));
    }

    [Fact]
    public void Packing_without_a_zip_fails()
    {
        using var t = new TempDir();
        t.Write("g/mapping.yaml", "name: x\n");
        Assert.Throws<FileNotFoundException>(() => BackupPacker.Pack(t.Combine("g"), t.Combine("o.gtsave")));
    }
}

public class UploaderTests
{
    private const string UploadId = "0123456789abcdef0123456789abcdef";

    private static string Backup(long size) => $$"""
        {"id":7,"gameKey":"steam:1","gameName":"G","sizeBytes":{{size}},"sha256":"{{new string('a', 64)}}",
         "agentName":"PC","sourceRoot":null,"trigger":"manual","pinned":false,"createdAt":"2026-12-14T00:00:00Z"}
        """;

    private static (AgentApi Api, FakeHandler Handler) Api(Func<FakeHandler.Seen, HttpResponseMessage> route)
    {
        var handler = new FakeHandler(route);
        var http = new HttpClient(handler);
        return (new AgentApi(http, ServerAddress.Parse("https://gt.example"), "gt_pat_test"), handler);
    }

    private static PackedBackup File10(TempDir t)
    {
        var path = t.Write("p.gtsave", "0123456789");
        return new PackedBackup(path, 10, BackupPacker.Sha256(path), "z");
    }

    [Fact]
    public async Task Sends_each_chunk_in_order_then_completes()
    {
        using var t = new TempDir();
        var (api, h) = Api(r => r.Path switch
        {
            "/api/v2/agent/uploads" => FakeHandler.Json(HttpStatusCode.Created,
                $$"""{"uploadId":"{{UploadId}}","chunkSize":4,"chunkCount":3,"expiresAt":"2026-12-14T01:00:00Z"}"""),
            var p when p.Contains("/chunks/", StringComparison.Ordinal) => FakeHandler.Empty(HttpStatusCode.NoContent),
            var p when p.EndsWith("/complete", StringComparison.Ordinal) => FakeHandler.Json(HttpStatusCode.Created, Backup(10)),
            _ => FakeHandler.Empty(HttpStatusCode.NotFound),
        });
        var packed = File10(t);
        var saved = await new Uploader(api).UploadAsync(packed, "steam:1", "G", "manual", @"C:\Users\x");

        Assert.Equal(7, saved.Id);
        var create = JsonDocument.Parse(h.Requests[0].Body!).RootElement;
        Assert.Equal(10, create.GetProperty("sizeBytes").GetInt64());
        Assert.Equal(packed.Sha256, create.GetProperty("sha256").GetString());
        Assert.Equal("manual", create.GetProperty("trigger").GetString());
        Assert.Equal("Bearer gt_pat_test", h.Requests[0].Headers["Authorization"]);
        var chunks = h.Requests.Where(r => r.Path.Contains("/chunks/", StringComparison.Ordinal)).ToList();
        Assert.Equal(["0123", "4567", "89"], chunks.Select(c => System.Text.Encoding.ASCII.GetString(c.Bytes!)));
        Assert.Equal($"/api/v2/agent/uploads/{UploadId}/chunks/2", chunks[2].Path);
        Assert.EndsWith("/complete", h.Requests[^1].Path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_transient_chunk_failure_is_retried_after_Retry_After()
    {
        using var t = new TempDir();
        var failures = 1;
        var waits = new List<TimeSpan>();
        var (api, h) = Api(r =>
        {
            if (r.Path == "/api/v2/agent/uploads")
                return FakeHandler.Json(HttpStatusCode.Created, $$"""{"uploadId":"{{UploadId}}","chunkSize":16,"chunkCount":1,"expiresAt":"2026-12-14T01:00:00Z"}""");
            if (r.Path.Contains("/chunks/", StringComparison.Ordinal) && failures-- > 0)
            {
                var resp = FakeHandler.Json(HttpStatusCode.TooManyRequests, """{"code":"rate_limited","title":"Too many"}""");
                resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(9));
                return resp;
            }
            if (r.Path.Contains("/chunks/", StringComparison.Ordinal)) return FakeHandler.Empty(HttpStatusCode.NoContent);
            return FakeHandler.Json(HttpStatusCode.Created, Backup(10));
        });
        await new Uploader(api, delay: (d, _) => { waits.Add(d); return Task.CompletedTask; })
            .UploadAsync(File10(t), "steam:1", "G", "manual", null);
        Assert.Equal([TimeSpan.FromSeconds(9)], waits);
        Assert.Equal(2, h.Requests.Count(r => r.Path.Contains("/chunks/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_refused_chunk_aborts_the_upload()
    {
        using var t = new TempDir();
        var (api, h) = Api(r =>
        {
            if (r.Path == "/api/v2/agent/uploads")
                return FakeHandler.Json(HttpStatusCode.Created, $$"""{"uploadId":"{{UploadId}}","chunkSize":16,"chunkCount":1,"expiresAt":"2026-12-14T01:00:00Z"}""");
            if (r.Method == HttpMethod.Delete) return FakeHandler.Empty(HttpStatusCode.NoContent);
            return FakeHandler.Json(HttpStatusCode.Conflict, """{"code":"conflict","title":"Conflict","detail":"The upload is not open."}""");
        });
        var e = await Assert.ThrowsAsync<ApiException>(() => new Uploader(api).UploadAsync(File10(t), "steam:1", "G", "manual", null));
        Assert.Equal("The upload is not open.", e.Message);
        Assert.Equal("conflict", e.Code);
        Assert.Contains(h.Requests, r => r.Method == HttpMethod.Delete && r.Path == $"/api/v2/agent/uploads/{UploadId}");
    }

    [Fact]
    public async Task A_plan_that_does_not_match_the_file_is_refused_before_any_byte()
    {
        using var t = new TempDir();
        var (api, h) = Api(r => r.Method == HttpMethod.Delete
            ? FakeHandler.Empty(HttpStatusCode.NoContent)
            : FakeHandler.Json(HttpStatusCode.Created, $$"""{"uploadId":"{{UploadId}}","chunkSize":4,"chunkCount":99,"expiresAt":"2026-12-14T01:00:00Z"}"""));
        await Assert.ThrowsAsync<ApiException>(() => new Uploader(api).UploadAsync(File10(t), "steam:1", "G", "manual", null));
        Assert.DoesNotContain(h.Requests, r => r.Path.Contains("/chunks/", StringComparison.Ordinal));
        Assert.Contains(h.Requests, r => r.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task An_upload_id_that_is_not_32_hex_never_reaches_a_url()
    {
        using var t = new TempDir();
        var (api, h) = Api(_ => FakeHandler.Json(HttpStatusCode.Created,
            """{"uploadId":"../../admin","chunkSize":16,"chunkCount":1,"expiresAt":"2026-12-14T01:00:00Z"}"""));
        await Assert.ThrowsAsync<ApiException>(() => new Uploader(api).UploadAsync(File10(t), "steam:1", "G", "manual", null));
        Assert.Single(h.Requests);
    }

    [Fact]
    public async Task A_401_is_a_revoked_token()
    {
        var (api, _) = Api(_ => FakeHandler.Json(HttpStatusCode.Unauthorized, """{"code":"unauthorized","title":"Unauthorized"}"""));
        await Assert.ThrowsAsync<TokenRejectedException>(() => api.MeAsync());
    }

    [Fact]
    public void Server_text_is_one_bounded_printable_line()
    {
        Assert.Equal("ab", ApiException.Sanitize("a\u001b[31mb".Replace("[31m", "", StringComparison.Ordinal)));
        Assert.Equal(300, ApiException.Sanitize(new string('x', 1000))!.Length);
        Assert.Null(ApiException.Sanitize("\n\t"));
    }
}
