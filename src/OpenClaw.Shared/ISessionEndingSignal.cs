namespace OpenClaw.Shared;

/// <summary>
/// Observes Windows end-session requests, not ordinary application exit. Workers can use
/// this to pause new work during logoff, shutdown, restart, or app servicing. A request
/// does not establish that the whole system is shutting down.
/// </summary>
public interface ISessionEndingSignal
{
    /// <summary>
    /// Completes when a session end is requested. Capture once before waiting, for example
    /// with <see cref="Task.WhenAny(Task, Task)"/>. If Windows cancels the request, new reads
    /// return a fresh pending task; previously captured tasks remain completed. After
    /// confirmation, the signal stays set for this process unless Windows sends a cancellation.
    /// </summary>
    Task WhenSessionEnding { get; }

    /// <summary>Whether the current request has begun and has not been canceled.</summary>
    bool IsSessionEnding => WhenSessionEnding.IsCompletedSuccessfully;
}
