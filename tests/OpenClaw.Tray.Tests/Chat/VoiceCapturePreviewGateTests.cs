using System.Collections.Generic;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests.Chat;

public sealed class VoiceCapturePreviewGateTests
{
    [Fact]
    public void QueuedPartial_AfterComplete_DoesNotRestoreTheClearedPreview()
    {
        var queued = new Queue<Action>();
        string? shown = null;
        var gate = new VoiceCapturePreviewGate();
        gate.Post(queued.Enqueue, () => true, () => shown = "partial");
        Assert.Single(queued);
        Assert.Null(shown);
        queued.Dequeue()();
        Assert.Equal("partial", shown);

        gate.Post(queued.Enqueue, () => true, () => shown = "late partial");
        gate.Complete(surfaceStillCurrent: true, () => shown = null);
        Assert.Null(shown);
        queued.Dequeue()();

        Assert.Null(shown);
    }

    [Fact]
    public void QueuedPartial_IsDroppedWhenTheSurfaceChangesBeforeItRuns()
    {
        var queued = new Queue<Action>();
        var current = true;
        var applied = false;
        new VoiceCapturePreviewGate().Post(queued.Enqueue, () => current, () => applied = true);
        Assert.Single(queued);

        current = false;
        queued.Dequeue()();

        Assert.False(applied);
    }

    [Fact]
    public void Complete_AfterTheSurfaceMovedOn_EndsTheGateWithoutClearing()
    {
        var gate = new VoiceCapturePreviewGate();
        var cleared = false;

        gate.Complete(surfaceStillCurrent: false, () => cleared = true);

        Assert.False(cleared);
        Assert.False(gate.TryApply(captureIsCurrent: true));
    }

    [Fact]
    public void PartialBeforeEnd_StillReachesThePreview()
    {
        var gate = new VoiceCapturePreviewGate();
        string? shown = null;
        if (gate.TryApply(captureIsCurrent: true))
            shown = "hello";
        gate.End();
        Assert.Equal("hello", shown);
        Assert.False(gate.TryApply(captureIsCurrent: true));
    }

    [Fact]
    public void DelayedPartial_AfterFreshRecording_CannotRestoreTheOldPreview()
    {
        var dispatcher = new Queue<Action>();
        string? shown = null;
        var first = new VoiceCapturePreviewGate();
        first.Post(dispatcher.Enqueue, () => true, () => shown = "old partial");
        first.Complete(surfaceStillCurrent: true, () => shown = null);

        var second = new VoiceCapturePreviewGate();
        second.Post(dispatcher.Enqueue, () => true, () => shown = "new partial");
        dispatcher.Dequeue()();
        Assert.Null(shown);

        dispatcher.Dequeue()();
        Assert.Equal("new partial", shown);
    }
}
