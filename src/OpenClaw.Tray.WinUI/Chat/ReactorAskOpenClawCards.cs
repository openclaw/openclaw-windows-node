// The Ask OpenClaw cards shown in the shared chat surface's question slot, above the composer: notices,
// the live wizard step or question, the masked secret input and connection states. The transcript and
// free-text composer belong to OpenClawReactorChatRoot (through AskOpenClawChatDataProvider); these cards
// cover only what the shared chat has no element for. The conversation owns every piece of state except
// the secret's text and the multi-select picks, which restart from the step's defaults whenever it changes.
//
// Usage:
//   props with
//   {
//       HelperAccessory = (width, height) => Component<ReactorAskOpenClawCards, ReactorAskOpenClawCardsProps>(
//           new(conversation, OnSetUpAi: () => OpenCompanion(CompanionPageId.DefaultModel), OnOpenControlUi: openControlUi, width, height)),
//   }

using Microsoft.UI.Input;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Shared;
using OpenClawTray.Helpers;
using Windows.System;
using static Microsoft.UI.Reactor.Factories;

namespace OpenClawTray.Chat;

internal sealed record ReactorAskOpenClawCardsProps(
    AskOpenClawConversation Conversation,
    Action OnSetUpAi,
    Action OnOpenControlUi,
    double ViewportWidth,
    double ViewportHeight);

internal sealed class ReactorAskOpenClawCards : Component<ReactorAskOpenClawCardsProps>
{
    private const double SpinnerSize = 16;

