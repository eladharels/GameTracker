using System.Buffers;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameTracker.Agent.Storage;

/// <summary>A custom game: one the user pointed at a save folder for.</summary>
public sealed record CustomGame(string Name, string SaveFolder);

/// <summary>An installed game the owner linked by hand to saves Ludusavi found under another
/// title (AG-7), e.g. a game folder named differently from the game. The rules are in
/// <see cref="Games.GameLinks"/>.</summary>
public sealed record GameLink(string GameKey, string Title);

/// <summary>Saves Ludusavi found at the last scan that no game here is linked to (AG-7).</summary>
public sealed record UnmatchedSave(string Title, long Bytes, string? SaveFolder);

/// <summary>What the owner set. Kept in settings.json, and never holds the token.</summary>
public sealed class AgentSettings
{
    public string? Server { get; set; }
    public string? ComputerName { get; set; }
    public long? AgentId { get; set; }
    public string? Username { get; set; }
    public List<string> GameFolders { get; set; } = [];
    public List<CustomGame> CustomGames { get; set; } = [];
    /// <summary>Games linked by hand to the saves of a Ludusavi title (AG-7). An older agent
    /// reads the file without it and would drop it on its next save of the settings; the
    /// installer refuses a downgrade, so that only happens to a copied-back old build.</summary>
    public List<GameLink> GameLinks { get; set; } = [];
    /// <summary>The window's accent, one of <see cref="Presentation.Accents.All"/> by name
    /// (null = the default, Violet).</summary>
    public string? Accent { get; set; }
    /// <summary>The window told the owner, once, that closing it leaves the agent in the tray.</summary>
    public bool TrayHintShown { get; set; }
    /// <summary>Scheduled backups (AG-6): "off", or "1", "6", "12", "24" hours. Read through
    /// <see cref="Automation.BackupSchedule.Hours"/>: null, damaged or unknown is daily.
    /// Lenient, so one bad value here never makes the whole file unreadable.</summary>
    [JsonConverter(typeof(LenientStringConverter))]
    public string? BackupSchedule { get; set; }
    /// <summary>Back a game up when it is closed (AG-6). Null or damaged: on.</summary>
    [JsonConverter(typeof(LenientBoolConverter))]
    public bool? AfterExitBackups { get; set; }

    /// <summary>The schedule in hours, or null for off.</summary>
    [JsonIgnore]
    public int? ScheduleHours => Automation.BackupSchedule.Hours(BackupSchedule);

    /// <summary>Whether after-exit backups are on.</summary>
    [JsonIgnore]
    public bool AfterExitEnabled => AfterExitBackups ?? true;
}

/// <summary>Reads a string, a number (as its text), or anything else as null.</summary>
internal sealed class LenientStringConverter : JsonConverter<string?>
{
    public override bool HandleNull => true;

    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String: return reader.GetString();
            case JsonTokenType.Number: return Encoding.UTF8.GetString(reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan);
            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(value);
    }
}

/// <summary>Reads true or false (also as the text "true"/"on"/"yes" and "false"/"off"/"no",
/// as a person editing the file might write them), and anything else as null.</summary>
internal sealed class LenientBoolConverter : JsonConverter<bool?>
{
    public override bool HandleNull => true;

    public override bool? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.True: return true;
            case JsonTokenType.False: return false;
            case JsonTokenType.String: return Automation.BackupSchedule.TryParseOnOff(reader.GetString());
            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, bool? value, JsonSerializerOptions options)
    {
        if (value is { } v) writer.WriteBooleanValue(v);
        else writer.WriteNullValue();
    }
}

/// <summary>What one game looked like at the last scan and backup.</summary>
public sealed class GameState
{
    public string? Name { get; set; }
    public string? Source { get; set; }
    public string? LudusaviTitle { get; set; }
    public bool HasSaves { get; set; }
    public long SaveBytes { get; set; }
    /// <summary>Ludusavi's New/Different/Same at the last scan.</summary>
    public string? Change { get; set; }
    /// <summary>SHA-256 of the last Ludusavi zip that reached the server, so an unchanged
    /// game is not uploaded again.</summary>
    public string? LastUploadedZipSha256 { get; set; }
    /// <summary>SHA-256 of the newest zip Ludusavi made locally. When it differs from
    /// <see cref="LastUploadedZipSha256"/>, a backup was made but never reached the server.</summary>
    public string? LastLocalZipSha256 { get; set; }
    /// <summary>The packed archive an upload was started for and not confirmed: a lost
    /// "complete" answer may still have stored it, so the server is asked before it is sent again.</summary>
    public string? PendingUploadSha256 { get; set; }
    /// <summary>Where the saves are on this computer (Ludusavi's files' common folder, or a
    /// custom game's folder), for "Open save folder".</summary>
    public string? SaveFolder { get; set; }
    /// <summary>Where the launcher says the game is installed, for noticing that it is
    /// running (after-exit backups). Null for custom games: their folder is the saves'.</summary>
    public string? InstallDir { get; set; }
    public DateTimeOffset? LastBackupAt { get; set; }
    public long? LastBackupId { get; set; }
    public string? LastError { get; set; }
}

