namespace GameTracker.Agent.Storage;

/// <summary>
/// One agent at a time per data folder. The window and a <c>gt-agent</c> run share
/// settings.json, state.json, the token and Ludusavi's work folder, and two of them would
/// race on every one (Architect, AG-3 part 1). The lock is an open file the operating system
/// releases when the process ends, however it ends: there is no stale lock to clean up.
/// </summary>
public sealed class AgentLock : IDisposable
{
    public const string InUse =
        "Another GameTracker Agent (the window, or another gt-agent) is using this computer's agent folder. Close it first.";

    private readonly FileStream _file;

    private AgentLock(FileStream file) => _file = file;

    public string Path => _file.Name;

    /// <summary>The lock, or null when another process (or another handle in this one) holds it.</summary>
    public static AgentLock? TryAcquire(AgentFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        try
        {
            return new AgentLock(new FileStream(System.IO.Path.Combine(files.Root, "agent.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None));
        }
        catch (IOException e) when (HeldElsewhere(e))
        {
            return null;
        }
    }

    // Only "someone else has it open" means another agent. A disk or permission error is
    // shown as itself (CISO, AG-3 part 2), never as "another agent is running".
    private static bool HeldElsewhere(IOException e) =>
        !OperatingSystem.IsWindows()
        || (e.HResult & 0xFFFF) is 32 or 33;   // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION

    public void Dispose() => _file.Dispose();
}
