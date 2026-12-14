using OpenClaw.Shared;

namespace OpenClawTray.Services;

/// <summary>Publishes the runtime anchor's session messages to background readers.</summary>
internal sealed class WindowsSessionEndingSignal : ISessionEndingSignal
{
    private volatile TaskCompletionSource _ending = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task WhenSessionEnding => _ending.Task;

    // Called only by the anchor's window procedure, never by a reader.
    internal void ObserveWindowMessage(uint message, bool endConfirmed)
    {
        const uint queryEndSession = 0x0011, endSession = 0x0016;
        if (message != queryEndSession && message != endSession)
            return;

        if (message == queryEndSession || endConfirmed)
            _ending.TrySetResult();
        else if (_ending.Task.IsCompleted)
            _ending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
