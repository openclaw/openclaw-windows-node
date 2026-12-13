namespace OpenClaw.Shared;

/// <summary>Observes Windows logoff or shutdown, not ordinary application exit.</summary>
public interface ISessionEndingSignal
{
    /// <summary>
    /// Completes when a session end is requested. Capture once before waiting, for example
    /// with <see cref="Task.WhenAny(Task, Task)"/>. If Windows cancels the request, new reads
    /// return a fresh pending task; previously captured tasks remain completed.
    /// </summary>
    Task WhenSessionEnding { get; }

    /// <summary>Whether the current request has begun and has not been canceled.</summary>
    bool IsSessionEnding => WhenSessionEnding.IsCompletedSuccessfully;
}
