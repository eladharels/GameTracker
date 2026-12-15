using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GameTracker.Agent;

/// <summary>
/// The agent's log file, <c>agent.log</c> in the data folder: what the Activity tab shows,
/// kept across restarts. Bounded: past <see cref="MaxBytes"/> it is renamed to
/// <c>agent.log.1</c> (replacing the previous one) and a new file is started, so it never
/// holds more than about twice that. It holds only the Activity log's lines, which never
/// carry a password; anything shaped like a token, a JWT or a session cookie is masked all the
/// same. The file takes the ACL of the data folder it is in: <c>%LOCALAPPDATA%</c> by default
/// (the user, SYSTEM and Administrators); a <c>--data-dir</c> elsewhere inherits that folder's.
/// A log that cannot be written is never a reason for the agent to stop.
/// </summary>
public sealed partial class FileLog
{
    public const long MaxBytes = 1024 * 1024;

    private readonly string _path;
    private readonly long _maxBytes;
    private readonly TimeProvider _clock;
    private readonly Lock _lock = new();

    public FileLog(string path, long maxBytes = MaxBytes, TimeProvider? clock = null)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _maxBytes = maxBytes;
        _clock = clock ?? TimeProvider.System;
    }

    public string Path => _path;

    public void Write(string text)
    {
        var clean = Clean(text);
        if (clean is null) return;
        var line = _clock.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) + " " + clean + Environment.NewLine;
        var bytes = Encoding.UTF8.GetBytes(line);
        lock (_lock)
        {
            try
            {
                var info = new FileInfo(_path);
                if (info.Exists && info.Length + bytes.Length > _maxBytes)
                {
                    try
                    {
                        File.Move(_path, _path + ".1", overwrite: true);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Something holds the file without FILE_SHARE_DELETE (a log viewer), so
                        // it cannot be rotated. Keep appending for a while, but never past
                        // twice the cap: the bound holds whatever else is open (Architect N4).
                        if (info.Length + bytes.Length > 2 * _maxBytes) return;
                    }
                }
                using var file = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
                file.Write(bytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Logging is best effort; the Activity tab still shows the line.
            }
        }
    }

    /// <summary>One printable line, with anything shaped like a token or a credential masked.</summary>
    public static string? Clean(string? text)
    {
        var line = Api.ApiException.Sanitize(text);
        if (line is null) return null;
        line = TokenPattern().Replace(line, "gt_pat_[hidden]");
        line = SessionCookiePattern().Replace(line, "$1gt_session=[hidden]");
        line = JwtPattern().Replace(line, "[jwt hidden]");
        return BearerPattern().Replace(line, "Bearer [hidden]");
    }

    [GeneratedRegex(@"gt_pat_[A-Za-z0-9_\-]+")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"Bearer\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerPattern();

    // Pairing handles the browser session cookie (a JWT): neither may reach the file (CISO N6).
    [GeneratedRegex(@"(__Host-)?gt_session=[^\s;,]+")]
    private static partial Regex SessionCookiePattern();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+")]
    private static partial Regex JwtPattern();
}
