using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests.Chat;

/// <summary>
/// The requested conversation a chat page declares between navigation and the composer's render, and
/// the hand-back to the composer's thread afterwards (including the chat view's own fallback).
/// </summary>
public sealed class ChatShownConversationTests
{
    [Fact]
    public void Request_LastsUntilTheComposerRendersAfterTheHandOff()
    {
        var shown = new ChatShownConversation();

        shown.Request("agent:main:b");
        // A render of the previous chat before the page asked the composer does not end the request.
        shown.ComposerRendered();
        Assert.Equal("agent:main:b", shown.Requested);

        shown.HandedOff("agent:main:b");
        Assert.Equal("agent:main:b", shown.Requested);
        shown.ComposerRendered();
        Assert.Null(shown.Requested);

        // Later renders (for example the fallback after the chat disappears) follow the composer.
        shown.ComposerRendered();
        Assert.Null(shown.Requested);
    }

    [Fact]
    public void NewRequestAfterAHandOff_WaitsForItsOwnHandOff()
    {
        var shown = new ChatShownConversation();
        shown.Request("agent:main:b");
        shown.HandedOff("agent:main:b");

        shown.Request("agent:main:c");
        shown.ComposerRendered();

        Assert.Equal("agent:main:c", shown.Requested);
    }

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

    [Fact]
    public void BlankRequestsAndRemovalLeaveNothingRequested()
    {
        var shown = new ChatShownConversation();
        shown.Request(" ");
        Assert.Null(shown.Requested);

        shown.Request("agent:main:b");
        shown.Clear();
        Assert.Null(shown.Requested);
        Assert.Throws<ArgumentException>(() => shown.HandedOff(""));
    }
}
