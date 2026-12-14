using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GameTracker.Agent.Storage;

/// <summary>A custom game: one the user pointed at a save folder for.</summary>
public sealed record CustomGame(string Name, string SaveFolder);

/// <summary>What the owner set. Kept in settings.json, and never holds the token.</summary>
public sealed class AgentSettings
{
    public string? Server { get; set; }
    public string? ComputerName { get; set; }
    public long? AgentId { get; set; }
    public string? Username { get; set; }
    public List<string> GameFolders { get; set; } = [];
    public List<CustomGame> CustomGames { get; set; } = [];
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
    public string BackupWorkDir => Path.Combine(Root, "work", "backups");
    public string PackDir => Path.Combine(Root, "work", "outgoing");

    public AgentFiles(string root)
    {
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
    }

    public static string DefaultRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GameTracker Agent");

    public AgentSettings LoadSettings() => Load<AgentSettings>(SettingsPath) ?? new AgentSettings();
    public void SaveSettings(AgentSettings settings) => Save(SettingsPath, settings);
    public AgentState LoadState() => Load<AgentState>(StatePath) ?? new AgentState();
    public void SaveState(AgentState state) => Save(StatePath, state);

    private static T? Load<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
        }
        catch (JsonException e)
        {
            // Never silently reset: the owner's folders and custom games are in there.
            throw new InvalidDataException($"{Path.GetFileName(path)} is damaged and was not read: {e.Message}", e);
        }
    }

    private static void Save<T>(string path, T value)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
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