/// <summary>The agent's own memory: per-game state and the last scan.</summary>
public sealed class AgentState
{
    public Dictionary<string, GameState> Games { get; set; } = new(StringComparer.Ordinal);
    public DateTimeOffset? LastScanAt { get; set; }
    public List<string> LastScanProblems { get; set; } = [];
    /// <summary>Why the last scan could not check for saves (Ludusavi or its game list), or null.</summary>
    public string? LastScanError { get; set; }
    /// <summary>Steam app id to Ludusavi title (null = none), valid for one manifest.</summary>
    public Dictionary<string, string?> SteamTitles { get; set; } = new(StringComparer.Ordinal);
    public string? SteamTitlesManifest { get; set; }
    /// <summary>Saves the last scan found that no game here is linked to (AG-7): what the
    /// owner may link a game to by hand. Kept as it was when a scan could not check saves.</summary>
    public List<UnmatchedSave> UnmatchedSaves { get; set; } = [];
    /// <summary>When the last scheduled backup pass finished (AG-6), so a restart does not
    /// run one again at once.</summary>
    public DateTimeOffset? LastScheduledBackupAt { get; set; }
}

/// <summary>
/// The agent's folder (%APPDATA%\GameTracker Agent by default) and the files in it. JSON
/// writes are atomic (temp file + rename), so a crash mid-write leaves the old file.
/// </summary>
public sealed class AgentFiles
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string Root { get; }
    public string SettingsPath => Path.Combine(Root, "settings.json");
    public string StatePath => Path.Combine(Root, "state.json");
    public string TokenPath => Path.Combine(Root, "token.bin");
    public string LudusaviConfigDir => Path.Combine(Root, "ludusavi");
    public string LogPath => Path.Combine(Root, "agent.log");
    public string BackupWorkDir => Path.Combine(Root, "work", "backups");
    public string PackDir => Path.Combine(Root, "work", "outgoing");
    /// <summary>One folder per restore (download, staging, its Ludusavi config), deleted after.</summary>
    public string RestoreWorkDir => Path.Combine(Root, "work", "restores");

    public AgentFiles(string root)
    {
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
    }

    /// <summary>%LOCALAPPDATA%, never the roaming profile: with roaming profiles and DPAPI
    /// credential roaming the token would decrypt on every PC the user signs in to, and the
    /// local backup copies would sync to the profile server.</summary>
    public static string DefaultRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTracker Agent");

    public AgentSettings LoadSettings() => Load<AgentSettings>(SettingsPath) ?? new AgentSettings();
    public void SaveSettings(AgentSettings settings) => Save(SettingsPath, settings);
    /// <summary>The state, or an empty one when state.json is damaged: the next scan rebuilds
    /// it, and losing it costs one re-upload. The damaged file is kept beside it, renamed.
    /// (settings.json is different: it holds what the owner chose, so it is never reset.)</summary>
    public AgentState LoadState()
    {
        try
        {
            return Load<AgentState>(StatePath) ?? new AgentState();
        }
        catch (InvalidDataException)
        {
            var aside = StatePath + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
            File.Move(StatePath, aside, overwrite: true);
            return new AgentState();
        }
    }
    public void SaveState(AgentState state) => Save(StatePath, state);

    private static T? Load<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            // Shared for write AND delete, so reading never makes a concurrent atomic replace fail.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(stream, Json);
        }
        catch (JsonException e)
        {
            // Never silently reset: the owner's folders and custom games are in there.
            throw new InvalidDataException($"{Path.GetFileName(path)} is damaged and was not read: {e.Message}", e);
        }
    }

    /// <summary>Temp file, flushed to disk, then renamed over the old one (the pattern of
    /// settings-store.js): a power cut leaves the old file or the new one, never an empty one.
    /// The rename is retried briefly, because antivirus and indexers hold files on Windows.</summary>
    private static void Save<T>(string path, T value)
    {
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(value, Json)));
            stream.Flush(flushToDisk: true);
        }
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception e) when (attempt < 5 && e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50 * attempt);
            }
        }
    }
}

/// <summary>Where the agent token is kept between runs.</summary>
public interface ITokenStore
{
    string? Load();
    void Save(string token);
    void Delete();
}

/// <summary>
/// The token, encrypted with DPAPI for the CURRENT Windows user (PLAN: never a plain file).
/// Another account on the PC, or the file copied to another PC, cannot decrypt it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiTokenStore : ITokenStore
{
    // Not a secret: it separates this blob from any other DPAPI blob of the same user.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("GameTracker Agent token v1");
    private readonly string _path;

    public DpapiTokenStore(string path) => _path = path;

    public string? Load()
    {
        if (!File.Exists(_path)) return null;
        try
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException)
        {
            // Another user's, or another PC's: unusable, so the computer must be paired again.
            return null;
        }
    }

    public void Save(string token)
    {
        var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser);
        var temp = _path + ".tmp";
        File.WriteAllBytes(temp, blob);
        File.Move(temp, _path, overwrite: true);
    }

    public void Delete()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }
}

/// <summary>
/// DEVELOPMENT ONLY, and never on Windows: the token in a file only its owner can read.
/// The agent supports Windows; this exists so the core can be exercised on a Linux checkout.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class OwnerOnlyFileTokenStore : ITokenStore
{
    private readonly string _path;

    public OwnerOnlyFileTokenStore(string path) => _path = path;

    public string? Load() => File.Exists(_path) ? File.ReadAllText(_path).Trim() : null;

    public void Save(string token)
    {
        var temp = _path + ".tmp";
        using (var f = new FileStream(temp, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        {
            f.Write(Encoding.UTF8.GetBytes(token));
        }
        File.Move(temp, _path, overwrite: true);
    }

    public void Delete()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }
}

/// <summary>A token held in memory (tests).</summary>
public sealed class MemoryTokenStore : ITokenStore
{
    private string? _token;
    public string? Load() => _token;
    public void Save(string token) => _token = token;
    public void Delete() => _token = null;
}
