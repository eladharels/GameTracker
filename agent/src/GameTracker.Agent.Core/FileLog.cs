using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GameTracker.Agent;

/// <summary>
/// The agent's log file, <c>agent.log</c> in the data folder: what the Activity tab shows,
/// kept across restarts. Bounded: past <see cref="MaxBytes"/> it is renamed to
/// <c>agent.log.1</c> (replacing the previous one) and a new file is started, so it never
/// holds more than about twice that. It holds only the Activity log's lines, which never
/// carry a password; anything shaped like a token is masked all the same.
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
                    File.Move(_path, _path + ".1", overwrite: true);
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
        return BearerPattern().Replace(line, "Bearer [hidden]");
    }

    [GeneratedRegex(@"gt_pat_[A-Za-z0-9_\-]+")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"Bearer\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerPattern();
}
