using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

public sealed class ReactorChatMarkdownContractTests
{
    [Fact]
    public void AssistantMessages_UseSanitizedGitHubFlavoredMarkdown()
    {
        var timeline = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src",
            "OpenClaw.Tray.WinUI",
            "Chat",
            "ReactorChatTimeline.cs"));

        Assert.Contains(
            "MarkdownParserFlags.DialectGitHub | MarkdownParserFlags.NoHtml |\n                MarkdownParserFlags.HardSoftBreaks",
            timeline.Replace("\r\n", "\n", StringComparison.Ordinal),
            StringComparison.Ordinal);
        Assert.Contains(
            "var sanitized = ChatMarkdownSanitizer.Sanitize(text ?? string.Empty, preserveWebLinks: true);",
            timeline,
            StringComparison.Ordinal);
        Assert.Contains("ChatMarkdownDisclosures.Parse(sanitized)", timeline, StringComparison.Ordinal);
        // Streaming refreshes every realized row; unchanged messages must stay behind the props gate.
        Assert.Matches(
            @"Component<ChatMarkdownView, ChatMarkdownProps>\(\s*new\(text, tryCopy, compactSecondaryReading, onOpenInlineLink, openChatLinksExternally,\s*loadLinkPreview, canLoadLinkPreview, linkActionCallbacks\)",
            timeline);
        var chatRoot = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src",
            "OpenClaw.Tray.WinUI",
            "Chat",
            "OpenClawReactorChatRoot.cs"));
        Assert.Contains("UseRef<ChatMarkdownLinkActionCallbacks?>(null)", chatRoot, StringComparison.Ordinal);
        Assert.Contains("markdownLinkActionCallbacks.Update(", chatRoot, StringComparison.Ordinal);
        Assert.Contains("OnOpenInlineLink: markdownLinkActionCallbacks.OpenInlineLink", chatRoot, StringComparison.Ordinal);
        Assert.Contains("LoadLinkPreview: markdownLinkActionCallbacks.LoadPreview", chatRoot, StringComparison.Ordinal);
        Assert.Contains("CanLoadLinkPreview: markdownLinkActionCallbacks.CanLoadPreview", chatRoot, StringComparison.Ordinal);
        Assert.Contains("Image = (alt, _) =>", timeline, StringComparison.Ordinal);
        // Web-parity links: Reactor's native hyperlink (http/https/mailto only), no inert override.
        Assert.DoesNotContain("LinkBuilder =", timeline, StringComparison.Ordinal);
        // Underline-free accent links and inline-code chips are applied after reconcile.
        // Block rhythm applies to Reactor's root stack before the styling Border wraps it.
        Assert.Matches(
            @"ChatMarkdownPresentation\.WithInlineStyling\(\s*ChatMarkdownPresentation\.MessageBlocks\(\s*" +
            @"Microsoft\.UI\.Reactor\.Advanced\.Factories\.Markdown\(text, options\)",
            timeline);
        var presentation = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", "Chat", "ChatMarkdownPresentation.cs"));
        Assert.Contains("link.UnderlineStyle = Microsoft.UI.Xaml.Documents.UnderlineStyle.None;", presentation, StringComparison.Ordinal);
        Assert.Contains("TextElement.FontFamilyProperty", presentation, StringComparison.Ordinal);
        Assert.Contains("ChatThemeChanges.IsHighContrast", presentation, StringComparison.Ordinal);
        var themeChanges = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", "Chat", "ChatThemeChanges.cs"));
        Assert.Contains("AccessibilitySettings().HighContrast", themeChanges, StringComparison.Ordinal);
        Assert.Contains("HtmlBlock = raw =>", timeline, StringComparison.Ordinal);
        Assert.Contains("ListItem = row => ChatMarkdownPresentation.ListItem(row, compactSecondaryReading)", timeline, StringComparison.Ordinal);
        Assert.DoesNotContain("BuildWrappingMarkdownListItem", timeline, StringComparison.Ordinal);
        Assert.Contains("Heading = ChatMarkdownPresentation.Heading", timeline, StringComparison.Ordinal);
        Assert.Contains("Paragraph = ChatMarkdownPresentation.Paragraph", timeline, StringComparison.Ordinal);
        Assert.Contains("ChatMarkdownPresentation.CodeBlock(code, language, tryCopy: tryCopy)", timeline, StringComparison.Ordinal);
        // List items keep Reactor's Auto/Star wrapping row; the hook only places the marker.
        Assert.Contains("row is not GridElement { Children: [TextBlockElement marker, var content] } grid", presentation, StringComparison.Ordinal);
        // Web-parity list rhythm and divider come from presentation hooks.
        Assert.Contains("UnorderedList = items => ChatMarkdownPresentation.List(items, compactSecondaryReading)", timeline, StringComparison.Ordinal);
        Assert.Contains("OrderedList = (_, items) => ChatMarkdownPresentation.List(items, compactSecondaryReading)", timeline, StringComparison.Ordinal);
        Assert.Contains("ThematicBreak = ChatMarkdownPresentation.ThematicBreak", timeline, StringComparison.Ordinal);
        // Web-parity quotes: unfilled content beside a rounded bar, muted by the inline styling pass.
        Assert.Contains("BlockQuote = ChatMarkdownPresentation.BlockQuote", timeline, StringComparison.Ordinal);
        Assert.Contains("quote is not BorderElement { Child: { } content }", presentation, StringComparison.Ordinal);
        Assert.Contains("ThemeRef.Resolve(\"ChatMutedTextBrush\"", presentation, StringComparison.Ordinal);
        // Web-parity tables: Reactor's single table grid is restyled in a rounded frame; the
        // Table hook is not used because it receives no rows without TextSelection.
        Assert.DoesNotContain("Table = ChatMarkdownPresentation.Table", timeline, StringComparison.Ordinal);
        Assert.Contains("TableHeaderBackground = null", timeline, StringComparison.Ordinal);
        // Fenced code keeps Reactor's single literal run (so reconcile never rebuilds it and
        // selection survives) and is colored by theme-resolved highlighters.
        Assert.Contains("ApplyCodeSyntax(text, code, language);", presentation, StringComparison.Ordinal);
        Assert.Contains("ClearCodeSyntax((RichTextBlock)control);", presentation, StringComparison.Ordinal);
        Assert.DoesNotContain("XamlReader", presentation, StringComparison.Ordinal);
        Assert.Contains(
            "BuildAccessibleAssistantText(entry.Text, metadata?.AssistantContent)",
            timeline,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ThinkingAndNoticeMarkdown_ReceiveTheChatLinkCallbacks()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var timeline = File.ReadAllText(Path.Combine(
            root, "src", "OpenClaw.Tray.WinUI", "Chat", "ReactorChatTimeline.cs"));
        var notices = File.ReadAllText(Path.Combine(
            root, "src", "OpenClaw.Tray.WinUI", "Chat", "ReactorChatNotices.cs"));

        Assert.Contains("row.Props.Timeline, entry, row.Props,", timeline, StringComparison.Ordinal);
        Assert.Contains("onOpenInlineLink: chatProps.OnOpenInlineLink", timeline, StringComparison.Ordinal);
        Assert.Contains("openChatLinksExternally: chatProps.OpenChatLinksExternally", timeline, StringComparison.Ordinal);
        Assert.Contains("loadLinkPreview: chatProps.LoadLinkPreview", timeline, StringComparison.Ordinal);
        Assert.Contains("canLoadLinkPreview: chatProps.CanLoadLinkPreview", timeline, StringComparison.Ordinal);
        Assert.Contains("linkActionCallbacks: chatProps.LinkActionCallbacks", timeline, StringComparison.Ordinal);
        Assert.Contains("ReactorChatTimeline.BuildSafeMarkdown(", notices, StringComparison.Ordinal);
        Assert.Contains("row.Props.TryCopyText,", notices, StringComparison.Ordinal);
        Assert.Contains("row.Props.OnOpenInlineLink", notices, StringComparison.Ordinal);
        Assert.Contains("row.Props.OpenChatLinksExternally", notices, StringComparison.Ordinal);
        Assert.Contains("row.Props.LoadLinkPreview", notices, StringComparison.Ordinal);
        Assert.Contains("row.Props.CanLoadLinkPreview", notices, StringComparison.Ordinal);
        Assert.Contains("row.Props.LinkActionCallbacks", notices, StringComparison.Ordinal);
    }

    [Fact]
    public void HoverExitClearsUnopenedPreviewButKeepsGraceForAnOpenFlyout()
    {
        Assert.Equal(
            ChatMarkdownPreviewExitAction.Clear,
            ChatMarkdownPreviewExitPolicy.GetAction(pointerInsideFlyout: false, flyoutOpen: false));
        Assert.Equal(
            ChatMarkdownPreviewExitAction.ScheduleClose,
            ChatMarkdownPreviewExitPolicy.GetAction(pointerInsideFlyout: false, flyoutOpen: true));
        Assert.Equal(
            ChatMarkdownPreviewExitAction.None,
            ChatMarkdownPreviewExitPolicy.GetAction(pointerInsideFlyout: true, flyoutOpen: true));

        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatMarkdownLinkActions.cs"));
        var moveStart = source.IndexOf("private static void OnPointerMoved", StringComparison.Ordinal);
        var start = source.IndexOf("private static void OnPointerExited", StringComparison.Ordinal);
        var end = source.IndexOf("private static void OpenPreview", start, StringComparison.Ordinal);
        Assert.True(moveStart >= 0 && start > moveStart && end > start);
        Assert.Contains("EndPreviewForPointer(scope);", source[moveStart..start], StringComparison.Ordinal);
        var handler = source[start..end];
        Assert.Contains("EndPreviewForPointer(scope);", handler, StringComparison.Ordinal);
        Assert.Contains(
            "ChatMarkdownPreviewExitPolicy.GetAction(state.PointerInsideFlyout, state.Flyout is not null)",
            handler,
            StringComparison.Ordinal);
        Assert.Contains("case ChatMarkdownPreviewExitAction.Clear:", source, StringComparison.Ordinal);
        Assert.Contains("case ChatMarkdownPreviewExitAction.ScheduleClose:", source, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkBindingsLiveOnTheNativeHyperlinkNotItsCollectableProjection()
    {
        // A table keyed by a projected WinUI object silently loses state after the wrapper is collected.
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatMarkdownLinkActions.cs"));
        Assert.DoesNotContain("ConditionalWeakTable<", source, StringComparison.Ordinal);
        Assert.Contains("DependencyProperty.RegisterAttached(", source, StringComparison.Ordinal);
        Assert.Contains("NativeSlot<Binding> Bindings", source, StringComparison.Ordinal);
        Assert.Contains("NativeSlot<PreviewState> PreviewStates", source, StringComparison.Ordinal);
    }

    [Fact]
    public void FailedPreviewRetryGuardAllowsRetryWhenItsSourceChanges()
    {
        var guard = new ChatMarkdownPreviewRetryGuard();
        var target = new Uri("https://github.com/owner/repo/pull/42");
        var otherTarget = new Uri("https://github.com/owner/repo/pull/43");
        var owner = new object();
        var previewSource = new object();
        var replacementSource = new object();

        Assert.False(guard.ShouldSuppress(target, owner, previewSource, 1));
        guard.Suppress(target, owner, previewSource, 1);
        Assert.True(guard.ShouldSuppress(target, owner, previewSource, 1));
        Assert.False(guard.ShouldSuppress(otherTarget, owner, previewSource, 1));
        Assert.False(guard.ShouldSuppress(target, new object(), previewSource, 1));
        Assert.False(guard.ShouldSuppress(target, owner, replacementSource, 1));
        Assert.False(guard.ShouldSuppress(target, owner, previewSource, 2));
        guard.Clear();
        Assert.False(guard.ShouldSuppress(target, owner, previewSource, 1));

        var sourceText = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatMarkdownLinkActions.cs"));
        Assert.Contains("state.RetryGuard.ShouldSuppress(", sourceText, StringComparison.Ordinal);
        Assert.Contains(
            "binding.Target, owner, previewCallbacks, previewCallbacks.PreviewSourceGeneration)",
            sourceText, StringComparison.Ordinal);
        Assert.Contains("SuppressRetryAndHide(state, target, owner, flyout)", sourceText, StringComparison.Ordinal);
        Assert.Contains(
            "state.RetryGuard.Suppress(target, owner, callbacks, state.PreviewSourceGeneration)",
            sourceText, StringComparison.Ordinal);
        Assert.Contains("state.RetryGuard.Clear();", sourceText, StringComparison.Ordinal);
        Assert.Contains("preserveRetryGuard: state.PreserveRetryGuardOnClose", sourceText, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatMarkdown_DoesNotUseReactorCrossBlockSelection()
    {
        // Keep preview.18 cross-block selection out of the interim path until upstream fixes and
        // matched long-chat latency, frame-time and selection-parity proof are available.
        var tray = Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI");
        foreach (var file in Directory.EnumerateFiles(tray, "*.cs", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file);
            Assert.False(source.Contains("MarkdownTextSelection", StringComparison.Ordinal), file);
            Assert.False(source.Contains("TextSelection =", StringComparison.Ordinal), file);
        }
    }

    [Fact]
    public void PreviewFlyoutClose_RetiresTheCurrentHoverTarget()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src",
            "OpenClaw.Tray.WinUI",
            "Chat",
            "ChatMarkdownLinkActions.cs"));

        Assert.Contains("flyout.Closed += (_, _) => OnPreviewFlyoutClosed(state, flyout);", source, StringComparison.Ordinal);
        Assert.Contains("state.Target = null;", source, StringComparison.Ordinal);
        Assert.Contains("state.Owner = null;", source, StringComparison.Ordinal);
        Assert.Contains("state.Request = null;", source, StringComparison.Ordinal);
        Assert.Contains("IsPreviewSourceCurrent(state)", source, StringComparison.Ordinal);
        Assert.Contains("callbacks.PreviewSourceChanged += state.PreviewSourceChangedHandler;", source, StringComparison.Ordinal);
        Assert.Contains("callbacks.PreviewSourceChanged -= sourceChangedHandler;", source, StringComparison.Ordinal);

        var callbacks = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src",
            "OpenClaw.Tray.WinUI",
            "Chat",
            "ChatMarkdownLinkActionCallbacks.cs"));
        Assert.Contains("PreviewSourceGeneration++;", callbacks, StringComparison.Ordinal);
        Assert.Contains("PreviewSourceChanged?.Invoke();", callbacks, StringComparison.Ordinal);
    }

    [Fact]
    public void QueuedPreviewCompletionRechecksCurrentAdmissionBeforeApplyingContent()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src",
            "OpenClaw.Tray.WinUI",
            "Chat",
            "ChatMarkdownLinkActions.cs"));
        var requestCompleted = source.IndexOf("var preview = await loadPreview", StringComparison.Ordinal);
        var dispatch = source.IndexOf("owner.DispatcherQueue.TryEnqueue(() =>", requestCompleted, StringComparison.Ordinal);
        var contentApplied = source.IndexOf("flyout.Content = BuildPreviewContent(", dispatch, StringComparison.Ordinal);
        var admissionCheck = source.IndexOf(
            "state.Actions?._canLoadLinkPreview?.Invoke(target) != true", dispatch, StringComparison.Ordinal);

        Assert.True(requestCompleted >= 0);
        Assert.True(dispatch > requestCompleted);
        Assert.True(admissionCheck > dispatch && admissionCheck < contentApplied);
    }

    [Fact]
    public void PreviewActionsRequireExplicitSourceCallbacks()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src",
            "OpenClaw.Tray.WinUI",
            "Chat",
            "ChatMarkdownLinkActions.cs"));

        Assert.Contains("ArgumentNullException.ThrowIfNull(canLoadLinkPreview);", source, StringComparison.Ordinal);
        Assert.Contains("ArgumentNullException.ThrowIfNull(previewCallbacks);", source, StringComparison.Ordinal);
        Assert.Contains("_previewCallbacks = previewCallbacks;", source, StringComparison.Ordinal);
    }
}
