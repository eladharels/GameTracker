using System.Diagnostics;
using System.Text.Json;

namespace GameTracker.Agent.Ludusavi;

/// <summary>One game in a Ludusavi `--api` answer.</summary>
/// <param name="SaveFolder">The deepest folder holding every one of the game's save files, or
/// null when they share none (different drives). What "Open save folder" opens.</param>
/// <param name="Paths">Every file path the answer lists for the game: for a restore, where
/// each file WILL BE written (after any redirect).</param>
/// <param name="Registry">How many registry keys the answer lists for the game.</param>
public sealed record LudusaviGame(string Title, string Decision, string Change, long Bytes, int Files, bool Failed, string? SaveFolder = null,
    IReadOnlyList<string>? Paths = null, int Registry = 0);

/// <summary>A parsed `--api` answer.</summary>
public sealed record LudusaviResult(IReadOnlyDictionary<string, LudusaviGame> Games, bool SomeGamesFailed, IReadOnlyList<string> UnknownGames);

/// <summary>Why Ludusavi failed, so callers never decide by the message text.</summary>
public enum LudusaviFailure
{
    Failed,
    /// <summary>The program is not there, or is not the pinned build.</summary>
    Missing,
    /// <summary>The pinned game list (the manifest) is not pinned, not downloadable, or not
    /// the pinned file.</summary>
    GameList,
    /// <summary>A game folder holds a secondary manifest (<c>.ludusavi.yaml</c>) Ludusavi would
    /// merge into the pinned one (<see cref="SecondaryManifests"/>).</summary>
    UntrustedManifest,
}

/// <summary>
/// What the agent asks of Ludusavi. <see cref="LudusaviRunner"/> is the real one; tests (and
/// the window's self-test) stand in for it, so the service is tested on every OS without a
/// process (Architect, AG-3 part 1).
/// </summary>
public interface ILudusavi
{
    /// <summary>The pinned manifest's identity (its SHA-256), or null when there is none.</summary>
    string? ManifestId { get; }

    /// <summary>Puts the pinned manifest in place before a run that needs it, and returns a
    /// lease that keeps it from being changed: hold it until the run is over.</summary>
    Task<IDisposable> PrepareAsync(CancellationToken ct = default);

    Task<string> VersionAsync(CancellationToken ct = default);

    Task<LudusaviResult> PreviewBackupAsync(CancellationToken ct = default);

    Task<LudusaviResult> BackupAsync(string backupPath, IReadOnlyList<string> titles, CancellationToken ct = default);

    Task<string?> FindBySteamIdAsync(string steamAppId, CancellationToken ct = default);

    /// <summary>What restoring <paramref name="title"/> from <paramref name="restorePath"/>
    /// would write, with the config in <paramref name="configDir"/>. Writes nothing.</summary>
    Task<LudusaviResult> PreviewRestoreAsync(string configDir, string restorePath, string title, CancellationToken ct = default);

    /// <summary>Restores <paramref name="title"/>: the SAME config and folder as the preview
    /// that was checked. The archive cannot change between the two; the folders it writes to
    /// can, so the agent checks the targets again right before calling this (PLAN R5).</summary>
    Task<LudusaviResult> RestoreAsync(string configDir, string restorePath, string title, CancellationToken ct = default);
}

/// <summary>Ludusavi could not be run, or did not answer as documented.</summary>
public sealed class LudusaviException : Exception
{
    public LudusaviFailure Reason { get; }

    public LudusaviException(string message, LudusaviFailure reason) : base(message) => Reason = reason;
    public LudusaviException(string message) : this(message, LudusaviFailure.Failed) { }
    public LudusaviException() : this("Ludusavi failed.") { }
    public LudusaviException(string message, Exception inner) : this(message, LudusaviFailure.Failed, inner) { }
    public LudusaviException(string message, LudusaviFailure reason, Exception inner) : base(message, inner) => Reason = reason;
}

/// <summary>
/// Runs the bundled Ludusavi, and nothing else (PLAN: the agent never runs any other program).
/// SPIKE finding 1: started with stdin CLOSED (with a pipe attached it waits forever), stdout
/// read in full and parsed as JSON, stderr kept for the log, and a timeout that kills the
/// whole process tree. Arguments go through ArgumentList, never a command line, so a game
/// name cannot become a flag or a second command; game names also follow a `--`.
/// </summary>
public sealed class LudusaviRunner : ILudusavi
{
    private readonly string _exe;
    private readonly string _configDir;
    private readonly string? _expectedSha256;
    private readonly ManifestStore? _manifest;

