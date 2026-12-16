using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

public sealed class ChatMarkdownLinkActionCallbacksTests
{
    [Fact]
    public void DeferredLinkDispatch_FallsBackExternallyOnlyWhenInlineOpenIsRejected()
    {
        var uri = new Uri("https://example.com/article");
        var externalTargets = new List<Uri>();

        Assert.True(ChatMarkdownLinkActionCallbacks.OpenInlineOrFallback(
            uri, _ => true, externalTargets.Add));
        Assert.Empty(externalTargets);

        Assert.False(ChatMarkdownLinkActionCallbacks.OpenInlineOrFallback(
            uri, _ => false, externalTargets.Add));
        Assert.Equal([uri], externalTargets);
    }

    [Fact]
    public void PreviewSourceGenerationChangesOnlyWhenItsContextChanges()
    {
        var callbacks = new ChatMarkdownLinkActionCallbacks();
        var sourceChanges = 0;
        callbacks.PreviewSourceChanged += () => sourceChanges++;
        var first = (Session: "session-a", Epoch: 3L);
        callbacks.Update(null, null, null, null, null, first);
        var initialGeneration = callbacks.PreviewSourceGeneration;
        Assert.Equal(1, sourceChanges);

        callbacks.Update(null, null, null, null, null, (Session: "session-a", Epoch: 3L));
        Assert.Equal(initialGeneration, callbacks.PreviewSourceGeneration);
        Assert.Equal(1, sourceChanges);

        callbacks.Update(null, null, null, null, null, (Session: "session-b", Epoch: 3L));
        Assert.Equal(initialGeneration + 1, callbacks.PreviewSourceGeneration);
        Assert.Equal(2, sourceChanges);
    }

    [Fact]
    public async Task DelegatesKeepTheirIdentityAndDispatchToTheLatestRender()
    {
        var callbacks = new ChatMarkdownLinkActionCallbacks();
        var uri = new Uri("https://example.com/article");
        var inlineCalls = new List<string>();
        var previewCalls = new List<string>();
        var retryCalls = new List<string>();
        callbacks.Update(
            _ => false,
            () => false,
            (_, _) => Task.FromResult<ChatMarkdownPreviewResult?>(null),
            _ => false,
            _ => { });
        var inlineDelegate = callbacks.OpenInlineLink;
        var externalDelegate = callbacks.OpenExternally;
        var previewDelegate = callbacks.LoadPreview;
        var canLoadPreviewDelegate = callbacks.CanLoadPreview;
        var retryDelegate = callbacks.RetryLinkReader;

        callbacks.Update(
            target => { inlineCalls.Add(target.AbsoluteUri); return true; },
            () => true,
            (target, _) =>
            {
                previewCalls.Add(target.AbsoluteUri);
                return Task.FromResult<ChatMarkdownPreviewResult?>(
                    new("Current title", null, () => true));
            },
            target => target == uri,
            retryCalls.Add);

        Assert.Same(inlineDelegate, callbacks.OpenInlineLink);
        Assert.Same(externalDelegate, callbacks.OpenExternally);
        Assert.Same(previewDelegate, callbacks.LoadPreview);
        Assert.Same(canLoadPreviewDelegate, callbacks.CanLoadPreview);
        Assert.Same(retryDelegate, callbacks.RetryLinkReader);
        Assert.True(inlineDelegate(uri));
        Assert.True(externalDelegate());
        Assert.True(canLoadPreviewDelegate(uri));
        var preview = await previewDelegate(uri, CancellationToken.None);
        Assert.Equal("Current title", preview?.Title);
        Assert.True(preview?.IsCurrent());
        retryDelegate("reader-tab");
        Assert.Equal([uri.AbsoluteUri], inlineCalls);
        Assert.Equal([uri.AbsoluteUri], previewCalls);
        Assert.Equal(["reader-tab"], retryCalls);
    }
}
