// Renders the bounded passive link-reader document in the shared conversation panel.
// Usage: Component<ChatLinkReaderPanel, ChatLinkReaderPanelProps>(new(tab, linkActions));
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenClawTray.Helpers;
using static Microsoft.UI.Reactor.Factories;

namespace OpenClawTray.Chat;

internal sealed record ChatLinkReaderPanelProps(
    ChatBrowserTab Tab,
    ChatMarkdownLinkActionCallbacks LinkActions);

internal sealed class ChatLinkReaderPanel : Component<ChatLinkReaderPanelProps>
{
    public override Element Render()
    {
        var tab = Props.Tab;
        var children = new List<Element>();
        if (tab.ReaderDocument is { } document)
        {
            children.Add(TextBlock(document.Title)
                .Set(text => text.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"])
                .TextWrapping(TextWrapping.Wrap)
                .IsTextSelectionEnabled(true)
                .AutomationId("ChatLinkReaderTitle"));
            if (!string.IsNullOrWhiteSpace(document.Subtitle))
                children.Add(Note(document.Subtitle!, "ChatLinkReaderSubtitle"));
            if (!string.IsNullOrWhiteSpace(document.Author))
                children.Add(Note(document.Author!, "ChatLinkReaderAuthor"));
            if (!string.IsNullOrWhiteSpace(document.Badge))
                children.Add(Note(document.Badge!, "ChatLinkReaderBadge"));
            if (!string.IsNullOrWhiteSpace(tab.ReaderError))
                children.Add(Note(tab.ReaderError!, "ChatLinkReaderError"));
            if (document.Stale)
            {
                children.Add(Note(L("Chat_LinkReader_Stale", "Showing saved information"), "ChatLinkReaderStale"));
                children.Add(Button(L("Chat_LinkReader_Retry", "Retry"),
                        () => Props.LinkActions.RetryLinkReader(tab.Id))
                    .AutomationName(L("Chat_LinkReader_Retry", "Retry"))
                    .AutomationId("ChatLinkReaderRetry")
                    .HAlign(HorizontalAlignment.Left));
            }
            if (tab.ReaderLoading)
                children.Add(VStack(8,
                    Factories.ProgressRing().IsActive(true).Size(24, 24),
                    Note(L("Chat_LinkReader_Loading", "Loading preview"), "ChatLinkReaderLoading"))
                    .HAlign(HorizontalAlignment.Center)
                    .Margin(16));
            if (!string.IsNullOrEmpty(document.Body))
            {
                var linkActions = new ChatMarkdownLinkActions(
                    null,
                    uri => global::Windows.System.Launcher.LaunchUriAsync(uri).AsTask(),
                    Props.LinkActions.OpenInlineLink,
                    Props.LinkActions.OpenExternally);
                children.Add(ReactorChatTimeline.RenderSafeMarkdown(document.Body, null, false, linkActions));
            }
        }
        else if (tab.ReaderLoading)
        {
            children.Add(VStack(8,
                Factories.ProgressRing().IsActive(true).Size(24, 24),
                Note(L("Chat_LinkReader_Loading", "Loading preview"), "ChatLinkReaderLoading"))
                .HAlign(HorizontalAlignment.Center)
                .Margin(16));
        }
        else
        {
            children.Add(VStack(8,
                Note(tab.ReaderError ?? L("Chat_LinkReader_Unavailable", "This preview is unavailable"),
                    "ChatLinkReaderError"),
                Button(L("Chat_LinkReader_Retry", "Retry"),
                        () => Props.LinkActions.RetryLinkReader(tab.Id))
                    .AutomationName(L("Chat_LinkReader_Retry", "Retry"))
                    .AutomationId("ChatLinkReaderRetry")
                    .HAlign(HorizontalAlignment.Left))
                .Margin(16));
        }

        return ScrollViewer(VStack(12, children.ToArray()).Margin(16))
            .Set(scroll =>
            {
                scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            })
            .AutomationId("ChatLinkReaderPane")
            .AutomationName(tab.Reader?.Label ?? L("Chat_Browser_Title", "Browser"));
    }

    private static Element Note(string text, string automationId) =>
        TextBlock(text)
            .Set(block => block.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"])
            .Foreground(Theme.Ref("TextFillColorSecondaryBrush"))
            .TextWrapping(TextWrapping.Wrap)
            .IsTextSelectionEnabled(true)
            .AutomationId(automationId);

    private static string L(string key, string fallback) => ChatMarkdownPresentation.Localized(key, fallback);
}