    /// <param name="exe">The ludusavi executable.</param>
    /// <param name="configDir">The agent's own Ludusavi config folder (--config).</param>
    /// <param name="expectedSha256">The pinned hash; null only for a development build
    /// pointed at an unpinned binary on purpose (the CLI's --ludusavi-unpinned).</param>
    /// <param name="manifest">Where the pinned manifest comes from; null only in tests,
    /// which never run a real Ludusavi.</param>
    public LudusaviRunner(string exe, string configDir, string? expectedSha256, ManifestStore? manifest = null)
    {
        _exe = exe;
        _configDir = configDir;
        _expectedSha256 = expectedSha256;
        _manifest = manifest;
    }

    public string ConfigDir => _configDir;

    public string? ManifestId => _manifest?.Id;

    public Task<IDisposable> PrepareAsync(CancellationToken ct = default) =>
        _manifest?.EnsureAsync(ct) ?? Task.FromResult<IDisposable>(NoLease.Instance);

    private sealed class NoLease : IDisposable
    {
        public static readonly NoLease Instance = new();
        public void Dispose() { }
    }

    public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromMinutes(10);

    public async Task<string> VersionAsync(CancellationToken ct = default)
    {
        var (stdout, _) = await RunAsync(["--version"], TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        // "ludusavi 0.31.0"
        var parts = stdout.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 ? parts[1] : stdout.Trim();
    }

    /// <summary>What a backup of every game would contain: titles, sizes, New/Different/Same.</summary>
    public async Task<LudusaviResult> PreviewBackupAsync(CancellationToken ct = default)
    {
        var (stdout, _) = await RunAsync(
            Offline("backup", "--preview", "--api"), DefaultTimeout, ct).ConfigureAwait(false);
        return Parse(stdout);
    }

    /// <summary>Backs up the named games into <paramref name="backupPath"/>.</summary>
    public async Task<LudusaviResult> BackupAsync(string backupPath, IReadOnlyList<string> titles, CancellationToken ct = default)
    {
        if (titles.Count == 0) throw new ArgumentException("Name at least one game.", nameof(titles));
        var args = Offline("backup", "--force", "--api", "--path", backupPath, "--");
        args.AddRange(titles);
        var (stdout, _) = await RunAsync(args, DefaultTimeout, ct).ConfigureAwait(false);
        return Parse(stdout);
    }

    /// <summary>The manifest title for a Steam app id, or null.</summary>
    public async Task<string?> FindBySteamIdAsync(string steamAppId, CancellationToken ct = default)
    {
        if (steamAppId.Length is 0 or > 10 || !steamAppId.All(char.IsAsciiDigit)) return null;
        try
        {
            var (stdout, _) = await RunAsync(
                Offline("find", "--api", "--steam-id", steamAppId),
                TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            var result = Parse(stdout);
            return result.Games.Keys.FirstOrDefault();
        }
        catch (LudusaviException)
        {
            // `find` exits non-zero when nothing matches.
            return null;
        }
    }

    public async Task<LudusaviResult> PreviewRestoreAsync(string configDir, string restorePath, string title, CancellationToken ct = default)
    {
        var args = OfflineIn(configDir, "restore", "--preview", "--api", "--path", restorePath, "--", title);
        var (stdout, _) = await RunAsync(args, DefaultTimeout, ct).ConfigureAwait(false);
        return Parse(stdout);
    }

    public async Task<LudusaviResult> RestoreAsync(string configDir, string restorePath, string title, CancellationToken ct = default)
    {
        var args = OfflineIn(configDir, "restore", "--force", "--api", "--path", restorePath, "--", title);
        var (stdout, _) = await RunAsync(args, DefaultTimeout, ct).ConfigureAwait(false);
        return Parse(stdout);
    }

    /// <summary>The agent's config and NO manifest download, then the command. Both are
    /// Ludusavi's GLOBAL options, so they go before the sub-command (0.31 refuses them after
    /// it). EVERY command goes through here: Ludusavi never downloads a manifest; the pinned
    /// PRIMARY one is put in place by <see cref="ManifestStore"/>. Secondary manifests in game
    /// folders are NOT turned off by any flag: the service refuses to run while one exists
    /// (<see cref="SecondaryManifests"/>).</summary>
    private List<string> Offline(params string[] command) => OfflineIn(_configDir, command);

    /// <summary>A restore runs with its OWN config folder (its redirect, its staging folder,
    /// no roots and no manifest: a restore reads the backup, not the game list).</summary>
    private static List<string> OfflineIn(string configDir, params string[] command)
    {
        var args = new List<string> { "--config", configDir, "--no-manifest-update" };
        args.AddRange(command);
        return args;
    }

    internal static LudusaviResult Parse(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            // Ludusavi documents an empty stdout on some errors (SPIKE finding 1).
            throw new LudusaviException("Ludusavi gave no answer.");
        }
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            var games = new Dictionary<string, LudusaviGame>(StringComparer.Ordinal);
            if (root.TryGetProperty("games", out var gamesEl) && gamesEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var g in gamesEl.EnumerateObject())
                {
                    long bytes = 0;
                    int files = 0;
                    var failed = false;
                    var paths = new List<string>();
                    var registry = 0;
                    if (g.Value.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var f in filesEl.EnumerateObject())
                        {
                            files++;
                            paths.Add(f.Name);
                            if (f.Value.TryGetProperty("bytes", out var b) && b.TryGetInt64(out var n)) bytes += n;
                            if (f.Value.TryGetProperty("failed", out var fl) && fl.ValueKind == JsonValueKind.True) failed = true;
                        }
                    }
                    if (g.Value.TryGetProperty("registry", out var regEl) && regEl.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var r in regEl.EnumerateObject())
                        {
                            registry++;
                            if (r.Value.TryGetProperty("failed", out var rf) && rf.ValueKind == JsonValueKind.True) failed = true;
                        }
                    }
                    games[g.Name] = new LudusaviGame(
                        g.Name, Str(g.Value, "decision") ?? "", Str(g.Value, "change") ?? "", bytes, files, failed, CommonFolder(paths),
                        paths, registry);
                }
            }
            var someFailed = false;
            var unknown = new List<string>();
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                someFailed = errors.TryGetProperty("someGamesFailed", out var sf) && sf.ValueKind == JsonValueKind.True;
                if (errors.TryGetProperty("unknownGames", out var ug) && ug.ValueKind == JsonValueKind.Array)
                {
                    unknown.AddRange(ug.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
                }
            }
            return new LudusaviResult(games, someFailed, unknown);
        }
        catch (JsonException e)
        {
            throw new LudusaviException("Ludusavi's answer was not the JSON it documents.", e);
        }
    }

    /// <summary>The deepest folder that contains every file: "C:/a/b/x.sav" and "C:/a/c/y.sav"
    /// give "C:\a" (in the OS's separators). Null for no files or no common folder.</summary>
    internal static string? CommonFolder(IReadOnlyList<string> files)
    {
        if (files.Count == 0) return null;
        string[] Parts(string p) => p.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var common = Parts(files[0]);
        var length = common.Length - 1;   // the first file's folder
        foreach (var f in files.Skip(1))
        {
            var parts = Parts(f);
            var n = 0;
            while (n < length && n < parts.Length - 1 && string.Equals(parts[n], common[n], StringComparison.OrdinalIgnoreCase)) n++;
            length = n;
        }
        if (length == 0) return null;
        var folder = string.Join(Path.DirectorySeparatorChar, common.Take(length));
        // A drive ("C:") alone is not a save folder, and a POSIX path keeps its root.
        if (length == 1 && folder.EndsWith(':')) return null;
        var first = files[0].Replace('\\', '/');
        return first.StartsWith('/') ? Path.DirectorySeparatorChar + folder : folder;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Opens the exe so it cannot be replaced or deleted while it is open (Windows
    /// honours the sharing mode), hashes it from that handle, and returns the handle: the
    /// caller keeps it open until the process has started, so the file that was checked is
    /// the file that runs.</summary>
    private FileStream? OpenVerified()
    {
        if (!File.Exists(_exe))
        {
            throw new LudusaviException($"Ludusavi is missing: {_exe}", LudusaviFailure.Missing);
        }
        if (_expectedSha256 is null) return null;
        var handle = new FileStream(_exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!string.Equals(LudusaviPin.Sha256Of(handle), _expectedSha256, StringComparison.Ordinal))
            {
                throw new LudusaviException(
                    "The Ludusavi program next to the agent is not the version this agent was built with. Reinstall the agent.",
                    LudusaviFailure.Missing);
            }
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private async Task<(string Stdout, string Stderr)> RunAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        using var verified = OpenVerified();
        var psi = new ProcessStartInfo(_exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _configDir,
        };
        // Every command passes --config, so Ludusavi never reads the user's own config, and
        // that config turns off its update check (release.check: false).
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new LudusaviException($"Ludusavi could not be started: {e.Message}", e);
        }
        verified?.Dispose();
        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            throw new LudusaviException($"Ludusavi did not finish within {timeout.TotalMinutes:0} minutes and was stopped.");
        }
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        // Exit codes: 0 ok; 1 a game failed (the JSON says which); anything else is a failure
        // to run at all. A non-zero exit with JSON is still parsed by the caller.
        if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
        {
            var detail = new string(stderr.Where(c => !char.IsControl(c) || c == ' ').Take(300).ToArray()).Trim();
            throw new LudusaviException($"Ludusavi exited with code {process.ExitCode}{(detail.Length > 0 ? ": " + detail : ".")}");
        }
        return (stdout, stderr);
    }
}