    public override Element Render()
    {
        var props = Props;
        var conversation = props.Conversation;
        var (snapshot, setSnapshot) = UseState(conversation.Snapshot(), threadSafe: true);
        var (secret, setSecret) = UseState(string.Empty);
        var (picked, setPicked) = UseState(AskOpenClawConversation.InitialPicks(snapshot.Step));
        var (linkFailed, setLinkFailed) = UseState(false);
        var dispatcher = UseRef(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
        var announce = this.UseAnnounce();

        UseEffect((Func<Action>)(() =>
        {
            EventHandler changed = (_, _) => setSnapshot(conversation.Snapshot());
            conversation.Changed += changed;
            setSnapshot(conversation.Snapshot());
            return () => conversation.Changed -= changed;
        }), conversation);
        var stepKey = snapshot.Step?.Id ?? snapshot.Question?.Id ?? string.Empty;
        UseEffect((Func<Action>)(() =>
        {
            setPicked(AskOpenClawConversation.InitialPicks(snapshot.Step));
            setLinkFailed(false);
            setSecret(string.Empty);
            return static () => { };
        }), stepKey);
        var lastReply = snapshot.Entries.LastOrDefault() is { Kind: AskOpenClawEntryKind.Assistant, IsHistory: false } reply
            ? reply : null;
        UseEffect((Func<Action>)(() =>
        {
            var cancelled = false;
            var message = NoticeTitle(snapshot) ?? lastReply?.Text;
            if (!string.IsNullOrWhiteSpace(message))
            {
                var assertive = snapshot.Notice is AskOpenClawNotice.Failed or AskOpenClawNotice.NotSent
                    or AskOpenClawNotice.AiUnavailable;
                // Render effects can still be inside a native activation; announce after it settles.
                dispatcher.Current?.TryEnqueue(() => { if (!cancelled) announce.Announce(message!, assertive: assertive); });
            }
            return () => cancelled = true;
        }), snapshot.Notice, lastReply?.Id ?? 0L);

        var ready = snapshot.Phase == AskOpenClawPhase.Ready;
        var cards = new List<Element>();
        // The timeline shows its own thinking row once the conversation has rows; before that, show progress here.
        if (snapshot.Phase == AskOpenClawPhase.Loading
            || snapshot.Phase == AskOpenClawPhase.Thinking && snapshot.Entries.Count == 0)
            cards.Add(Busy(L("AskOpenClaw_Loading", "Loading the conversation…")).WithKey("busy"));
        if (snapshot.Question is { } question)
            cards.Add(QuestionCard(conversation, question, ready).WithKey("question-" + question.Id));
        if (snapshot.Step is { } step)
            cards.Add(StepCard(conversation, snapshot, step, ready, picked, setPicked, linkFailed, setLinkFailed,
                    props.OnOpenControlUi)
                .WithKey("step-" + step.Id));
        if (AskOpenClawChatDataProvider.ShowsSecretInput(snapshot))
        {
            async Task SendSensitiveInputAsync(string value, string sessionId, string contextKey)
            {
                var sent = await conversation.SendMessageAsync(value);
                var current = conversation.Snapshot();
                if (AskOpenClawChatDataProvider.ShouldRestoreSensitiveInput(
                        sessionId, contextKey, sent, current, conversation.SessionId))
                    setSecret(value);
            }

            void SendSecret()
            {
                if (!snapshot.InputEnabled || string.IsNullOrWhiteSpace(secret))
                    return;
                var value = secret;
                var sessionId = conversation.SessionId;
                var contextKey = AskOpenClawChatDataProvider.SensitiveInputContextKey(snapshot);
                setSecret(string.Empty);
                _ = SendSensitiveInputAsync(value, sessionId, contextKey);
            }
            cards.Add(SecretInput(snapshot, secret, setSecret, SendSecret).WithKey("secret"));
        }
        if (Notice(snapshot, conversation, props.OnSetUpAi) is { } notice)
            cards.Add(notice.WithKey("notice"));
        if (StateMessage(snapshot.Phase) is { } state)
            cards.Add(TextBlock(state).Set(ChatVisuals.StyleSecondaryText).FontSize(13)
                .TextWrapping(TextWrapping.Wrap).AutomationId("AskOpenClawState")
                .LiveRegion(AutomationLiveSetting.Polite).WithKey("state"));

        var region = announce.Region.LiveRegion(AutomationLiveSetting.Polite)
            .AutomationId("AskOpenClawAnnouncements").WithKey("announcements");
        if (cards.Count == 0)
            return region;
        var gutter = ChatVisuals.Gutter(props.ViewportWidth);
        return VStack(0,
                ScrollViewer(VStack(8, cards.ToArray()))
                    .MaxHeight(Math.Min(576, props.ViewportHeight * .58))
                    .Set(scroll =>
                    {
                        scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                        scroll.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    })
                    .WithKey("cards"),
                region)
            .MaxWidth(ChatVisuals.ReadingWidth)
            .Margin(gutter, 8, gutter, 14)
            .HAlign(HorizontalAlignment.Stretch)
            .AutomationId("AskOpenClawSurface");
    }

    internal static string L(string key, string fallback) => ChatMarkdownPresentation.Localized(key, fallback);

    internal static string? NoticeTitle(AskOpenClawSnapshot snapshot) => snapshot.Notice switch
    {
        AskOpenClawNotice.AiUnavailable => L("AskOpenClaw_AiUnavailable", "Couldn't connect your AI"),
        AskOpenClawNotice.ReplyUnknown when snapshot.CanRetry => L("AskOpenClaw_ReplyUnknownRetry",
            "We couldn't confirm the reply. Select Try again to refresh the conversation; your message won't be resent."),
        AskOpenClawNotice.ReplyUnknown => L("AskOpenClaw_ReplyUnknown",
            "We couldn't confirm the reply. Review the conversation before sending again; your message won't be resent."),
        AskOpenClawNotice.NotSent => L("AskOpenClaw_NotSent", "Your message wasn't sent. Check the connection and try again."),
        AskOpenClawNotice.Failed => snapshot.FailureOperation switch
        {
            AskOpenClawFailureOperation.Action => L("AskOpenClaw_ActionFailed",
                "OpenClaw couldn't complete that action. Review the current prompt before continuing."),
            AskOpenClawFailureOperation.LoadHistory => L("AskOpenClaw_HistoryFailed",
                "Couldn't load the latest conversation history. Select Try again to reload before continuing."),
            AskOpenClawFailureOperation.StartConversation => L("AskOpenClaw_StartFailed",
                "Couldn't start Ask OpenClaw. Select Try again to start a new conversation."),
            AskOpenClawFailureOperation.RejoinConversation => L("AskOpenClaw_RejoinFailed",
                "Couldn't restore the conversation after that action. Select Try again to reload it; the action won't be sent again."),
            _ => L("AskOpenClaw_Failed", "OpenClaw couldn't complete the operation. Review the conversation before continuing."),
        },
        AskOpenClawNotice.SessionRestarted => L("AskOpenClaw_SessionRestarted",
            "OpenClaw started a new conversation. Send your message again to continue."),
        _ => null,
    };

    internal static string? StateMessage(AskOpenClawPhase phase) => phase switch
    {
        AskOpenClawPhase.Disconnected => L("AskOpenClaw_Disconnected", "Connect to a Gateway to ask OpenClaw for help."),
        AskOpenClawPhase.Unavailable => L("AskOpenClaw_Unavailable", "This Gateway doesn't support Ask OpenClaw."),
        _ => null,
    };

    /// <summary>Transcript text for rows the user produced by a card or secret rather than by typing.</summary>
    internal static string EchoText(AskOpenClawEntryKind kind) => kind switch
    {
        AskOpenClawEntryKind.SensitiveReply => L("AskOpenClaw_SensitiveReplySent", "Sent a hidden value"),
        AskOpenClawEntryKind.StepContinue => L("AskOpenClaw_Continue", "Continue"),
        AskOpenClawEntryKind.StepYes => L("AskOpenClaw_Yes", "Yes"),
        AskOpenClawEntryKind.StepNo => L("AskOpenClaw_No", "No"),
        AskOpenClawEntryKind.StepCancel => L("AskOpenClaw_Cancel", "Cancel"),
        AskOpenClawEntryKind.StepNone => L("AskOpenClaw_None", "None"),
        _ => string.Empty,
    };

    /// <summary>Warning under a local row whose delivery is unknown or that the Gateway refused.</summary>
    internal static string? StatusText(AskOpenClawEntry entry) =>
        entry.OutcomeUnknown ? L("AskOpenClaw_OutcomeUnknownLabel", "Delivery status unknown")
        : entry.NotSent ? L("AskOpenClaw_NotSentLabel", "Not sent")
        : null;

    private static Element Busy(string text) =>
        HStack(8,
                ChatVisuals.SubagentSpinner(SpinnerSize).VAlign(VerticalAlignment.Center),
                TextBlock(text).Set(ChatVisuals.StyleSecondaryText).FontSize(13).VAlign(VerticalAlignment.Center))
            .AutomationId("AskOpenClawBusy");

    private static Element? Notice(AskOpenClawSnapshot snapshot, AskOpenClawConversation conversation, Action onSetUpAi)
    {
        if (NoticeTitle(snapshot) is not { } title)
        {
            return snapshot.CanRetry ? RetryButton(conversation).HAlign(HorizontalAlignment.Left) : null;
        }
        var actions = new List<Element>();
        if (snapshot.Notice == AskOpenClawNotice.AiUnavailable)
            actions.Add(Button(L("AskOpenClaw_SetUpAi", "Set up AI"), onSetUpAi)
                .AutomationName(L("AskOpenClaw_SetUpAi", "Set up AI")).AutomationId("AskOpenClawSetUpAi"));
        if (snapshot.CanRetry)
            actions.Add(RetryButton(conversation));
        var bar = InfoBar(title, string.Empty).IsClosable(false).AutomationId("AskOpenClawNotice");
        bar = snapshot.Notice switch
        {
            AskOpenClawNotice.Failed => bar.Error(),
            AskOpenClawNotice.AiUnavailable or AskOpenClawNotice.NotSent => bar.Warning(),
            _ => bar.Informational(),
        };
        return actions.Count == 0 ? bar : bar.Content(HStack(8, actions.ToArray()).Margin(0, 0, 0, 8));
    }

    private static ButtonElement RetryButton(AskOpenClawConversation conversation) =>
        Button(L("AskOpenClaw_Retry", "Try again"), () => _ = conversation.RetryAsync())
            .AutomationName(L("AskOpenClaw_Retry", "Try again")).AutomationId("AskOpenClawRetry");

    /// <summary>A masked value never enters the shared composer or its draft, so it has its own input.</summary>
    private static Element SecretInput(AskOpenClawSnapshot snapshot, string secret, Action<string> onSecret, Action send)
    {
        var label = L("AskOpenClaw_ComposerLabel", "Message OpenClaw");
        var enabled = snapshot.InputEnabled;
        return Border(Grid([GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                PasswordBox(secret, onSecret, L("AskOpenClaw_SensitivePlaceholder", "Enter the value. It won't be shown."))
                    .IsEnabled(enabled)
                    .AutomationName(label)
                    .AutomationId("AskOpenClawSecretInput")
                    .Grid(column: 0)
                    .VAlign(VerticalAlignment.Center),
                Button(TextBlock(FluentIconCatalog.ChatSubmit)
                            .FontFamily(FluentIconCatalog.SymbolThemeFontFamily)
                            .FontSize(14)
                            .AccessibilityView(AccessibilityView.Raw),
                        send)
                    .Set(ChatVisuals.StyleQuestionSubmit)
                    .Width(32).Height(32).MinWidth(32).MinHeight(32).Padding(0).CornerRadius(16)
                    .Margin(8, 0, 0, 0)
                    .VAlign(VerticalAlignment.Bottom)
                    .IsEnabled(enabled && !string.IsNullOrWhiteSpace(secret))
                    .AutomationName(L("AskOpenClaw_Submit", "Send"))
                    .ToolTip(L("AskOpenClaw_Submit", "Send"))
                    .AutomationId("AskOpenClawSend")
                    .Grid(column: 1)))
            .Padding(12, 8)
            .CornerRadius(20)
            .BorderThickness(1)
            .Set(ChatVisuals.StyleQuestionCard)
            .AutomationId("AskOpenClawSecret")
            .OnPreviewKeyDown((_, args) =>
            {
                if (args.Key != VirtualKey.Enter || KeyDown(VirtualKey.Shift))
                    return;
                args.Handled = true;
                send();
            });
    }

    private static Element QuestionCard(AskOpenClawConversation conversation, SystemAgentChatQuestion question, bool ready)
    {
        var content = new List<Element>();
        if (!string.IsNullOrWhiteSpace(question.Header))
            content.Add(TextBlock(question.Header).Set(ChatVisuals.StyleSecondaryText).FontSize(12)
                .FontWeight(FontWeights.SemiBold).TextWrapping(TextWrapping.Wrap));
        if (!string.IsNullOrWhiteSpace(question.Text))
            content.Add(ReactorChatTimeline.BuildSafeMarkdown(question.Text));
        for (var index = 0; index < question.Options.Count; index++)
        {
            var option = question.Options[index];
            content.Add(OptionButton(
                    option.Recommended ? Format("AskOpenClaw_Recommended", "{0} (recommended)", option.Label) : option.Label,
                    option.Description,
                    () => _ = conversation.AnswerQuestionAsync(question.Id, option))
                .IsEnabled(ready)
                .AutomationId("AskOpenClawQuestionOption_" + index));
        }
        if (question.AllowsFreeText && question.Options.Count > 0)
            content.Add(TextBlock(L("AskOpenClaw_FreeTextHint", "Or type your own answer below."))
                .Set(ChatVisuals.StyleSecondaryText).FontSize(12).TextWrapping(TextWrapping.Wrap));
        return Card(content, "AskOpenClawQuestion");
    }

    private static Element StepCard(
        AskOpenClawConversation conversation, AskOpenClawSnapshot snapshot, SystemAgentChatStep step, bool ready,
        int[] picked, Action<int[]> setPicked, bool linkFailed, Action<bool> setLinkFailed, Action onOpenControlUi)
    {
        var needsControlUi = AskOpenClawChatDataProvider.NeedsControlUi(snapshot, step);
        var content = new List<Element>();
        if (!string.IsNullOrWhiteSpace(step.Title))
            content.Add(TextBlock(step.Title).Set(ChatVisuals.StylePrimaryText).FontSize(14)
                .FontWeight(FontWeights.SemiBold).TextWrapping(TextWrapping.Wrap));
        if (!string.IsNullOrWhiteSpace(step.Message))
            content.Add(ReactorChatTimeline.BuildSafeMarkdown(step.Message));
        if (step.Kind == SystemAgentChatStepKind.Progress && !string.IsNullOrWhiteSpace(step.ProgressMessage))
            content.Add(Busy(step.ProgressMessage));
        if (step.DeviceCode is { } code)
            content.Add(DeviceCode(code));
        if (step.ExternalUrl is { } url)
        {
            content.Add(Button(L("AskOpenClaw_OpenLink", "Open link"), async () =>
                {
                    try
                    {
                        setLinkFailed(!await Launcher.LaunchUriAsync(url));
                    }
                    catch (Exception)
                    {
                        setLinkFailed(true);
                    }
                })
                .AutomationName(L("AskOpenClaw_OpenLink", "Open link"))
                .AutomationId("AskOpenClawStepLink")
                .HAlign(HorizontalAlignment.Left));
            if (linkFailed)
                content.Add(TextBlock(L("AskOpenClaw_LinkFailed", "The link couldn't be opened."))
                    .Set(ChatVisuals.StylePrimaryText).TextWrapping(TextWrapping.Wrap)
                    .LiveRegion(AutomationLiveSetting.Polite));
        }
        if (snapshot.StepUnsupported)
            content.Add(TextBlock(L("AskOpenClaw_UnsupportedStep",
                    "This step isn't supported in the Windows app yet. Continue in the Control UI or cancel it."))
                .Set(ChatVisuals.StylePrimaryText).TextWrapping(TextWrapping.Wrap));
        else if (needsControlUi)
            content.Add(TextBlock(L("AskOpenClaw_NoSelectOptions",
                    "No options are available for this step. Open the Control UI to continue."))
                .Set(ChatVisuals.StylePrimaryText).TextWrapping(TextWrapping.Wrap));

        var actions = new List<Element>();
        switch (step.Kind)
        {
            case SystemAgentChatStepKind.Note or SystemAgentChatStepKind.Progress or SystemAgentChatStepKind.Action:
                actions.Add(Submit(L("AskOpenClaw_Continue", "Continue"), "AskOpenClawStepContinue",
                    () => _ = conversation.ContinueStepAsync(step.Id), ready));
                break;
            case SystemAgentChatStepKind.Confirm:
                actions.Add(Quiet(L("AskOpenClaw_No", "No"), "AskOpenClawStepNo",
                    () => _ = conversation.ConfirmStepAsync(step.Id, false), ready));
                actions.Add(Submit(L("AskOpenClaw_Yes", "Yes"), "AskOpenClawStepYes",
                    () => _ = conversation.ConfirmStepAsync(step.Id, true), ready));
                break;
            case SystemAgentChatStepKind.Select:
                for (var index = 0; index < step.Options.Count; index++)
                {
                    var option = step.Options[index];
                    content.Add(OptionButton(option.Label, option.Hint,
                            () => _ = conversation.SelectStepAsync(step.Id, option))
                        .IsEnabled(ready)
                        .AutomationId("AskOpenClawStepOption_" + index));
                }
                break;
            case SystemAgentChatStepKind.MultiSelect:
                for (var index = 0; index < step.Options.Count; index++)
                {
                    var captured = index;
                    var option = step.Options[index];
                    var label = string.IsNullOrWhiteSpace(option.Hint) ? option.Label : $"{option.Label}. {option.Hint}";
                    content.Add(CheckBox(picked.Contains(captured), value => setPicked(value
                                ? picked.Append(captured).Distinct().Order().ToArray()
                                : picked.Where(existing => existing != captured).ToArray()),
                            option.Label)
                        .IsEnabled(ready)
                        .AutomationName(label)
                        .AutomationId("AskOpenClawStepOption_" + index));
                }
                actions.Add(Submit(L("AskOpenClaw_SubmitChoices", "Submit"), "AskOpenClawStepSubmit",
                    () => _ = conversation.SelectManyStepAsync(step.Id,
                        picked.Where(index => index < step.Options.Count).Select(index => step.Options[index]).ToArray()),
                    ready));
                break;
        }
        if (needsControlUi)
            actions.Add(Quiet(L("AskOpenClaw_OpenControlUi", "Open Control UI"),
                "AskOpenClawStepOpenControlUi", onOpenControlUi, enabled: true));
        if (snapshot.CanCancelStep)
            actions.Insert(0, Quiet(L("AskOpenClaw_Cancel", "Cancel"), "AskOpenClawStepCancel",
                () => _ = conversation.CancelStepAsync(step.Id), ready));
        if (actions.Count > 0)
            content.Add(HStack(8, actions.ToArray()).HAlign(HorizontalAlignment.Right));
        return Card(content, "AskOpenClawStep");
    }

    private static Element DeviceCode(SystemAgentChatDeviceCode code)
    {
        var parts = new List<Element>
        {
            HStack(8,
                TextBlock(code.Code)
                    .FontSize(18)
                    .FontWeight(FontWeights.SemiBold)
                    .Set(block => block.FontFamily = new FontFamily("Cascadia Mono, Consolas"))
                    .Set(block => block.IsTextSelectionEnabled = true)
                    .VAlign(VerticalAlignment.Center)
                    .AutomationId("AskOpenClawDeviceCode"),
                Quiet(L("AskOpenClaw_CopyCode", "Copy code"), "AskOpenClawCopyCode",
                    () => ClipboardHelper.TryCopyText(code.Code, flush: true), enabled: true)),
        };
        if (!string.IsNullOrWhiteSpace(code.Message))
            parts.Add(TextBlock(code.Message).Set(ChatVisuals.StyleSecondaryText).FontSize(12).TextWrapping(TextWrapping.Wrap));
        if (code.ExpiresInMinutes is { } minutes)
            parts.Add(TextBlock(Format("AskOpenClaw_CodeExpires", "The code expires in {0} minutes.", minutes.ToString()))
                .Set(ChatVisuals.StyleSecondaryText).FontSize(12).TextWrapping(TextWrapping.Wrap));
        return VStack(6, parts.ToArray());
    }

    private static Element Card(List<Element> content, string automationId) =>
        Border(VStack(12, content.ToArray()))
            .Padding(14)
            .CornerRadius(20)
            .BorderThickness(1)
            .Set(ChatVisuals.StyleQuestionCard)
            .AutomationId(automationId);

    // Matches ReactorQuestionPanel's option rows, but answers on click instead of selecting.
    private static ButtonElement OptionButton(string label, string? description, Action action)
    {
        var lines = new List<Element>
        {
            TextBlock(label).Set(ChatVisuals.StylePrimaryText).FontSize(12).FontWeight(FontWeights.SemiBold)
                .TextWrapping(TextWrapping.Wrap),
        };
        if (!string.IsNullOrWhiteSpace(description))
            lines.Add(TextBlock(description).Set(ChatVisuals.StyleSecondaryText).FontSize(11).TextWrapping(TextWrapping.Wrap));
        return Button(VStack(2, lines.ToArray()), action)
            .Set(ChatVisuals.StyleQuestionChoice)
            .HAlign(HorizontalAlignment.Stretch)
            .AutomationName(string.IsNullOrWhiteSpace(description) ? label : $"{label}. {description}");
    }

    private static ButtonElement Submit(string text, string automationId, Action action, bool enabled) =>
        Button(text, action).Set(ChatVisuals.StyleQuestionSubmit).FontSize(12).Padding(12, 6).MinHeight(30)
            .AutomationName(text).AutomationId(automationId).IsEnabled(enabled);

    private static ButtonElement Quiet(string text, string automationId, Action action, bool enabled) =>
        Button(text, action).Set(ChatVisuals.StyleQuestionQuietButton).FontSize(12).Padding(8, 6).MinHeight(30)
            .AutomationName(text).AutomationId(automationId).IsEnabled(enabled);

    private static string Format(string key, string fallback, string value)
    {
        var template = L(key, fallback);
        try
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, template, value);
        }
        catch (FormatException)
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, fallback, value);
        }
    }

    private static bool KeyDown(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key)
        .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);
}
