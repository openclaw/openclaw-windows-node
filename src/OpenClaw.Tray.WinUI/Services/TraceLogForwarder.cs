// <summary>
// Forwards Trace warnings and errors into the tray log. Setup UI components (OpenClaw.SetupEngine.UI)
// report failures through System.Diagnostics.Trace, which otherwise reaches no file, so setup completion
// failures were missing from openclaw-tray.log and diagnostics bundles.
// Usage:
//   System.Diagnostics.Trace.Listeners.Add(new TraceLogForwarder(Logger.Warn, Logger.Error));
//   Trace.TraceWarning("Setup completion failed ({0}).", error.GetType().Name); // now logged as WARN
// </summary>
using System.Diagnostics;
using System.Globalization;

namespace OpenClawTray.Services;

/// <summary>
/// Forwards only warning, error and critical trace events. Plain Write/WriteLine output is ignored:
/// Debug output and the logger's own failure reports use it, so forwarding it would duplicate every log
/// line or feed logger failures back into the logger.
/// </summary>
internal sealed class TraceLogForwarder(Action<string> warn, Action<string> error) : TraceListener
{
    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id,
        string? message) => Forward(eventType, message ?? "");

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id,
        string? format, params object?[]? args)
    {
        var message = format ?? "";
        if (args is { Length: > 0 })
        {
            try { message = string.Format(CultureInfo.InvariantCulture, message, args); }
            catch (FormatException) { /* Keep the unformatted template rather than dropping the event. */ }
        }
        Forward(eventType, message);
    }

    public override void Write(string? message) { }
    public override void WriteLine(string? message) { }

    private void Forward(TraceEventType eventType, string message)
    {
        switch (eventType)
        {
            case TraceEventType.Critical:
            case TraceEventType.Error:
                error("[trace] " + message);
                break;
            case TraceEventType.Warning:
                warn("[trace] " + message);
                break;
        }
    }
}
