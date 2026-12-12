using System.Diagnostics;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

public sealed class TraceLogForwarderTests
{
    [Fact]
    public void ForwardsOnlyWarningAndErrorEvents()
    {
        var warnings = new List<string>();
        var errors = new List<string>();
        var forwarder = new TraceLogForwarder(warnings.Add, errors.Add);
        var source = new TraceSource("setup-ui-test", SourceLevels.All);
        source.Listeners.Clear();
        source.Listeners.Add(forwarder);

        source.TraceEvent(TraceEventType.Information, 0, "ignored info");
        source.TraceEvent(TraceEventType.Warning, 0, "Setup completion failed ({0}).", "InvalidOperationException");
        source.TraceEvent(TraceEventType.Error, 0, "Recovery failed.");
        source.TraceEvent(TraceEventType.Critical, 0, "Bad {0} template {", "unmatched");
        // Logger reports its own write failures through WriteLine; forwarding them would loop.
        forwarder.WriteLine("logger write failure");
        forwarder.Write("debug output");

        Assert.Equal(["[trace] Setup completion failed (InvalidOperationException)."], warnings);
        Assert.Equal(["[trace] Recovery failed.", "[trace] Bad {0} template {"], errors);
    }
}
