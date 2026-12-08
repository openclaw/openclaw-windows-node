using System.Runtime.CompilerServices;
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
    public void MountFromAnotherProvider_WaitsForAListedChat_ThoughTheCarriedChatIsHandedOffAndRendered()
    {
        var shown = new ChatShownConversation();
        var previous = new object();
        var current = new object();

        shown.Mounting(previous);
        Assert.False(shown.AwaitingListedChat);
        shown.Mounting(previous);
        Assert.False(shown.AwaitingListedChat);

        // A switch to another saved Gateway: the page hands the chat it carries over to the new mount.
        shown.Mounting(current);
        shown.HandedOff("agent:main:previous");
        Assert.True(shown.AwaitingListedChat);
        // The new Gateway does not list that chat, so the chat view shows it compose-only.
        shown.ComposerRendered();
        shown.ComposerShows(listedChat: false);
        Assert.True(shown.AwaitingListedChat);
        Assert.Null(shown.Requested);
        // Removal and new requests do not end the wait; only a listed chat does.
        shown.Clear();
        shown.Request("agent:main:next");
        Assert.True(shown.AwaitingListedChat);
        shown.ComposerShows(listedChat: true);
        Assert.False(shown.AwaitingListedChat);

        // Another mount from the same provider does not wait again.
        shown.Mounting(current);
        Assert.False(shown.AwaitingListedChat);
        Assert.Throws<ArgumentNullException>(() => shown.Mounting(null!));
    }

    [Fact]
    public void RestoredChat_WaitsForAListedChat_UnlessTheGatewayListsItOrTheComposerShowsIt()
    {
        var shown = new ChatShownConversation();

        shown.Restored("agent:main:listed", listed: true, composerThread: "agent:main:other");
        Assert.False(shown.AwaitingListedChat);
        shown.Restored("agent:main:shown", listed: false, composerThread: "agent:main:shown");
        Assert.False(shown.AwaitingListedChat);

        // Possibly the previous Gateway's chat: history does not know which Gateway it came from.
        shown.Restored("agent:main:previous-gateway", listed: false, composerThread: "agent:main:shown");
        Assert.True(shown.AwaitingListedChat);
        // Restoring a listed chat does not end a wait; the composer showing a listed chat does.
        shown.Restored("agent:main:listed", listed: true, composerThread: null);
        Assert.True(shown.AwaitingListedChat);
        shown.ComposerShows(listedChat: true);
        Assert.False(shown.AwaitingListedChat);
    }

    [Fact]
    public void DetachedProvider_IsNotKeptAliveByTheOpenPage_AndAMountAfterItsCollectionWaits()
    {
        // The page detaches the provider when its operator client goes away and may stay open for long; the
        // tracker must not keep that provider, and the history it loaded, alive.
        var shown = new ChatShownConversation();
        var detached = MountThenDetach(shown);

        for (var pass = 0; pass < CollectionPassBudget && detached.IsAlive; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(detached.IsAlive);
        // A collected provider counts as another one.
        shown.Mounting(new object());
        Assert.True(shown.AwaitingListedChat);
    }

    private const int CollectionPassBudget = 100;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference MountThenDetach(ChatShownConversation shown)
    {
        var provider = new object();
        shown.Mounting(provider);
        return new WeakReference(provider);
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
