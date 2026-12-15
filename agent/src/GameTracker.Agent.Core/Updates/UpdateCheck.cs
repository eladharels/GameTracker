using System.Text.Json;
using GameTracker.Agent.Api;

namespace GameTracker.Agent.Updates;

/// <summary>What the server publishes next to the installer (gametracker-agent.json).</summary>
public sealed record PublishedAgent(Version Version, string Sha256);

/// <summary>
/// "Is there a newer agent?" (AG-6 part 2, Option B). The owner chose no auto-update, so the
/// agent only ASKS and TELLS: it reads the server's small JSON, compares versions, and the
/// window offers a button that opens the browser at the installer. It never downloads or runs
/// anything itself. The request goes through the agent's one HttpClient (no redirects, the
/// pairing's https-or-loopback address) and carries no token: the file is public.
/// </summary>
public sealed class UpdateCheck
{
    public const string ManifestPath = "download/gametracker-agent.json";
    public const string InstallerPath = "download/gametracker-agent.exe";
    public const int MaxManifestBytes = 4096;

    /// <summary>At most one check this often: the notice is advice, never urgent.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly Version _own;
    private DateTimeOffset? _lastCheck;

    public UpdateCheck(HttpClient http, Version own, TimeProvider? clock = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _own = own ?? throw new ArgumentNullException(nameof(own));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>True when <see cref="CheckIfDueAsync"/> would ask the server now. The window
    /// reads this BEFORE it reads settings.json, so its 30-second tick costs nothing between
    /// checks (Architect review).</summary>
    public bool IsDue
    {
        get
        {
            var now = _clock.GetUtcNow();
            return _lastCheck is not { } last || now - last >= Interval || now < last;
        }
    }

    /// <summary>The newer version the server publishes, once found; null otherwise.</summary>
    public Version? Available { get; private set; }

    /// <summary>The agent's own version (the assembly's, which CI stamps).</summary>
    public static Version OwnVersion() => Version.TryParse(AgentHttp.Version, out var v) ? v : new Version(0, 0, 0);

    /// <summary>Where the window's button points: the installer on the agent's own server.
    /// With the version it is about, as <c>?v=</c>: the site's CDN tells browsers to keep a
    /// download for hours, so a browser that fetched an older installer would be handed that
    /// copy again (the web page's MOB-46 fix, the same way). nginx ignores the query.</summary>
    public static Uri InstallerUri(ServerAddress server, Version? version = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server.Resolve(version is null ? InstallerPath : $"{InstallerPath}?v={Uri.EscapeDataString(version.ToString())}");
    }

    /// <summary>Asks the server, unless it was asked less than <see cref="Interval"/> ago.
    /// Any failure (no file yet, the server down, a malformed answer) leaves the last answer
    /// as it was: a notice that cannot be checked is simply not shown.</summary>
    public async Task<Version?> CheckIfDueAsync(ServerAddress server, CancellationToken ct, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(server);
        var now = _clock.GetUtcNow();
        if (!force && !IsDue) return Available;
        _lastCheck = now;
        var published = await FetchAsync(server, ct).ConfigureAwait(false);
        if (published is not null) Available = published.Version > _own ? published.Version : null;
        return Available;
    }

    private async Task<PublishedAgent?> FetchAsync(ServerAddress server, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, server.Resolve(ManifestPath));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentLength > MaxManifestBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[MaxManifestBytes + 1];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false)) > 0) read += n;
            return read > MaxManifestBytes ? null : Parse(buffer.AsSpan(0, read));
        }
        catch (Exception e) when (e is HttpRequestException or IOException or (TaskCanceledException and not OperationCanceledException { CancellationToken.IsCancellationRequested: true }))
        {
            return null;
        }
    }

    /// <summary>{"version":"0.2.57","sha256":"…64 hex…"}, or null when it is not that.
    /// <para>EVERY version in this feature is exactly three numbers, MAJOR.MINOR.BUILD: the
    /// agent's own (Directory.Build.props, 0.2.&lt;run&gt;), the publish job's (its regex), and
    /// the web page's comparison (agentDownload.js). System.Version compares a missing part as
    /// -1, so "0.3" would read as OLDER than "0.3.0"; refusing anything but three parts keeps
    /// the three comparisons (C#, JavaScript, the publish job's sort -V) identical.</para>
    /// <para>The sha256 is informational: the agent never downloads the installer, so it checks
    /// nothing against it; it is there for a person comparing a download by hand.</para></summary>
    public static PublishedAgent? Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.String) return null;
            if (!root.TryGetProperty("sha256", out var h) || h.ValueKind != JsonValueKind.String) return null;
            var text = v.GetString()!;
            var hash = h.GetString()!;
            if (text.Length > 32 || !IsThreePart(text) || !Version.TryParse(text, out var version)) return null;
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) return null;
            return new PublishedAgent(version, hash.ToLowerInvariant());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Exactly MAJOR.MINOR.BUILD, each 1 to 9 digits.</summary>
    public static bool IsThreePart(string text)
    {
        var parts = text.Split('.');
        return parts.Length == 3 && parts.All(p => p.Length is > 0 and <= 9 && p.All(char.IsAsciiDigit));
    }
}
