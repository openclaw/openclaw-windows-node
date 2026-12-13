using OpenClaw.Shared;

namespace OpenClawTray.Services;

/// <summary>Publishes the runtime anchor's session messages to background readers.</summary>
internal sealed class WindowsSessionEndingSignal : ISessionEndingSignal
{
    private volatile TaskCompletionSource _ending = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task WhenSessionEnding => _ending.Task;

    // Called only by the anchor's window procedure, never by a reader.
    internal void ObserveWindowMessage(uint message, bool endConfirmed, uint reason)
    {
        const uint queryEndSession = 0x0011, endSession = 0x0016;
        const uint closeApp = 0x1, logoff = 0x80000000;
        if (message != queryEndSession && message != endSession)
            return;
        // Restart Manager also sends these messages to close individual apps for servicing.
        if ((reason & (closeApp | logoff)) == closeApp)
            return;

        if (message == queryEndSession || endConfirmed)
            _ending.TrySetResult();
        else if (_ending.Task.IsCompleted)
            _ending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
