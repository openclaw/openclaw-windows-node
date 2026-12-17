// Which conversation a chat page shows, for the Gateway viewer declaration (sessions.viewers.set).
// Navigation commits a session before the composer renders it, so for that short gap the requested
// session is what the page shows (the web UI declares its route the same way). Once the composer has
// rendered its answer to the request, the composer's thread is the truth again, including the chat
// view's own fallback when a conversation disappears.
// After the page mounts the composer from another chat provider (a switch to another saved Gateway, or a
// new operator client), the request and the conversation it carries over were chosen on the previous
// Gateway. The page then declares nothing until the composer shows a conversation the current provider
// lists, or a new-chat draft of its own. Unconfirmed navigation waits the same way: neither history nor
// notification activation identifies the Gateway that supplied the key.
//
// Usage (ChatPage):
//   _shown.Request(sessionKey, sessions, provider, currentDraft);
//   _shown.HandedOff(sessionKey);          // the page asked the composer to show it, or the composer committed it
//   _shown.EndUnhandedRequest();           // another surface took it, or a mount has nothing pending
//   _shown.ComposerRendered();             // the composer projected a different conversation
//   _shown.Mounting(provider);             // before mounting the composer from a provider
//   _shown.ComposerShows(listedChat, threadId); // after each projection
//   ChatVisibilityPolicy.DeclaredChat(shown && !_shown.AwaitingListedChat, _shown.Requested, composerChat, ...);

using OpenClaw.Shared;

namespace OpenClawTray.Chat;

/// <summary>Tracks a requested conversation until the composer has rendered its answer. UI thread only.</summary>
internal sealed class ChatShownConversation
{
    private bool _handedOff;
    private (object Provider, string Key)? _promotion;
    // Weak: comparing providers must not keep a detached one, and the history it loaded, alive while the page
    // stays open. A provider that was collected counts as another provider.
    private WeakReference<object>? _provider;

    /// <summary>The session navigation asked for and the composer has not rendered yet; null otherwise.</summary>
    public string? Requested { get; private set; }

    /// <summary>
    /// True from a mount from another provider, or a restored chat the current Gateway does not list, until the
    /// composer shows a conversation its provider lists, or a new-chat draft of its own: nothing on screen is known
    /// to belong to the current Gateway before that.
    /// </summary>
    public bool AwaitingListedChat { get; private set; }

    /// <summary>The page mounts the composer from <paramref name="provider"/>.</summary>
    public void Mounting(object provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        // Even the first mount may follow a switch since navigation checked the roster.
        if ((_provider is not null || Requested is not null) && !IsPrevious(provider))
            AwaitingListedChat = true;
        _provider = new WeakReference<object>(provider);
    }

    private bool IsPrevious(object provider) =>
        _provider is { } known && known.TryGetTarget(out var previous) && ReferenceEquals(previous, provider);

    /// <summary>
    /// The mounted composer projected its inputs; <paramref name="listedChat"/> when it shows a conversation its
    /// provider lists or a new-chat draft of its own, which ends the wait after a mount from another provider.
    /// </summary>
    public void ComposerShows(bool listedChat, string? threadId)
    {
        // A refresh of the chat being left cannot confirm the pending destination.
        if (listedChat && (Requested is null || Requested == threadId))
            AwaitingListedChat = false;
    }

    /// <summary>Navigation committed <paramref name="sessionKey"/>; the composer has not been asked yet.</summary>
    public void Request(string? sessionKey, SessionInfo[]? sessions = null, object? provider = null,
        ChatDraft? currentDraft = null)
    {
        Requested = string.IsNullOrWhiteSpace(sessionKey) ? null : sessionKey;
        if (Requested is not null)
        {
            // Returning from Settings need not change the retained composer's projection.
            var retained = provider is not null && IsPrevious(provider) &&
                currentDraft is { IsCompleted: false } && currentDraft.Key == Requested;
            var promoted = _promotion is { } active && ReferenceEquals(active.Provider, provider) &&
                active.Key == Requested;
            AwaitingListedChat = !retained && !promoted &&
                sessions?.Any(session => session.IsGatewayListed && session.Key == sessionKey) != true;
        }
        _handedOff = false;
    }

    // Replacing the draft in Workspace history synchronously queues the created key again. The
    // creation confirms just this navigation, not a subsequent toast for a possibly deleted key.
    public void Promote(object provider, string sessionKey, Action replaceInHistory)
    {
        _promotion = (provider, sessionKey);
        try
        {
            Request(sessionKey, provider: provider);
            replaceInHistory();
        }
        finally
        {
            _promotion = null;
        }
    }

    /// <summary>The page asked the composer to show <paramref name="sessionKey"/> (selection or mount).</summary>
    public void HandedOff(string sessionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        Requested = sessionKey;
        _handedOff = true;
    }

    /// <summary>
    /// The composer projected another conversation. After a hand-off that projection is the answer to the
    /// request (the root renders a requested chat at once, compose-only until it exists), so the request
    /// ends; before the hand-off it is the previous chat and the request stands.
    /// </summary>
    public void ComposerRendered()
    {
        if (!_handedOff) return;
        Requested = null;
        _handedOff = false;
    }

    /// <summary>
    /// The page will not hand the request to the composer (the WebView2 fallback took the session, or a
    /// native mount has nothing pending), so a request that was never handed off ends; a handed-off one
    /// still waits for the composer's render.
    /// </summary>
    public void EndUnhandedRequest()
    {
        if (!_handedOff) Requested = null;
    }

    public void Clear()
    {
        Requested = null;
        _handedOff = false;
    }
}
