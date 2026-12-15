using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameTracker.Agent.Api;

/// <summary>The wire format: camelCase, nulls omitted (the server treats an omitted
/// heartbeat field as "keep the last value"), enums as their spec strings.</summary>
internal static class Wire
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

// The shapes below are openapi/gametracker-v2.yaml's, field for field. A field the server
// adds later is ignored on read; nothing here is sent that the spec does not name
// (the server refuses unknown fields).

public sealed record AgentSelf(long Id, string Name, string Username, DateTimeOffset PairedAt, DateTimeOffset? LastSeenAt);

public sealed record HeartbeatSummary(
    int Discovered, int WithSaves, int Changed, int NeverBackedUp, int Failed,
    IReadOnlyDictionary<string, int> BySource);

public sealed record HeartbeatRequest(string? AgentVersion, string? LudusaviVersion, string? OsVersion, HeartbeatSummary? Summary);

public sealed record AgentCommand(long Id, string Kind, long? BackupId, string? GameKey);

public sealed record HeartbeatResult(DateTimeOffset ServerTime, IReadOnlyList<AgentCommand> Commands);

public sealed record ReportedGame(
    string Key, string Name, string Source, string? SteamAppId, string? LudusaviTitle, bool HasSaves, long? SaveBytes);

public sealed record SaveUploadCreate(
    string GameKey, string GameName, long SizeBytes, string Sha256, string Trigger, string? SourceRoot);

public sealed record SaveUpload(string UploadId, int ChunkSize, int ChunkCount, DateTimeOffset ExpiresAt);

public sealed record SaveBackup(
    long Id, string GameKey, string GameName, long SizeBytes, string Sha256, string? AgentName,
    string? SourceRoot, string Trigger, bool Pinned, DateTimeOffset CreatedAt);

public sealed record CommandResult(string State, string? ErrorCode);

/// <summary>A command as the server describes it after /start or /result (the spec's
/// AgentCommandStatus; only what the agent reads).</summary>
public sealed record AgentCommandStatus(long Id, string Kind, string State, string? ErrorCode, DateTimeOffset? StartedAt);

/// <summary>The closed set the server accepts (services/commands.js ERROR_CODES).</summary>
public static class CommandErrors
{
    public const string Busy = "busy";
    public const string GameRunning = "game_running";
    public const string UnknownGame = "unknown_game";
    public const string LudusaviMissing = "ludusavi_missing";
    public const string BackupFailed = "backup_failed";
    public const string DownloadFailed = "download_failed";
    public const string HashMismatch = "hash_mismatch";
    public const string UnsafeArchive = "unsafe_archive";
    public const string RestoreFailed = "restore_failed";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All =
    [
        Busy, GameRunning, UnknownGame, LudusaviMissing, BackupFailed,
        DownloadFailed, HashMismatch, UnsafeArchive, RestoreFailed, Other,
    ];
}

/// <summary>Why a backup was taken (the spec's SaveTrigger).</summary>
public static class SaveTriggers
{
    public const string Manual = "manual";
    public const string Scheduled = "scheduled";
    public const string AfterExit = "after_exit";
    public const string BeforeRestore = "before_restore";
}

/// <summary>Where an installed game came from (the spec's AgentGameSource).</summary>
public static class GameSources
{
    public const string Steam = "steam";
    public const string Epic = "epic";
    public const string Gog = "gog";
    public const string Ea = "ea";
    public const string Ubisoft = "ubisoft";
    public const string Folder = "folder";
    public const string Custom = "custom";

    public static readonly IReadOnlyList<string> All = [Steam, Epic, Gog, Ea, Ubisoft, Folder, Custom];
}
