using GameTracker.Agent.Api;

namespace GameTracker.Agent.Automation;

/// <summary>
/// "Is this backup still on the server?" for one automatic pass. The owner's whole list is
/// fetched once, on first need. The server caps it at the owner's newest <see cref="OwnerListCap"/>
/// across ALL computers, so when it comes back that full, a backup missing from it may only
/// be older than the rest (a rarely played game): that game's own list decides, once per
/// game per pass. Without that, such a game was uploaded in full on every pass, and the
/// server's dedupe answered with the same old row, so it never stopped (CISO B2).
/// </summary>
internal sealed class StoredBackups(AgentApi api)
{
    /// <summary>The server's cap on <c>GET /api/v2/agent/backups</c> without a game (MAX_LIST).
    /// A list this long is treated as cut off.</summary>
    internal const int OwnerListCap = 500;

    private HashSet<long>? _ids;
    private bool _truncated;
    private readonly Dictionary<string, HashSet<long>> _perGame = new(StringComparer.Ordinal);

    public async Task<bool> ContainsAsync(string gameKey, long? id, CancellationToken ct)
    {
        if (id is not { } wanted) return false;
        if (_ids is null)
        {
            var all = await api.ListBackupsAsync(null, ct).ConfigureAwait(false);
            _ids = all.Select(b => b.Id).ToHashSet();
            _truncated = all.Count >= OwnerListCap;
        }
        if (_ids.Contains(wanted)) return true;
        if (!_truncated) return false;
        if (!_perGame.TryGetValue(gameKey, out var ids))
        {
            ids = (await api.ListBackupsAsync(gameKey, ct).ConfigureAwait(false)).Select(b => b.Id).ToHashSet();
            _perGame[gameKey] = ids;
        }
        return ids.Contains(wanted);
    }
}
