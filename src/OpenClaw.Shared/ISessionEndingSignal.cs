namespace OpenClaw.Shared;

/// <summary>
/// Observes Windows end-session requests, not ordinary application exit. Workers should
/// pause new work while signaled. A request can mean logoff, shutdown, restart, or app
/// servicing; it does not establish that the whole system is shutting down.
/// </summary>
public interface ISessionEndingSignal
{
    /// <summary>
    /// Completes when a session end is requested. Capture once before waiting, for example
    /// with <see cref="Task.WhenAny(Task, Task)"/>. If Windows cancels the request, new reads
    /// return a fresh pending task; previously captured tasks remain completed. If the
    /// process survives confirmed servicing, it stays signaled unless Windows cancels.
    /// </summary>
    Task WhenSessionEnding { get; }

    /// <summary>Whether the current request has begun and has not been canceled.</summary>
    bool IsSessionEnding => WhenSessionEnding.IsCompletedSuccessfully;
}
