using System.Net;
using System.Security.Cryptography;

namespace GameTracker.Agent.Ludusavi;

/// <summary>
/// Puts the PINNED manifest where Ludusavi reads it (<c>manifest.yaml</c> in the agent's
/// Ludusavi config folder). It is downloaded only from the pin's URL, hashed while it streams
/// to a temporary file, and moved into place only when the hash matches; a file already there
/// is used only when it hashes to the pin. Ludusavi itself always runs with
/// <c>--no-manifest-update</c>, so this is the only way a manifest arrives.
/// </summary>
public sealed class ManifestStore
{
    /// <summary>The manifest was 17.9 MB in December 2026; this bounds a hostile answer.</summary>
    public const long MaxBytes = 64L * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly ManifestPin? _pin;
    private readonly string _configDir;

    public ManifestStore(HttpClient http, ManifestPin? pin, string configDir)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _pin = pin;
        _configDir = configDir ?? throw new ArgumentNullException(nameof(configDir));
    }

    public string FilePath => Path.Combine(_configDir, "manifest.yaml");

    /// <summary>The pinned hash: the manifest's identity (null when unpinned).</summary>
    public string? Id => _pin is { IsPinned: true } ? _pin.Sha256 : null;

    public const string Unpinned =
        "This agent build has no pinned game list (the Ludusavi manifest), so it cannot look for saves. Install a released build of the agent.";

    /// <summary>Makes sure the pinned manifest is in place. Throws
    /// <see cref="LudusaviException"/> (reason <see cref="LudusaviFailure.GameList"/>) when it
    /// is not pinned, cannot be downloaded, or does not match.</summary>
    public async Task EnsureAsync(CancellationToken ct = default)
    {
        if (_pin is not { IsPinned: true } pin) throw new LudusaviException(Unpinned, LudusaviFailure.GameList);
        if (File.Exists(FilePath) && Hash(FilePath) == pin.Sha256) return;

        Directory.CreateDirectory(_configDir);
        var temp = FilePath + ".download";
        try
        {
            using (var response = await Get(pin.Url, ct).ConfigureAwait(false))
            {
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    throw new LudusaviException($"The game list could not be downloaded (the server answered {(int)response.StatusCode}).", LudusaviFailure.GameList);
                }
                if (response.Content.Headers.ContentLength > MaxBytes) throw TooLarge();
                await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxBytes) throw TooLarge();
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                await file.FlushAsync(ct).ConfigureAwait(false);
                var got = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (got != pin.Sha256)
                {
                    throw new LudusaviException(
                        "The downloaded game list is not the one this agent is pinned to, so it was not used.", LudusaviFailure.GameList);
                }
            }
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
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
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new LudusaviException("The game list could not be downloaded: no answer in time.", LudusaviFailure.GameList, e);
        }
    }

    private static LudusaviException TooLarge() =>
        new("The game list download was larger than any real one; it was not used.", LudusaviFailure.GameList);

    private static string Hash(string path) => LudusaviPin.Sha256OfFile(path);
}
