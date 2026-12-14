using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests.Chat;

/// <summary>
/// The requested conversation a chat page declares between navigation and the composer's render, and
/// the hand-back to the composer's thread afterwards (including the chat view's own fallback).
/// </summary>
public sealed class ChatShownConversationTests
{
    [Fact]
    public void RequestThatIsNeverHandedOff_EndsWhenAnotherSurfaceOrAnEmptyMountTakesOver()
    {
        var shown = new ChatShownConversation();
        shown.Request("agent:main:x");
        // The WebView2 fallback took the session, or the native chat mounts with nothing pending.
        shown.EndUnhandedRequest();
        Assert.Null(shown.Requested);

        shown.Request("agent:main:y");
        shown.HandedOff("agent:main:y");
        // A refresh with nothing pending does not end a request the composer is about to render.
        shown.EndUnhandedRequest();
        Assert.Equal("agent:main:y", shown.Requested);
    }
}
