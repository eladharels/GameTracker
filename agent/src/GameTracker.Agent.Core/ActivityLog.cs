namespace GameTracker.Agent;

public sealed record ActivityEntry(DateTimeOffset At, string Text);

/// <summary>
/// The last <see cref="Capacity"/> things the agent did, for the window. In memory only:
/// what happened before the agent started is in the web app's history, not here.
/// </summary>
public sealed class ActivityLog
{
    public const int Capacity = 200;

    private readonly Lock _lock = new();
    private readonly Queue<ActivityEntry> _entries = new();
    private readonly TimeProvider _clock;

    public ActivityLog(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    /// <summary>Raised, on the thread that added it, with the new entry.</summary>
    public event Action<ActivityEntry>? Added;

    public void Add(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        // One printable line of at most 300 characters: some of it is the server's words.
        // Token-shaped text is masked here too, so neither the window nor agent.log shows one.
        var clean = FileLog.Clean(text);
        if (clean is null) return;
        var entry = new ActivityEntry(_clock.GetUtcNow(), clean);
        lock (_lock)
        {
            _entries.Enqueue(entry);
            while (_entries.Count > Capacity) _entries.Dequeue();
        }
        Added?.Invoke(entry);
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<ActivityEntry> Entries()
    {
        lock (_lock) return _entries.Reverse().ToList();
    }
}
