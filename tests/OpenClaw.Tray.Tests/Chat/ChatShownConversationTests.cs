using OpenClaw.Shared;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests.Chat;

/// <summary>
/// The requested conversation a chat page declares between navigation and the composer's render, and
/// the hand-back to the composer's thread afterwards (including the chat view's own fallback).
/// </summary>
public sealed class ChatShownConversationTests
{
    [Fact]
    public void Promotion_SurvivesTheHistoryRewriteBeforeTheRosterArrives()
    {
        var shown = new ChatShownConversation();
        var provider = new object();
        shown.Mounting(provider);
        shown.Promote(provider, "agent:main:created", () => shown.Request("agent:main:created", [], provider));
        Assert.False(shown.AwaitingListedChat);

        shown.Promote(provider, "agent:main:created", () => shown.Request("agent:main:created", [], new object()));
        Assert.True(shown.AwaitingListedChat);
    }

    [Fact]
    public void Promotion_DoesNotAuthorizeALaterToastAfterRemoval()
    {
        var shown = new ChatShownConversation();
        var provider = new object();
        shown.Mounting(provider);
        shown.Promote(provider, "agent:main:x", () => { });
        Assert.False(shown.AwaitingListedChat);
        shown.Clear();

        shown.Request("agent:main:x", [], provider);
        Assert.True(shown.AwaitingListedChat);
    }

    [Fact]
    public void EventOnlyRowAndRefreshOfPreviousChat_CannotConfirmPendingNavigation()
    {
        var shown = new ChatShownConversation();
        shown.Request("agent:main:x", [new SessionInfo { Key = "agent:main:x", IsGatewayListed = false }]);
        shown.HandedOff("agent:main:x");
        shown.ComposerShows(true, "agent:main:y");
        Assert.True(shown.AwaitingListedChat);

        shown.ComposerShows(true, "agent:main:x");
        Assert.False(shown.AwaitingListedChat);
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
}
