using System.Net;
using System.Security.Cryptography;

namespace GameTracker.Agent.Ludusavi;

/// <summary>
/// Puts the PINNED primary manifest where Ludusavi reads it (<c>manifest.yaml</c> in the
/// agent's Ludusavi config folder). It is downloaded only from the pin's URL, hashed while it
/// streams to a temporary file, moved into place, and hashed AGAIN from a handle that stays
/// open until the caller's Ludusavi run is over: the file that was checked is the file
/// Ludusavi reads (the same rule as the exe, <c>LudusaviRunner.OpenVerified</c>; CISO N1).
/// Ludusavi always runs with <c>--no-manifest-update</c>, so it never downloads one itself.
///
/// This covers the PRIMARY manifest only. Ludusavi 0.31 also merges SECONDARY manifests
/// (<c>.ludusavi.yaml</c> in a game's install folder) from every configured root; the agent
/// refuses to run while one is present (<see cref="SecondaryManifests"/>, CISO B1).
///
/// Not safe to call concurrently: it uses one fixed temporary name. Every caller runs under
/// <c>AgentService</c>'s single work lock, which is what makes that sound.
/// </summary>
public sealed class ManifestStore
{
    /// <summary>The manifest was 17.9 MB in December 2026; this bounds a hostile answer.</summary>
    public const long MaxBytes = 64L * 1024 * 1024;

    /// <summary>The whole download, body included: with ResponseHeadersRead the client's own
    /// timeout stops at the headers, and a stalled body would hold the work lock forever.</summary>
    public static readonly TimeSpan DefaultDownloadTimeout = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly ManifestPin? _pin;
    private readonly string _configDir;
    private readonly TimeSpan _downloadTimeout;

    public ManifestStore(HttpClient http, ManifestPin? pin, string configDir, TimeSpan? downloadTimeout = null)
    {
        _downloadTimeout = downloadTimeout ?? DefaultDownloadTimeout;
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _pin = pin;
        _configDir = configDir ?? throw new ArgumentNullException(nameof(configDir));
    }

    public string FilePath => Path.Combine(_configDir, "manifest.yaml");

    /// <summary>The pinned hash: the manifest's identity (null when unpinned).</summary>
    public string? Id => _pin is { IsPinned: true } ? _pin.Sha256 : null;

    public const string Unpinned =
        "This agent build has no pinned game list (the Ludusavi manifest), so it cannot look for saves. Install a released build of the agent.";

    /// <summary>Makes sure the pinned manifest is in place and returns a handle on it that
    /// lets others READ it but not change, rename or delete it; dispose it when the Ludusavi
    /// run is over. Throws <see cref="LudusaviException"/> (reason
    /// <see cref="LudusaviFailure.GameList"/>) when it is not pinned, cannot be downloaded or
    /// written, or does not match.</summary>
    public async Task<IDisposable> EnsureAsync(CancellationToken ct = default)
    {
        if (_pin is not { IsPinned: true } pin) throw new LudusaviException(Unpinned, LudusaviFailure.GameList);
        try
        {
            if (File.Exists(FilePath))
            {
                var held = OpenHeld();
                if (Sha256Of(held) == pin.Sha256) return held;
                held.Dispose();
            }
            Directory.CreateDirectory(_configDir);
            await DownloadAsync(pin, ct).ConfigureAwait(false);
            var placed = OpenHeld();
            if (Sha256Of(placed) != pin.Sha256)
            {
                // Changed between the move and this handle: never let Ludusavi read it.
                placed.Dispose();
                TryDelete(FilePath);
                throw new LudusaviException("The game list changed on disk after it was checked, so it was not used.", LudusaviFailure.GameList);
            }
            return placed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Defender scanning a fresh 18 MB file, a full disk: the scan must still report
            // its games, which it does only for a LudusaviException (Architect N1).
            throw new LudusaviException($"The game list could not be written: {e.Message}", LudusaviFailure.GameList, e);
        }
    }

    private FileStream OpenHeld() => new(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

    private static string Sha256Of(FileStream stream)
    {
        stream.Position = 0;
        var hash = LudusaviPin.Sha256Of(stream);
        stream.Position = 0;
        return hash;
    }

    private async Task DownloadAsync(ManifestPin pin, CancellationToken ct)
    {
        var temp = FilePath + ".download";
        using var clock = CancellationTokenSource.CreateLinkedTokenSource(ct);
        clock.CancelAfter(_downloadTimeout);
        try
        {
            using (var response = await Get(pin.Url, clock.Token).ConfigureAwait(false))
            {
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    throw new LudusaviException($"The game list could not be downloaded (the server answered {(int)response.StatusCode}).", LudusaviFailure.GameList);
                }
                if (response.Content.Headers.ContentLength > MaxBytes) throw TooLarge();
                await using var body = await response.Content.ReadAsStreamAsync(clock.Token).ConfigureAwait(false);
                await using var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await body.ReadAsync(buffer, clock.Token).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxBytes) throw TooLarge();
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), clock.Token).ConfigureAwait(false);
                }
                file.Flush(flushToDisk: true);
                var got = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (got != pin.Sha256)
                {
                    throw new LudusaviException(
                        "The downloaded game list is not the one this agent is pinned to, so it was not used.", LudusaviFailure.GameList);
                }
            }
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, FilePath, overwrite: true);
                    break;
                }
                catch (Exception e) when (attempt < 5 && e is IOException or UnauthorizedAccessException)
                {
                    // Antivirus and indexers hold a freshly written file for a moment.
                    await Task.Delay(50 * attempt, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new LudusaviException("The game list could not be downloaded: no answer in time.", LudusaviFailure.GameList, e);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private async Task<HttpResponseMessage> Get(string url, CancellationToken ct)
    {
        try
        {
            return await _http.GetAsync(new Uri(url), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new LudusaviException($"The game list could not be downloaded: {e.Message}", LudusaviFailure.GameList, e);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the next run, which overwrites it.
        }
    }

    private static LudusaviException TooLarge() =>
        new("The game list download was larger than any real one; it was not used.", LudusaviFailure.GameList);
}
