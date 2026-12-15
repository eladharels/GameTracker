using GameTracker.Agent.Api;

namespace GameTracker.Agent.Restore;

/// <summary>A restore that stopped, with the closed error code the web app is told
/// (<see cref="CommandErrors"/>). Nothing on the PC was replaced unless the code is
/// <see cref="CommandErrors.RestoreFailed"/> from the restore itself.</summary>
public sealed class RestoreFailedException : Exception
{
    public string ErrorCode { get; }

    public RestoreFailedException(string errorCode, string message) : base(message) => ErrorCode = errorCode;
    public RestoreFailedException(string errorCode, string message, Exception inner) : base(message, inner) => ErrorCode = errorCode;
    public RestoreFailedException() : this(CommandErrors.Other, "The restore failed.") { }
    public RestoreFailedException(string message) : this(CommandErrors.Other, message) { }
    public RestoreFailedException(string message, Exception inner) : this(CommandErrors.Other, message, inner) { }
}
