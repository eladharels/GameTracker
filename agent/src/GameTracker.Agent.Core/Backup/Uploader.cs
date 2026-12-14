using GameTracker.Agent.Api;

namespace GameTracker.Agent.Backup;

/// <summary>
/// Sends a packed backup in the server's chunks (R7): declare size and SHA-256, PUT each
/// chunk, complete. The server hashes what it received and refuses a mismatch, so the
/// agent's hash is a declaration, not a proof. A chunk that fails transiently is retried;
/// anything else aborts the upload so its reservation is released at once.
/// </summary>
public sealed class Uploader
{
    private readonly AgentApi _api;
    private readonly int _attempts;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public const int MaxChunkSize = 8 * 1024 * 1024;

    public Uploader(AgentApi api, int attempts = 3, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _api = api;
        _attempts = attempts;
        _delay = delay ?? Task.Delay;
    }

    public async Task<SaveBackup> UploadAsync(PackedBackup packed, string gameKey, string gameName, string trigger, string? sourceRoot,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        var upload = await _api.CreateUploadAsync(
            new SaveUploadCreate(gameKey, gameName, packed.SizeBytes, packed.Sha256, trigger, sourceRoot), ct).ConfigureAwait(false);
        // The server's numbers decide an allocation and a loop, so they are bounded before
        // either is used (services/saves.js CHUNK_SIZE is 8 MiB).
        var plausible = upload.ChunkSize is > 0 and <= MaxChunkSize
            && upload.ChunkCount == (int)((packed.SizeBytes + upload.ChunkSize - 1) / upload.ChunkSize);
        if (!plausible)
        {
            await AbortQuietly(upload.UploadId).ConfigureAwait(false);
            throw new ApiException("The server's upload plan does not match the file.");
        }
        try
        {
            var buffer = new byte[upload.ChunkSize];
            await using var file = File.OpenRead(packed.Path);
            for (var i = 0; i < upload.ChunkCount; i++)
            {
                var read = await file.ReadAtLeastAsync(buffer, (int)Math.Min(upload.ChunkSize, packed.SizeBytes - (long)i * upload.ChunkSize), throwOnEndOfStream: true, ct)
                    .ConfigureAwait(false);
                await WithRetry(() => _api.PutChunkAsync(upload.UploadId, i, buffer.AsMemory(0, read), ct), ct).ConfigureAwait(false);
                progress?.Report((i + 1, upload.ChunkCount));
            }
            return await _api.CompleteUploadAsync(upload.UploadId, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not TokenRejectedException)
        {
            await AbortQuietly(upload.UploadId).ConfigureAwait(false);
            throw;
        }
    }

    private async Task WithRetry(Func<Task> action, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await action().ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (attempt < _attempts && IsTransient(e))
            {
                var wait = (e as ApiException)?.RetryAfter ?? TimeSpan.FromSeconds(2 * attempt);
                if (wait > TimeSpan.FromMinutes(2)) wait = TimeSpan.FromMinutes(2);
                await _delay(wait, ct).ConfigureAwait(false);
            }
        }
    }

    internal static bool IsTransient(Exception e) =>
        e is HttpRequestException || (e is ApiException api && api.IsTransient) ||
        (e is TaskCanceledException && e.InnerException is TimeoutException);

    private async Task AbortQuietly(string uploadId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await _api.AbortUploadAsync(uploadId, cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ApiException or HttpRequestException or OperationCanceledException)
        {
            // The server sweeps an abandoned upload within the hour.
        }
    }
}
