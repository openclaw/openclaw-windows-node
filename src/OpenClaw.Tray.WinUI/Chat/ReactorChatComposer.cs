using Microsoft.UI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Reactor.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClawTray.Helpers;
using OpenClawTray.Presentation;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using static Microsoft.UI.Reactor.Factories;

namespace OpenClawTray.Chat;

/// <summary>
/// View-only props for the composer. <see cref="Session"/> carries the host-mount
/// <see cref="ChatComposerViewModel"/> and <see cref="ChatComposerController"/>;
/// <see cref="OnSendRequested"/> lets the root bump its own #1089 scroll-follow
/// token before a send is attempted, exactly as the pre-D2 root did inline.
/// <see cref="Minimal"/> keeps only the editor and Send for text-only conversations such as
/// Ask OpenClaw: no attachments, image paste, voice, sandbox, model or Stop controls.
/// </summary>
internal sealed record ReactorChatComposerViewProps(
    ChatComposerSession Session,
    ChatComposerInputs Inputs,
    ChatDataSnapshot InputSnapshot,
    Action OnSendRequested,
    bool Compact = false,
    IChatThroughputSource? Throughput = null,
    bool Minimal = false,
    string? PlaceholderOverride = null);

/// <summary>
/// Declarative Reactor view for the composer. It owns control construction, popup/
/// control references, caret and focus application, keyboard forwarding, automation
/// properties, and theme/high-contrast resource application. It holds no draft/send/
/// voice/slash workflow state, calls no provider API directly, and performs no
/// lifecycle parsing or attachment security decisions: all of that lives in
/// <see cref="ChatComposerViewModel"/> and <see cref="ChatComposerController"/>,
/// which it reads and calls through <see cref="ReactorChatComposerViewProps.Session"/>.
/// </summary>
internal sealed class ReactorChatComposer : Component<ReactorChatComposerViewProps>
{

    public override Element Render()
    {
        var props = Props;
        var vm = props.Session.ViewModel;
        var controller = props.Session.Controller;
        var placement = props.Session.Placement;
        var inputs = props.Inputs;
        var renderItemStatus = GatewayFixtureRenderObservation.Create(
            props.InputSnapshot, inputs.CurrentThread.Id, GatewayFixtureIsolation.IsEnabled);
        var colorScheme = UseColorScheme();
        var (viewportWidth, setViewportWidth) = UseState(800d);

        // The Reactor view subscribes to the view model exactly once per mount and
        // unsubscribes on unmount. This render-invalidation counter is an adapter
        // detail: it is not a second copy of composer state, only a re-render token.
        long CurrentRevision() => vm.RenderRevision + (placement?.Revision ?? 0);
        var (renderRevision, setRenderRevision) = UseState(CurrentRevision(), threadSafe: true);
        var inputControl = UseRef<TextBox?>(null);
        var sandboxAnchor = UseRef<Button?>(null);
        var slashPopup = UseRef<Microsoft.UI.Xaml.Controls.Primitives.Popup?>(null);
        var slashPopupContentRef = UseRef<(string Key, FrameworkElement? Content)>((string.Empty, null));
        var controllerRef = UseRef(controller);
        controllerRef.Current = controller;
        var (attachmentFocus, setAttachmentFocus) = UseState<ChatAttachmentFocusRequest?>(null);
        var attachmentFocusToken = UseRef(0L);
        var viewModelRef = UseRef(vm);
        viewModelRef.Current = vm;
        // TextBox raises TextChanged after the edit, but Reactor corrects any
        // TextBox whose text differs from the rendered draft. A composer render
        // that runs first would overwrite the edit with the old draft and suppress
        // its TextChanged, so TextChanging commits every native change
        // synchronously.
        var nativeTextRef = UseRef<string?>(null);
        var textChangingHandler = UseRef<global::Windows.Foundation.TypedEventHandler<TextBox, TextBoxTextChangingEventArgs>>(
            (textBox, _) =>
            {
                nativeTextRef.Current = textBox.Text;
                viewModelRef.Current.SetDraft(textBox.Text);
            });
        var minimalRef = UseRef(props.Minimal);
        minimalRef.Current = props.Minimal;
        var pasteHandler = UseRef<TextControlPasteEventHandler>(async (_, args) =>
        {
            // Minimal conversations are text-only, so their paste keeps the default text path.
            if (minimalRef.Current)
                return;
            if (GetBitmapClipboardContent() is not { } clipboardContent)
                return;

            // Paste is a synchronous routed event. Suppress the default text paste
            // before awaiting bitmap extraction so a multi-format clipboard cannot
            // insert text alongside the image attachment.
            args.Handled = true;
            await controllerRef.Current.PasteImageAsync(clipboardContent);
        });

        UseEffect((Func<Action>)(() =>
        {
            void OnChanged(object? sender, PropertyChangedEventArgs args) => setRenderRevision(CurrentRevision());
            void OnPlacementChanged() => setRenderRevision(CurrentRevision());
            vm.PropertyChanged += OnChanged;
            if (placement is not null) placement.Changed += OnPlacementChanged;
            if (renderRevision != CurrentRevision())
                setRenderRevision(CurrentRevision());
            return () =>
            {
                vm.PropertyChanged -= OnChanged;
                if (placement is not null) placement.Changed -= OnPlacementChanged;
                CloseSlashPopup(slashPopup);
            };
        }), Array.Empty<object>());

        UseEffect((Func<Action>)(() =>
        {
            props.Session.ApplyInputs(inputs);
            _ = controller.ReconcileModelCatalogAsync(inputs);
            return static () => { };
        }), props.InputSnapshot, inputs.CurrentThread, inputs.ModelCatalogRevision, inputs.ShowPlacementPickers, inputs.PlacementTargetIsEmpty, inputs.IsVisible);

        var text = vm.Draft;
        var isSending = vm.IsSending;
        var isRecording = vm.IsRecording;
        var slashDisplay = vm.SlashDisplay;

        void FocusAndPlaceCaretAtEnd()
        {
            inputControl.Current?.DispatcherQueue?.TryEnqueue(() =>
            {
                if (inputControl.Current is not { } textBox)
                    return;

                textBox.Focus(FocusState.Programmatic);
                var caret = textBox.Text?.Length ?? 0;
                textBox.SelectionStart = caret;
                textBox.SelectionLength = 0;
            });
        }

        void FocusPendingInput()
        {
            if (!props.Session.IsInputFocusPending || inputControl.Current is not { } input)
                return;
            if (!input.DispatcherQueue.TryEnqueue(() =>
            {
                if (props.Session.IsInputFocusPending &&
                    inputControl.Current is { IsLoaded: true, IsEnabled: true } textBox &&
                    textBox.Focus(FocusState.Programmatic))
                    props.Session.CompleteInputFocus();
            }))
                OpenClawTray.Services.Logger.Warn("Chat could not dispatch its requested input focus.");
        }
        var inputLoadedHandler = UseRef<RoutedEventHandler>((_, _) => FocusPendingInput());

        UseEffect((Func<Action>)(() =>
        {
            props.Session.InputFocusRequested += FocusPendingInput;
            FocusPendingInput();
            return () => props.Session.InputFocusRequested -= FocusPendingInput;
        }), props.Session);

        UseEffect((Func<Action>)(() =>
        {
            FocusPendingInput();
            return static () => { };
        }), inputs.ConnectionState, inputs.IsVisible);

        void CommitSlash(string value, ReactorSlashMenuState nextState)
        {
            vm.CommitSlashText(value, nextState);
            FocusAndPlaceCaretAtEnd();
        }

        UseEffect((Func<Action>)(() =>
        {
            if (vm.ShouldRequestCatalogOnOpen())
                controller.RequestCommandCatalog();
            return static () => { };
        }), slashDisplay.ShouldRequestCatalog);
        UseEffect((Func<Action>)(() =>
        {
            vm.ReconcileAfterCatalogRefresh();
            return static () => { };
        }), inputs.AvailableCommands);

        void Send()
        {
            if (!vm.CanSend || (props.Minimal && inputs.TurnActive))
                return;

            props.OnSendRequested();
            _ = controller.SendAsync();
        }

        var scopedCatalog = inputs.SessionModelCatalogEligible
            && vm.SessionModelCatalog is { } currentCatalog
            && string.Equals(currentCatalog.SessionKey, inputs.CurrentThread.Id, StringComparison.Ordinal)
                ? currentCatalog
                : null;
        var modelCatalogStatus = inputs.SessionModelCatalogEligible
            ? scopedCatalog?.Status ?? ChatModelCatalogStatus.Loading
            : ChatModelCatalogStatus.Default;
        var projectedChoices = inputs.SessionModelCatalogEligible
            ? scopedCatalog?.Choices ?? []
            : inputs.ModelChoices;
        var projectedModelIds = inputs.SessionModelCatalogEligible
            ? scopedCatalog?.Choices
                .Where(choice => choice.IsSelectable)
                .Select(choice => choice.Id)
                .Distinct(StringComparer.Ordinal)
                .ToArray() ?? []
            : inputs.AvailableModels;
        var modelChoices = projectedChoices is { Count: > 0 }
            ? projectedChoices
            : projectedModelIds
                .Where(model => !string.IsNullOrWhiteSpace(model))
                .Select(model => new ChatModelChoice(model, model))
                .ToArray();
        var catalogModels = modelChoices.ToArray();
        var defaultReasoningLabel = Localized("Chat_Composer_Reasoning_Default", "Default");
        var selectedModel = catalogModels.FirstOrDefault(
            model => model.MatchesModel(inputs.CurrentThread.Model, inputs.CurrentThread.ModelProvider));
        var thinkingLevels = vm.ThinkingProfile?.Levels?.ToArray() ?? [];
        var canChangeSessionOptions = inputs.CanChangeSessionOptions
            && !controller.IsSendInProgress;
        var canChangeThinking = canChangeSessionOptions
            && modelCatalogStatus is not ChatModelCatalogStatus.Loading
                and not ChatModelCatalogStatus.Unavailable
            && (thinkingLevels.Length > 0 || !string.IsNullOrEmpty(inputs.CurrentThread.ThinkingLevel));
        var knownThinkingIndex = Array.FindIndex(thinkingLevels, option => option.Id == inputs.CurrentThread.ThinkingLevel);
        var thinkingIndex = string.IsNullOrEmpty(inputs.CurrentThread.ThinkingLevel)
            ? 0
            : knownThinkingIndex < 0 ? -1 : knownThinkingIndex + 1;
        var thinkingNames = new[] { defaultReasoningLabel }
            .Concat(thinkingLevels.Select(option => option.Label))
            .ToArray();
        var thinkingLabel = thinkingIndex < 0 ? inputs.CurrentThread.ThinkingLevel! : thinkingNames[thinkingIndex];
        // Minimal conversations have no stop contract, so Send stays disabled while a reply is pending.
        var stopMode = inputs.TurnActive && !props.Minimal;
        var actionLabel = stopMode
            ? Localized("Chat_Composer_Tooltip_Stop", "Stop")
            : Localized("Chat_Composer_Tooltip_Send", "Send");
        const double controlCornerRadius = 4;

        Element IconButton(
            string glyph,
            string automationName,
            Action onClick,
            bool enabled = true,
            string? automationId = null,
            string? foreground = null,
            double glyphSize = 16,
            string? overlayGlyph = null)
        {
            Element Glyph(string value, double size)
            {
                var text = TextBlock(value)
                    .AccessibilityView(Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw)
                    .FontFamily(FluentIconCatalog.SymbolThemeFontFamily)
                    .FontSize(size)
                    .HAlign(HorizontalAlignment.Center)
                    .VAlign(VerticalAlignment.Center)
                    .Set(text => text.IsTextScaleFactorEnabled = false);
                return foreground is null ? text : text.Foreground(Theme.Ref(foreground));
            }

            // Segoe MDL2 (Windows 10) lacks a shield-check glyph, so the check is layered at half size there.
            var icon = overlayGlyph is null
                ? Glyph(glyph, glyphSize)
                : Grid([GridSize.Auto], [GridSize.Auto], Glyph(glyph, glyphSize), Glyph(overlayGlyph, glyphSize / 2));
            return Button(icon, onClick)
                .AutomationName(automationName)
                .Foreground(Theme.Ref("ChatSecondaryTextBrush"))
                .Resources(ChatVisuals.ToolbarButtonResources)
                .Width(32)
                .Height(32)
                .MinWidth(32)
                .MinHeight(32)
                .Padding(0)
                .CornerRadius(controlCornerRadius)
                .IsEnabled(enabled)
                .BorderThickness(0)
                .AutomationId(string.IsNullOrWhiteSpace(automationId) ? string.Empty : automationId)
                .ToolTip(automationName)
                .Set(button => ComposerAutomationVisibility.Prepare(button))
                .OnUnmount(control => ComposerAutomationVisibility.Detach(
                    (FrameworkElement)control));
        }

        Element PickerButton(
            string label,
            string automationName,
            string automationId,
            bool enabled,
            double maxLabelWidth,
            string? itemStatus = null,
            string? leadingGlyph = null,
            string? helpText = null)
        {
            return Button(
                    Grid(
                        [GridSize.Auto, GridSize.Star(), GridSize.Auto],
                        [GridSize.Auto],
                        leadingGlyph is null ? Empty() :
                            TextBlock(leadingGlyph).FontFamily(FluentIconCatalog.SymbolThemeFontFamily)
                                .FontSize(16).Margin(0, 0, 8, 0).VAlign(VerticalAlignment.Center)
                                .AccessibilityView(AccessibilityView.Raw)
                                .Set(text => text.IsTextScaleFactorEnabled = false)
                                .AutomationId(automationId + "Icon").Grid(column: 0),
                        TextBlock(label)
                            .MaxWidth(maxLabelWidth)
                            .FontSize(13)
                            .TextTrimming(TextTrimming.CharacterEllipsis)
                            .TextWrapping(TextWrapping.NoWrap)
                            .HAlign(HorizontalAlignment.Stretch)
                            .VAlign(VerticalAlignment.Center)
                            .Grid(column: 1),
                        TextBlock(FluentIconCatalog.ChevronDown)
                            .Margin(4, 0, 0, 0)
                            .Translation(0, 2, 0)
                            .VAlign(VerticalAlignment.Center)
                            .AccessibilityView(Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw)
                            .FontFamily(FluentIconCatalog.SymbolThemeFontFamily)
                            .FontSize(12)
                            .Set(text => text.IsTextScaleFactorEnabled = false)
                            .Grid(column: 2)),
                    () => { })
                .AutomationName(automationName)
                .Foreground(Theme.Ref("ChatSecondaryTextBrush"))
                .Resources(ChatVisuals.ToolbarButtonResources)
                .MinHeight(32)
                .MinWidth(0)
                .Padding(8, 4)
                .HAlign(HorizontalAlignment.Stretch)
                .CornerRadius(controlCornerRadius)
                .IsEnabled(enabled)
                .BorderThickness(0)
                .AutomationId(automationId)
                .ToolTip(helpText ?? automationName)
                .HelpText(helpText ?? automationName)
                .Set(button =>
                {
                    button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    ComposerAutomationVisibility.Prepare(button);
                })
                .OnUnmount(control => ComposerAutomationVisibility.Detach(
                    (FrameworkElement)control));
        }

        // The row's real width: the composer's prose insets, its 1px border on each side and the
        // reserved scroll-bar gutter. No floor, so a long pill never overflows a very narrow row.
        var attachmentChipMaxWidth = Math.Min(ChatVisuals.AttachmentChipMaxWidth,
            Math.Max(0, viewportWidth - 2 * ChatVisuals.Gutter(viewportWidth) - 2 * ChatVisuals.ProseInset
                - 2 - ChatVisuals.AttachmentRailScrollBarInset));
        // Images render as tiles on their own row above the file pills, so visual and focus order is
        // images first, then files, each in attach order.
        static IReadOnlyList<ChatAttachment> RailOrder(IReadOnlyList<ChatAttachment> attachments) =>
            attachments.Where(attachment => ChatAttachmentChip.ThumbnailFor(attachment) is not null)
                .Concat(attachments.Where(attachment => ChatAttachmentChip.ThumbnailFor(attachment) is null))
                .ToArray();
        void RemoveAttachment(ChatAttachment attachment, FocusState focusState)
        {
            // Read the live list: the view model replaces it on every removal, so a list captured
            // at render time is stale when two removals happen before the next render. Keyed chips
            // unmount the focused button, so keyboard and pointer focus move on deliberately.
            var current = RailOrder(vm.PendingAttachments);
            var index = -1;
            for (var candidate = 0; candidate < current.Count; candidate++)
            {
                if (ReferenceEquals(current[candidate], attachment))
                {
                    index = candidate;
                    break;
                }
            }
            var successor = index < 0 ? null
                : index + 1 < current.Count ? current[index + 1]
                : index > 0 ? current[index - 1]
                : null;
            controller.RemoveAttachment(attachment);
            if (focusState == FocusState.Unfocused)
                return;
            if (successor is not null)
                setAttachmentFocus(new(ChatAttachmentChip.KeyFor(successor), ++attachmentFocusToken.Current, focusState));
            else
                inputControl.Current?.Focus(focusState);
        }
        Element AttachmentChip(ChatAttachment attachment, ImageBrush? thumbnail)
        {
            var key = ChatAttachmentChip.KeyFor(attachment);
            var removeLabel = string.IsNullOrWhiteSpace(attachment.FileName)
                ? Localized("Chat_Attachment_Remove", "Remove attachment")
                : string.Format(CultureInfo.CurrentCulture,
                    Localized("Chat_Attachment_RemoveNamedFormat", "Remove attachment {0}"),
                    attachment.FileName);
            return Component<ChatAttachmentChip, ChatAttachmentChipProps>(new(
                    attachment.FileName,
                    removeLabel,
                    focusState => RemoveAttachment(attachment, focusState),
                    attachmentChipMaxWidth,
                    attachmentFocus?.Key == key ? attachmentFocus : null,
                    thumbnail))
                // Flex rows shrink children by default, which trims names inside a too-narrow pill.
                .Flex(grow: 0, shrink: 0)
                .WithKey(key);
        }
        var pendingAttachments = vm.PendingAttachments;
        var imageTiles = pendingAttachments
            .Select(attachment => (attachment, thumbnail: ChatAttachmentChip.ThumbnailFor(attachment)))
            .Where(item => item.thumbnail is not null)
            .Select(item => AttachmentChip(item.attachment, item.thumbnail))
            .ToArray();
        var filePills = pendingAttachments
            .Where(attachment => ChatAttachmentChip.ThumbnailFor(attachment) is null)
            .Select(attachment => AttachmentChip(attachment, null))
            .ToArray();
        var audioLevel = Math.Clamp(vm.VoiceAudioLevel, 0f, 1f);
        var voiceFeedbackText = string.IsNullOrWhiteSpace(vm.VoiceTranscript)
            ? Localized("Chat_Voice_ListeningPrompt", "Listening…")
            : vm.VoiceTranscript;
        var waveformBars = Enumerable.Range(0, 8)
            .Select(index =>
                (Element)Border(Empty())
                    .Width(4)
                    .Height(4 + 4 * Math.Round(audioLevel * (index % 3 == 1 ? 3 : 2)))
                    .CornerRadius(2)
                    .VAlign(VerticalAlignment.Center)
                    .Background(Theme.SecondaryText))
            .ToArray();
        Element voiceFeedback = !isRecording
            ? Empty()
            : Border(
                    Grid(
                        [GridSize.Star(), GridSize.Auto],
                        [GridSize.Auto],
                        ScrollViewer(TextBlock(voiceFeedbackText)
                            .FontSize(12).TextWrapping(TextWrapping.Wrap)
                            .Foreground(Theme.Ref("ChatSecondaryTextBrush")))
                            .MaxHeight(80)
                            .Set(scroll =>
                            {
                                scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                                scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                                scroll.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                            }).Grid(column: 0),
                        HStack(4, waveformBars).Margin(12, 0, 0, 0).Grid(column: 1)))
                .Padding(8, 4)
                .HAlign(HorizontalAlignment.Stretch);
        var slashPopupVisible = slashDisplay.IsVisible
            && (slashDisplay.IsLoading
                || (slashDisplay.IsArgsMode && slashDisplay.ArgCommand is not null)
                || slashDisplay.Commands.Count > 0);
        var popupCatalogKey = inputs.AvailableCommands is null
            ? "missing"
            : RuntimeHelpers.GetHashCode(inputs.AvailableCommands).ToString(CultureInfo.InvariantCulture);
        var popupArgumentCommandKey = slashDisplay.ArgCommand?.Name
            ?? slashDisplay.ArgCommand?.DisplayName()
            ?? string.Empty;
        var popupStateKey = string.Join(
            "|",
            slashPopupVisible,
            slashDisplay.IsLoading,
            slashDisplay.IsArgsMode,
            popupArgumentCommandKey,
            slashDisplay.Query,
            slashDisplay.SelectedIndex,
            slashDisplay.SelectableCount,
            popupCatalogKey,
            colorScheme);
        FrameworkElement? slashPopupContent;
        if (!slashPopupVisible)
        {
            slashPopupContentRef.Current = (string.Empty, null);
            slashPopupContent = null;
        }
        else if (slashPopupContentRef.Current.Key == popupStateKey)
        {
            slashPopupContent = slashPopupContentRef.Current.Content;
        }
        else if (slashDisplay.IsLoading)
        {
            slashPopupContent = CreateSlashPopupHost(BuildSlashHintPopup(
                Localized("Chat_Composer_Slash_Loading", "Loading commands...")));
            slashPopupContentRef.Current = (popupStateKey, slashPopupContent);
        }
        else if (slashDisplay.IsArgsMode && slashDisplay.ArgCommand is { } argCommand)
        {
            slashPopupContent = CreateSlashPopupHost(BuildSlashArgPopup(
                argCommand,
                slashDisplay.ArgChoices,
                slashDisplay.SelectedIndex,
                choice => CommitSlash(
                    argCommand.BuildArgInsertionText(choice.Value),
                    ReactorSlashMenuState.Closed)));
            slashPopupContentRef.Current = (popupStateKey, slashPopupContent);
        }
        else
        {
            slashPopupContent = CreateSlashPopupHost(BuildSlashPopup(
                slashDisplay.Groups,
                slashDisplay.SelectedIndex,
                slashDisplay.Query,
                colorScheme,
                command =>
                {
                    CommitSlash(
                        command.FirstArgChoices().Count > 0 ? command.DisplayName() + " " : command.BuildInsertionText(),
                        command.FirstArgChoices().Count > 0
                            ? new ReactorSlashMenuState(true, string.Empty, 0, true)
                            : ReactorSlashMenuState.Closed);
                }));
            slashPopupContentRef.Current = (popupStateKey, slashPopupContent);
        }

        var transparentInputBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var agent = ChatWelcomePresentation.AgentIdentity(
            placement?.State.Catalog,
            inputs.CurrentThread.AgentId,
            inputs.AgentIdentity,
            inputs.AgentRosterPresentation);
        var placeholder = inputs.ConnectionState == "connected" && props.PlaceholderOverride is { Length: > 0 } overridePlaceholder
            ? overridePlaceholder
            : PlaceholderFor(inputs.ConnectionState, agent.Name);
        var input = TextBox(
                text,
                // TextChanging already committed the edit. The deferred TextChanged
                // reads the TextBox later and could restore text that a slash commit
                // or clear replaced in the meantime, so it only reports text that
                // TextChanging did not see.
                value =>
                {
                    if (!string.Equals(value, nativeTextRef.Current, StringComparison.Ordinal))
                        vm.SetDraft(value);
                },
                placeholder)
            .AutomationId("ChatComposerInput")
            .AutomationName(placeholder)
            .HelpText(Localized("Chat_Composer_InputHelp", "Enter to send, Shift+Enter for a new line."))
            // Multiline TextBox consumes Enter before bubbling KeyDown. Handle
            // composer shortcuts in preview so only Shift+Enter inserts a newline.
            .OnPreviewKeyDown((sender, args) =>
            {
                if (slashDisplay.IsVisible)
                {
                    switch (args.Key)
                    {
                        case global::Windows.System.VirtualKey.Down when slashDisplay.HasSelection:
                            args.Handled = true;
                            vm.MoveSlashSelection(1);
                            return;

                        case global::Windows.System.VirtualKey.Up when slashDisplay.HasSelection:
                            args.Handled = true;
                            vm.MoveSlashSelection(-1);
                            return;

                        case global::Windows.System.VirtualKey.Enter:
                        case global::Windows.System.VirtualKey.Tab:
                            if (slashDisplay.HasSelection)
                            {
                                args.Handled = true;
                                var commit = vm.CommitSelectedSlashItem();
                                if (commit.Accepted)
                                    FocusAndPlaceCaretAtEnd();
                                return;
                            }

                            if (slashDisplay.IsLoading)
                            {
                                args.Handled = true;
                                if (args.Key == global::Windows.System.VirtualKey.Tab)
                                    vm.DismissSlashMenu();
                                return;
                            }
                             break;

                        case global::Windows.System.VirtualKey.Escape:
                            args.Handled = true;
                            vm.DismissSlashMenu();
                            return;
                    }

                    if (slashDisplay.IsLoading
                        && (args.Key == global::Windows.System.VirtualKey.Up
                            || args.Key == global::Windows.System.VirtualKey.Down))
                    {
                        args.Handled = true;
                        return;
                    }
                }

                if (args.Key != global::Windows.System.VirtualKey.Enter)
                    return;

                var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(
                    global::Windows.System.VirtualKey.Shift);
                if (shift.HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down))
                    return;

                args.Handled = true;
                Send();
            })
            .TextWrapping(TextWrapping.Wrap)
            .MinHeight(props.Compact ? 32 : 44)
            .MaxHeight(200)
            .Padding(props.Compact ? new Thickness(0, 4, 0, 0) : new Thickness(0))
            .IsEnabled(inputs.ConnectionState == "connected")
            .BorderThickness(0)
            .BorderBrush(transparentInputBrush)
            .Background(transparentInputBrush)
            .AcceptsReturn(true)
            .FontFamily(ChatVisuals.BodyFontFamily)
            .FontSize(ChatVisuals.ComposerInputSize)
            .Foreground(Theme.Ref("ChatTextBrush"))
            .ItemStatus(renderItemStatus)
            .Set(control =>
            {
                inputControl.Current = control;
                control.Resources["TextControlBorderThemeThickness"] = new Thickness(0);
                control.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
                control.Resources["TextControlBackground"] = transparentInputBrush;
                control.Resources["TextControlBackgroundFocused"] = transparentInputBrush;
                control.Resources["TextControlBackgroundPointerOver"] = transparentInputBrush;
                control.Resources["TextControlBorderBrush"] = transparentInputBrush;
                control.Resources["TextControlBorderBrushFocused"] = transparentInputBrush;
                control.Resources["TextControlBorderBrushPointerOver"] = transparentInputBrush;
                ComposerAutomationVisibility.Prepare(control);
            })
            .OnMount(control =>
            {
                var textBox = (TextBox)control;
                textBox.Loaded += inputLoadedHandler.Current;
                textBox.TextChanging += textChangingHandler.Current;
                textBox.Paste += pasteHandler.Current;
                ChatVisuals.AttachComposerPlaceholder(textBox);
                textBox.ContextFlyout = CreateComposerContextFlyout(
                    textBox,
                    () => controllerRef.Current,
                    () => !minimalRef.Current);
            })
            .OnUnmount(control =>
            {
                var textBox = (TextBox)control;
                textBox.Loaded -= inputLoadedHandler.Current;
                textBox.TextChanging -= textChangingHandler.Current;
                textBox.Paste -= pasteHandler.Current;
                ChatVisuals.DetachComposerPlaceholder(textBox);
                textBox.ContextFlyout = null;
                ComposerAutomationVisibility.Detach(textBox);
            });
        UseEffect((Func<Action>)(() =>
        {
            if (inputControl.Current is { } anchor)
                DriveSlashPopup(slashPopup, anchor, slashPopupContent, slashPopupVisible, windowed: props.Compact);
            else
                CloseSlashPopup(slashPopup);
            return static () => { };
        }), popupStateKey);

        var modelPickerLabel = string.IsNullOrWhiteSpace(inputs.CurrentThread.Model)
            ? catalogModels.FirstOrDefault(model => model.IsDefault)?.DisplayName
                ?? Localized("Chat_Composer_Accessibility_Model", "Model")
            : selectedModel?.DisplayName
                ?? ChatModelChoice.BuildSelectionId(inputs.CurrentThread.Model!, inputs.CurrentThread.ModelProvider);
        modelPickerLabel = modelCatalogStatus switch
        {
            ChatModelCatalogStatus.Loading => Localized("Chat_Composer_Model_Loading", "Loading models..."),
            ChatModelCatalogStatus.Unavailable => Localized("Chat_Composer_Model_Unavailable", "Models unavailable"),
            _ => modelPickerLabel,
        };
        var reasoningSection = Component<ChatReasoningPicker, ChatReasoningPickerProps>(new(
            thinkingLevels, inputs.CurrentThread.ThinkingLevel, thinkingLabel, canChangeThinking,
            controller.SetThinkingLevel, vm.ThinkingProfile?.Default));
        var modelPicker = Component<ChatModelPicker, ChatModelPickerProps>(new(
            PickerButton(
                modelPickerLabel,
                $"{Localized("Chat_Composer_Accessibility_Model", "Model")}: {modelPickerLabel}. {Localized("Chat_Composer_Accessibility_Reasoning", "Reasoning")}: {thinkingLabel}",
                "ChatComposerModelPicker",
                    canChangeSessionOptions
                    && modelCatalogStatus is not ChatModelCatalogStatus.Loading
                        and not ChatModelCatalogStatus.Unavailable,
                200),
            catalogModels, inputs.CurrentThread.Model, inputs.CurrentThread.ModelProvider,
                canChangeSessionOptions
                && modelCatalogStatus is not ChatModelCatalogStatus.Loading
                    and not ChatModelCatalogStatus.Unavailable,
            choice => controller.SetModel(choice.SelectionId),
            viewportWidth, reasoningSection));

        var attachButton = IconButton(
            FluentIconCatalog.ChatAttach,
            Localized("Chat_Composer_Tooltip_Attach", "Attach"),
            () => props.Session.HostActions.AttachmentPickerRequest?.Invoke(
                controller.CreateAttachmentAppender()),
            props.Session.HostActions.AttachmentPickerRequest is not null,
            "ChatComposerAttach",
            glyphSize: ChatVisuals.ComposerAttachGlyphSize);
        var sandboxState = vm.SandboxStatus switch
        {
            SandboxStatus.Available => Localized("Chat_Composer_Sandbox_Available", "On"),
            SandboxStatus.Compatibility => Localized("Chat_Composer_Sandbox_Compatibility", "Compatibility"),
            SandboxStatus.Unavailable => Localized("Chat_Composer_Sandbox_Unavailable", "Unavailable"),
            SandboxStatus.Disabled => Localized("Chat_Composer_Sandbox_Disabled", "Tools off"),
            _ => Localized("Chat_Composer_Sandbox_Checking", "Checking"),
        };
        var sandboxDescription = vm.SandboxStatus switch
        {
            SandboxStatus.Available => Localized("Chat_Composer_Sandbox_AvailableDescription",
                "Windows supports sandboxing. Each command is checked before it runs."),
            SandboxStatus.Compatibility => Localized("Chat_Composer_Sandbox_CompatibilityDescription",
                "This Windows version does not support sandboxing. Approved commands run without it."),
            SandboxStatus.Unavailable => Localized("Chat_Composer_Sandbox_UnavailableDescription",
                "Sandboxing could not be verified. Commands are blocked."),
            SandboxStatus.Disabled => Localized("Chat_Composer_Sandbox_DisabledDescription",
                "System tools are off. Commands cannot run on this node."),
            _ => Localized("Chat_Composer_Sandbox_CheckingDescription", "Checking Windows sandbox support."),
        };
        var sandboxTitle = $"{Localized("Chat_Composer_Sandbox_Title", "Node Sandbox")}: {sandboxState}";
        var sandboxForeground = vm.SandboxStatus == SandboxStatus.Available ? "ChatSandboxOnBrush" : "ChatSecondaryTextBrush";
        var sandboxSettingsLabel = Localized("Chat_Composer_Sandbox_OpenSettings", "Sandbox settings");
        var sandboxOn = vm.SandboxStatus == SandboxStatus.Available;
        // Windows 11's Segoe Fluent Icons has a real shield-check; Windows 10's MDL2 font does not.
        var nativeShieldCheck = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
        var sandboxButton = Flyout(
            IconButton(sandboxOn && nativeShieldCheck ? FluentIconCatalog.SandboxOn : FluentIconCatalog.Sandbox,
                sandboxTitle, () => { },
                automationId: "ChatComposerSandbox",
                foreground: sandboxForeground,
                overlayGlyph: sandboxOn && !nativeShieldCheck ? FluentIconCatalog.Check : null)
                .OnMountAdd(control => sandboxAnchor.Current = (Button)control),
            VStack(0,
                VStack(8,
                    Grid([GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                        TextBlock(Localized("Chat_Composer_Sandbox_Title", "Node Sandbox"))
                            .TextWrapping(TextWrapping.Wrap)
                            .Set(ChatVisuals.StyleFlyoutHeading),
                        TextBlock(sandboxState)
                            .Set(ChatVisuals.StyleFlyoutCaption)
                            .Foreground(Theme.Ref(sandboxForeground))
                            .Margin(12, 0, 0, 0)
                            .VAlign(VerticalAlignment.Center)
                            .AutomationId("ChatSandboxStatus")
                            .Grid(column: 1)),
                    TextBlock(sandboxDescription).TextWrapping(TextWrapping.Wrap)
                        .Set(ChatVisuals.StyleFlyoutCaption)
                        .Foreground(Theme.Ref("ChatSecondaryTextBrush"))
                        .AutomationId("ChatSandboxDescription"))
                    .Padding(16),
                Border(null).Height(1).Background(Theme.Ref("ChatStrokeBrush")),
                Button(Grid([GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                        TextBlock(sandboxSettingsLabel).TextWrapping(TextWrapping.Wrap)
                            .Set(ChatVisuals.StyleFlyoutCaption),
                        TextBlock(FluentIconCatalog.ChevronR)
                            .FontFamily(FluentIconCatalog.SymbolThemeFontFamily)
                            .FontSize(12)
                            .AccessibilityView(AccessibilityView.Raw)
                            .Set(text => text.IsTextScaleFactorEnabled = false)
                            .Margin(12, 0, 0, 0)
                            .VAlign(VerticalAlignment.Center)
                            .Grid(column: 1)), () =>
                    {
                        sandboxAnchor.Current?.Flyout?.Hide();
                        props.Session.HostActions.SandboxSettingsNavigation?.Invoke();
                    })
                    .SubtleButton().MinHeight(36).Padding(12, 8).ThemedCorner(8).Margin(4)
                    .AutomationId("ChatSandboxOpenSettings")
                    .AutomationName(sandboxSettingsLabel)
                    .IsEnabled(props.Session.HostActions.SandboxSettingsNavigation is not null)
                    .HAlign(HorizontalAlignment.Stretch)
                    .HorizontalContentAlignment(HorizontalAlignment.Stretch))
                .Width(Math.Min(280, Math.Max(200, viewportWidth - 24)))
                .AutomationId("ChatSandboxPopup")
                .AutomationName(sandboxTitle))
            .Set(ChatVisuals.StyleLeadingPicker);
        var voiceButton = IconButton(
            isRecording
                ? FluentIconCatalog.Stop
                : FluentIconCatalog.VoiceAct,
            isRecording
                ? Localized("Chat_Composer_Tooltip_Stop", "Stop")
                : Localized("Chat_Composer_Tooltip_Voice", "Voice"),
            () =>
            {
                if (isRecording)
                    controller.StopVoiceRecording();
                else
                    controller.StartVoiceRecording();
            },
            props.Session.HostActions.VoiceCaptureRequest is not null,
            "ChatComposerVoice");

        var primaryEnabled = stopMode || (vm.CanSend && !inputs.TurnActive);
        Element primaryAction = Button(
                    Border(
                        TextBlock(stopMode ? FluentIconCatalog.StopFilled : FluentIconCatalog.ChatSubmit)
                            .AccessibilityView(Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw)
                            .FontFamily(FluentIconCatalog.SymbolThemeFontFamily)
                            .FontSize(stopMode ? ChatVisuals.ComposerStopGlyphSize : ChatVisuals.ComposerSendGlyphSize)
                            .Foreground(Theme.Ref(primaryEnabled ? "TextOnAccentFillColorPrimaryBrush" : "ChatSendDisabledTextBrush"))
                            .HAlign(HorizontalAlignment.Center)
                            .VAlign(VerticalAlignment.Center)
                            .Set(text => text.IsTextScaleFactorEnabled = false))
                        .Width(ChatVisuals.ComposerSendSize)
                        .Height(ChatVisuals.ComposerSendSize)
                        .CornerRadius(ChatVisuals.ComposerSendSize / 2)
                        .Background(Theme.Ref(primaryEnabled ? "AccentFillColorDefaultBrush" : "ChatSendDisabledBrush")),
                    () =>
                    {
                        if (stopMode)
                            controller.Stop();
                        else if (!inputs.TurnActive)
                            Send();
                    })
                .Resources(ChatVisuals.SendButtonResources)
                .AutomationName(actionLabel)
                .Width(ChatVisuals.ComposerSendTargetSize)
                .Height(ChatVisuals.ComposerSendTargetSize)
                .MinWidth(ChatVisuals.ComposerSendTargetSize)
                .MinHeight(ChatVisuals.ComposerSendTargetSize)
                .Padding(0)
                .BorderThickness(0)
                .CornerRadius(ChatVisuals.ComposerSendTargetSize / 2)
                .AutomationId("ChatComposerPrimaryAction")
                .IsEnabled(primaryEnabled)
                .ToolTip(actionLabel)
                .Set(button => ComposerAutomationVisibility.Prepare(button))
                .OnUnmount(control => ComposerAutomationVisibility.Detach(
                    (FrameworkElement)control));

        Element leading = HStack(4, attachButton, sandboxButton).VAlign(VerticalAlignment.Center);
        var contextRing = Component<ChatContextUsageIndicator, ChatContextUsageIndicatorProps>(
            new(inputs.ContextUsage, viewportWidth, props.Throughput, inputs.CurrentThread.Id, inputs.TurnActive));
        var pickers = Grid(
            [GridSize.Star(), GridSize.Auto],
            [GridSize.Auto],
            modelPicker.Margin(0, 0, 4, 0).Grid(column: 0),
            contextRing.Grid(column: 1))
            .MaxWidth(360)
            .HAlign(HorizontalAlignment.Right).VAlign(VerticalAlignment.Center);
        var rightToolbar = HStack(4, voiceButton, primaryAction)
            .HAlign(HorizontalAlignment.Right)
            .VAlign(VerticalAlignment.Center);
        var toolbar = (props.Minimal
                ? Grid(
                    [GridSize.Star()],
                    [GridSize.Auto],
                    primaryAction.HAlign(HorizontalAlignment.Right).VAlign(VerticalAlignment.Center).Grid(column: 0))
                : Grid(
                    [GridSize.Auto, GridSize.Star(), GridSize.Auto],
                    [GridSize.Auto],
                    leading.Margin(0, 0, 4, 0).Grid(column: 0),
                    pickers.Grid(column: 1),
                    rightToolbar.Margin(4, 0, 0, 0).Grid(column: 2)))
            // The web footer sits 8px from the frame while the editor keeps the wider prose inset.
            .Margin(ChatVisuals.ComposerToolbarInset - ChatVisuals.ProseInset, 0,
                ChatVisuals.ComposerToolbarInset - ChatVisuals.ProseInset, 0);

        var composerChildren = new List<Element>();
        if (inputs.ConnectionState != "connected")
            composerChildren.Add(TextBlock(placeholder)
                .FontSize(12).TextWrapping(TextWrapping.Wrap)
                .Foreground(Theme.Ref("ChatSecondaryTextBrush"))
                .AutomationId("ChatComposerConnectionStatus")
                .LiveRegion(Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite));
        if (isRecording)
            composerChildren.Add(voiceFeedback);
        if (placement?.State is { Error: { } placementError })
            composerChildren.Add(TextBlock(NativeChatPlacementPicker.ErrorText(placementError))
                .FontSize(12).TextWrapping(TextWrapping.Wrap)
                .Foreground(Theme.Ref("ChatSecondaryTextBrush"))
                .AutomationId("ChatPlacementError")
                .LiveRegion(AutomationLiveSetting.Polite));
        else if (placement?.State.Preparing == true)
            composerChildren.Add(TextBlock(Localized("Chat_Placement_Preparing", "Preparing chat location..."))
                .FontSize(12).Foreground(Theme.Ref("ChatSecondaryTextBrush"))
                .AutomationId("ChatPlacementProgress")
                .LiveRegion(AutomationLiveSetting.Polite));
        if (placement?.State.DraftStatusMessage is { Length: > 0 } draftStatusMessage)
            composerChildren.Add(TextBlock(draftStatusMessage)
                .FontSize(12).TextWrapping(TextWrapping.Wrap)
                .Foreground(Theme.Ref("ChatSecondaryTextBrush"))
                .AutomationId("ChatDraftSendStatus")
                .LiveRegion(AutomationLiveSetting.Polite));
        if (imageTiles.Length + filePills.Length > 0)
        {
            Element WrapRow(Element[] children, string key) => children.Length == 0
                ? Empty().WithKey(key)
                : (FlexRow(children) with
                {
                    Wrap = Microsoft.UI.Reactor.Layout.FlexWrap.Wrap,
                    ColumnGap = ChatVisuals.AttachmentChipGap,
                    RowGap = ChatVisuals.AttachmentChipGap,
                }).WithKey(key);
            // Image tiles wrap on their own row above the file pills, and both grow the composer. The
            // cap allows one row of tiles plus four pill rows before the rail scrolls vertically.
            var railMaxHeight = ChatVisuals.AttachmentRailMaxHeight + (imageTiles.Length > 0
                ? ChatVisuals.AttachmentThumbnailCell + (filePills.Length > 0 ? ChatVisuals.AttachmentRailRowGap : 0)
                : 0);
            composerChildren.Add(ScrollViewer(Border(VStack(
                        imageTiles.Length > 0 && filePills.Length > 0 ? ChatVisuals.AttachmentRailRowGap : 0,
                        WrapRow(imageTiles, "attachment-images"),
                        WrapRow(filePills, "attachment-files")))
                    // Vertical room keeps focus visuals inside the clipped scroller. The trailing gutter is
                    // always reserved: toggling it with overflow could keep its own overflow alive.
                    .Padding(0, 3, ChatVisuals.AttachmentRailScrollBarInset, 3))
                .MaxHeight(railMaxHeight)
                .AutomationId("ChatAttachmentRail")
                .Set(scroll =>
                {
                    scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                    scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                }));
        }
        // Status and attachment rows can be inserted before this stable editor/toolbar tail.
        if (props.Compact)
            composerChildren.Add(Grid(
                [GridSize.Auto, GridSize.Star(), GridSize.Auto, GridSize.Auto],
                [GridSize.Auto],
                attachButton.VAlign(VerticalAlignment.Bottom).Grid(column: 0),
                input.WithKey("chat-composer-input").Margin(8, 0).Grid(column: 1),
                voiceButton.VAlign(VerticalAlignment.Bottom).Grid(column: 2),
                primaryAction.VAlign(VerticalAlignment.Bottom).Margin(4, 0, 0, 0).Grid(column: 3)));
        else
        {
            composerChildren.Add(input.WithKey("chat-composer-input"));
            composerChildren.Add(toolbar.WithKey("chat-composer-toolbar"));
        }

        var writingSurface = Border(
            VStack(props.Compact ? ChatVisuals.CompactGap : 8, composerChildren.ToArray())
            .Padding(props.Compact ? new Thickness(8) : new Thickness(ChatVisuals.ProseInset, 12, ChatVisuals.ProseInset, 8)))
            .BorderThickness(1)
            .ThemedCorner(() => ChatVisuals.ComposerRadius)
            .MinHeight(props.Compact ? 50 : ChatVisuals.ComposerMinHeight)
            .Background(Theme.Ref("ChatComposerBrush"))
            .BorderBrush(Theme.Ref("ChatStrokeBrush"))
            .HAlign(HorizontalAlignment.Stretch)
            .AutomationId("ChatWritingSurface");
        var surfaces = new List<Element>();
        if (!props.Compact)
            surfaces.Add(inputs.ShowPlacementPickers
            ? ReactorChatWelcome.Header(agent, viewportWidth)
            : Empty());
        if (inputs.ShowPlacementPickers && placement is not null)
        {
            Element LocationControl(bool environment)
            {
                var title = environment
                    ? Localized("Chat_Placement_Environment", "Environment")
                    : Localized("Chat_Placement_Workspace", "Workspace");
                var state = placement.State;
                var selection = state.Selection;
                var showPicker = inputs.PlacementTargetIsNew ||
                    (environment ? state.HasEnvironmentChoices : state.HasWorkspaceChoices);
                var label = !state.SelectionIsKnown
                    ? state.Loading ? Localized("Chat_Placement_Loading", "Loading locations...")
                        : Localized("Chat_Placement_Unknown", "Not verified")
                    : environment ? selection?.Environment.Label
                    : selection is null ? null : !showPicker && selection.Workspace.Path is { } path
                        ? path : NativeChatPlacementPicker.WorkspaceLabel(selection.Workspace);
                label ??= title;
                var name = $"{title}: {label}";
                var detail = !environment && state.SelectionIsKnown && selection?.Workspace.Path is { } workspacePath
                    ? $"{name}\n{workspacePath}" : name;
                var glyph = environment ? FluentIconCatalog.System : FluentIconCatalog.Folder;
                if (!showPicker)
                {
                    return Border(Grid([GridSize.Auto, GridSize.Star()], [GridSize.Auto],
                            TextBlock(glyph).FontFamily(FluentIconCatalog.SymbolThemeFontFamily)
                                .FontSize(16).Margin(0, 0, 8, 0).VAlign(VerticalAlignment.Center)
                                .Foreground(Theme.Ref("ChatSecondaryTextBrush"))
                                .AccessibilityView(AccessibilityView.Raw)
                                .Set(text => text.IsTextScaleFactorEnabled = false).Grid(column: 0),
                            TextBlock(label).FontSize(13).TextTrimming(TextTrimming.CharacterEllipsis)
                                .TextWrapping(TextWrapping.NoWrap).VAlign(VerticalAlignment.Center)
                                .Foreground(Theme.Ref("ChatSecondaryTextBrush"))
                                .AutomationName(name)
                                .HelpText(detail)
                                .Grid(column: 1)))
                        .MinHeight(32).Padding(8, 4).ToolTip(detail)
                        .AutomationId(environment ? "ChatEnvironmentLocation" : "ChatWorkspaceLocation");
                }
                var target = PickerButton(label, name,
                    environment ? "ChatEnvironmentPicker" : "ChatWorkspacePicker",
                    placement.CanEdit && !state.Loading, Math.Max(40, (viewportWidth - 148) / 2),
                    leadingGlyph: glyph, helpText: detail);
                return Component<ChatPlacementPicker, ChatPlacementPickerProps>(
                    new(target, placement, environment, viewportWidth));
            }
            surfaces.Add(Grid([GridSize.Star(), GridSize.Star()], [GridSize.Auto],
                LocationControl(true).Grid(column: 0),
                LocationControl(false).Margin(8, 0, 0, 0).Grid(column: 1))
                .MaxWidth(480).HAlign(HorizontalAlignment.Left)
                .AutomationId("ChatPlacementPickers"));
            if (placement.State.Error == ChatPlacementError.DiscoveryFailed)
                surfaces.Add(Button(Localized("Chat_Placement_Retry", "Retry"), () => { _ = placement.RefreshAsync(); })
                    .AutomationId("ChatPlacementDiscoveryRetry")
                    .AutomationName(Localized("Chat_Placement_Retry", "Retry"))
                    .IsEnabled(placement.CanEdit && !placement.State.Loading)
                    .HAlign(HorizontalAlignment.Left));
        }
        else if (!props.Compact)
        {
            surfaces.Add(Empty());
        }
        surfaces.Add(writingSurface.WithKey("chat-writing-surface"));
        return Border(VStack(8, surfaces.ToArray())
                .MaxWidth(ChatVisuals.ReadingWidth)
                .Margin(props.Compact
                    ? new Thickness(0)
                    : new Thickness(ChatVisuals.Gutter(viewportWidth), ChatVisuals.TurnGap,
                        ChatVisuals.Gutter(viewportWidth), ChatVisuals.ComposerBottomInset))
                .HAlign(HorizontalAlignment.Stretch))
            .OnMount(control => ChatVisuals.Observe(control, setViewportWidth))
            .OnUnmount(ChatVisuals.StopObserving);
    }

    private static void CloseSlashPopup(Ref<Microsoft.UI.Xaml.Controls.Primitives.Popup?> popupRef)
    {
        if (popupRef.Current is not { } popup)
            return;

        popup.IsOpen = false;
        if (popup.Child is ReactorHostControl host)
            host.Dispose();
        popup.Child = null;
        popup.PlacementTarget = null;
    }

    private static ReactorHostControl CreateSlashPopupHost(Element content)
    {
        var host = new ReactorHostControl();
        host.Mount(_ => content);
        return host;
    }

    private static void DriveSlashPopup(
        Ref<Microsoft.UI.Xaml.Controls.Primitives.Popup?> popupRef,
        TextBox anchor,
        FrameworkElement? content,
        bool visible,
        bool windowed)
    {
        var popup = popupRef.Current;
        if (popup is null)
        {
            // The desktop lobster's host window is click-through and clipped to the mascot,
            // so its quick chat needs a windowed popup that can leave those bounds.
            popup = new Microsoft.UI.Xaml.Controls.Primitives.Popup
            {
                IsLightDismissEnabled = false,
                ShouldConstrainToRootBounds = !windowed,
            };
            popupRef.Current = popup;
        }

        if (!visible || content is null || anchor.XamlRoot is null)
        {
            CloseSlashPopup(popupRef);
            return;
        }

        content.Width = Math.Max(280, anchor.ActualWidth > 0 ? anchor.ActualWidth : 360);
        popup.XamlRoot = anchor.XamlRoot;
        popup.PlacementTarget = anchor;
        popup.DesiredPlacement = Microsoft.UI.Xaml.Controls.Primitives.PopupPlacementMode.Top;
        if (popup.Child is ReactorHostControl previousHost
            && !ReferenceEquals(previousHost, content))
            previousHost.Dispose();
        popup.Child = content;
        popup.IsOpen = true;
    }

    private static Element BuildSlashHintPopup(string text)
    {
        return SlashShell(
            TextBlock(text)
                .FontSize(12)
                .Foreground(Theme.SecondaryText)
                .Margin(8, 6, 8, 6));
    }

    private static Element BuildSlashPopup(
        IReadOnlyList<CommandCategoryGroup> groups,
        int selectedIndex,
        string query,
        ColorScheme colorScheme,
        Action<GatewayCommand> onPick)
    {
        var rows = new List<Element>();
        var index = 0;
        foreach (var group in groups)
        {
            rows.Add(SlashCategoryHeader(CommandCategories.Label(group.Category)));
            foreach (var command in group.Commands)
            {
                rows.Add(SlashRow(command, index == selectedIndex, query, colorScheme, onPick));
                index++;
            }
        }

        return SlashShell(
            ScrollView(VStack(0, rows.ToArray()))
                .MaxHeight(280)
                .Set(scrollViewer =>
                {
                    scrollViewer.VerticalScrollBarVisibility = ScrollingScrollBarVisibility.Auto;
                    scrollViewer.HorizontalScrollBarVisibility = ScrollingScrollBarVisibility.Hidden;
                }));
    }

    private static Element SlashCategoryHeader(string text)
    {
        return TextBlock((text ?? string.Empty).ToUpperInvariant())
            .FontSize(11)
            .SemiBold()
            .CharacterSpacing(60)
            .Foreground(Theme.TertiaryText)
            .Margin(8, 8, 8, 2);
    }

    private static Element BuildSlashArgPopup(
        GatewayCommand command,
        IReadOnlyList<GatewayCommandArgChoice> choices,
        int selectedIndex,
        Action<GatewayCommandArgChoice> onPick)
    {
        var argDescription = command.Args?.FirstOrDefault()?.Description;
        var headerText = !string.IsNullOrWhiteSpace(argDescription)
            ? $"{command.DisplayName()}  {argDescription}"
            : !string.IsNullOrWhiteSpace(command.Description)
                ? $"{command.DisplayName()}  {command.Description}"
                : command.DisplayName();
        var rows = new List<Element>
        {
            TextBlock(headerText)
                .FontSize(11)
                .SemiBold()
                .TextTrimming(TextTrimming.CharacterEllipsis)
                .MaxLines(1)
                .Foreground(Theme.TertiaryText)
                .Margin(8, 6, 8, 2),
        };
        for (var index = 0; index < choices.Count; index++)
            rows.Add(SlashArgRow(command, choices[index], index == selectedIndex, onPick));

        return SlashShell(
            ScrollView(VStack(0, rows.ToArray()))
                .MaxHeight(280)
                .Set(scrollViewer =>
                {
                    scrollViewer.VerticalScrollBarVisibility = ScrollingScrollBarVisibility.Auto;
                    scrollViewer.HorizontalScrollBarVisibility = ScrollingScrollBarVisibility.Hidden;
                }));
    }

    private static Element SlashArgRow(
        GatewayCommand command,
        GatewayCommandArgChoice choice,
        bool selected,
        Action<GatewayCommandArgChoice> onPick)
    {
        var label = string.IsNullOrWhiteSpace(choice.Label) ? choice.Value : choice.Label;
        var background = selected ? Theme.SubtleFill : Theme.Ref("SubtleFillColorTransparentBrush");
        return Button(
                HStack(
                    8,
                    TextBlock(label)
                        .FontSize(13)
                        .SemiBold()
                        .VAlign(VerticalAlignment.Center)
                        .Foreground(Theme.PrimaryText),
                    TextBlock($"{command.DisplayName()} {choice.Value}")
                        .FontSize(12)
                        .VAlign(VerticalAlignment.Center)
                        .TextTrimming(TextTrimming.CharacterEllipsis)
                        .MaxLines(1)
                        .Foreground(Theme.SecondaryText)),
                () => onPick(choice))
            .Padding(8, 7, 8, 7)
            .HAlign(HorizontalAlignment.Stretch)
            .ThemedCorner(6)
            .AutomationName($"Choose {label} for {command.DisplayName()}")
            .Resources(resources => resources
                .Set("ButtonBackground", background)
                .Set("ButtonBorderBrush", Theme.Ref("SubtleFillColorTransparentBrush")))
            .HorizontalContentAlignment(HorizontalAlignment.Left)
            .BorderThickness(0)
            .OnMountAdd(element =>
            {
                if (selected)
                    element.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            });
    }

    private static Element SlashShell(Element child)
    {
        return Border(child)
            .Padding(4)
            .ThemedCorner(8)
            .Background(Theme.Ref("AcrylicBackgroundFillColorDefaultBrush"))
            .WithBorder(Theme.Ref("SurfaceStrokeColorFlyoutBrush"), 1)
            .Translation(0, 0, 32)
            .Set(border => border.Shadow = new ThemeShadow());
    }

    private static Element SlashRow(
        GatewayCommand command,
        bool selected,
        string query,
        ColorScheme colorScheme,
        Action<GatewayCommand> onPick)
    {
        var cells = new List<Element>
        {
            TextBlock(SlashGlyph(command))
                .FontFamily(FluentIconCatalog.SymbolThemeFontFamily)
                .FontSize(14)
                .VAlign(VerticalAlignment.Center)
                .Foreground(Theme.SecondaryText)
                .AccessibilityView(Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw)
                .Grid(row: 0, column: 0),
            TextBlock(command.DisplayName())
                .FontSize(13)
                .SemiBold()
                .VAlign(VerticalAlignment.Center)
                .Foreground(Theme.PrimaryText)
                .Set(textBlock => ApplyQueryHighlight(textBlock, query, colorScheme))
                .Grid(row: 0, column: 1),
        };
        var args = command.ArgTemplate();
        if (!string.IsNullOrWhiteSpace(args))
        {
            cells.Add(
                TextBlock(args)
                    .FontSize(12)
                    .FontFamily("Consolas")
                    .VAlign(VerticalAlignment.Center)
                    .Foreground(Theme.SecondaryText)
                    .Grid(row: 0, column: 2));
        }

        if (!string.IsNullOrWhiteSpace(command.Description))
        {
            cells.Add(
                TextBlock(command.Description!)
                    .FontSize(12)
                    .VAlign(VerticalAlignment.Center)
                    .HAlign(HorizontalAlignment.Right)
                    .TextAlignment(TextAlignment.Right)
                    .TextTrimming(TextTrimming.CharacterEllipsis)
                    .MaxLines(1)
                    .Foreground(Theme.SecondaryText)
                    .Set(textBlock => ApplyQueryHighlight(textBlock, query, colorScheme))
                    .Grid(row: 0, column: 3));
        }

        var options = command.OptionCount();
        if (options > 0)
        {
            cells.Add(SlashBadge($"{options} options").Grid(row: 0, column: 4));
        }

        var background = selected ? Theme.SubtleFill : Theme.Ref("SubtleFillColorTransparentBrush");
        return Button(
                Grid(
                    [GridSize.Auto, GridSize.Auto, GridSize.Auto, GridSize.Star(), GridSize.Auto],
                    [GridSize.Auto],
                    cells.ToArray())
                    .Set(grid => grid.ColumnSpacing = 8)
                    .VAlign(VerticalAlignment.Center),
                () => onPick(command))
            .Padding(8, 7, 8, 7)
            .HAlign(HorizontalAlignment.Stretch)
            .ThemedCorner(6)
            .AutomationName($"Insert {command.DisplayName()}")
            .Resources(resources => resources
                .Set("ButtonBackground", background)
                .Set("ButtonBorderBrush", Theme.Ref("SubtleFillColorTransparentBrush")))
            .HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .BorderThickness(0)
            .OnMountAdd(element =>
            {
                if (selected)
                    element.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            });
    }

    private static Element SlashBadge(string text)
    {
        return Border(
                TextBlock(text)
                    .FontSize(10)
                    .SemiBold()
                    .Foreground(Theme.Ref("TextOnAccentFillColorPrimaryBrush")))
            .Padding(6, 1, 6, 1)
            .CornerRadius(4)
            .VAlign(VerticalAlignment.Center)
            .Background(Theme.AccentSecondary);
    }

    private static void ApplyQueryHighlight(TextBlock textBlock, string? query, ColorScheme colorScheme)
    {
        textBlock.TextHighlighters.Clear();
        var text = textBlock.Text ?? string.Empty;
        var normalized = (query ?? string.Empty).Trim().TrimStart('/').Trim();
        if (normalized.Length == 0 || text.Length < normalized.Length || colorScheme == ColorScheme.HighContrast)
            return;

        var isDark = colorScheme == ColorScheme.Dark;
        if (ThemeRef.Resolve("AccentFillColorDefaultBrush", isDark) is not SolidColorBrush accent
            || ThemeRef.Resolve("TextFillColorPrimaryBrush", isDark) is not Brush foreground)
            return;

        var accentColor = accent.Color;
        var highlighter = new Microsoft.UI.Xaml.Documents.TextHighlighter
        {
            Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(31, accentColor.R, accentColor.G, accentColor.B)),
            Foreground = foreground,
        };

        for (var index = 0; index <= text.Length - normalized.Length;)
        {
            var found = text.IndexOf(normalized, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
                break;
            highlighter.Ranges.Add(new Microsoft.UI.Xaml.Documents.TextRange
            {
                StartIndex = found,
                Length = normalized.Length,
            });
            index = found + normalized.Length;
        }

        if (highlighter.Ranges.Count > 0)
            textBlock.TextHighlighters.Add(highlighter);
    }

    private static string SlashGlyph(GatewayCommand command)
    {
        var name = (command.NativeName ?? command.DisplayName()).Trim().TrimStart('/').ToLowerInvariant()
            .Replace(':', '_')
            .Replace('.', '_')
            .Replace('-', '_');
        return name switch
        {
            "help" or "commands" => "\uE82D",
            "status" or "usage" => "\uE9D9",
            "export" or "export_session" => "\uE896",
            "skill" or "fast" => "\uE945",
            "model" or "models" or "think" => "\uE713",
            "new" => "\uE710",
            "reset" or "redirect" => "\uE72C",
            "compact" => "\uE9F3",
            "stop" => "\uE71A",
            "clear" => "\uE74D",
            "agents" => "\uE7F4",
            "subagents" => "\uE8B7",
            "steer" => "\uE724",
            "tts" => "\uE767",
            _ => "\uE756",
        };
    }

    private static global::Windows.ApplicationModel.DataTransfer.DataPackageView? GetBitmapClipboardContent()
    {
        try
        {
            var content = global::Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            return content is not null
                && content.Contains(
                    global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap)
                    ? content
                    : null;
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            OpenClawTray.Services.Logger.Debug(
                $"Reactor chat composer: clipboard access failed: {ex.Message}");
            return null;
        }
    }

    private static MenuFlyout CreateComposerContextFlyout(
        TextBox textBox,
        Func<ChatComposerController> getController,
        Func<bool> allowImages)
    {
        var undoItem = CreateStandardMenuItem(
            Microsoft.UI.Xaml.Input.StandardUICommandKind.Undo,
            textBox.Undo);
        var redoItem = CreateStandardMenuItem(
            Microsoft.UI.Xaml.Input.StandardUICommandKind.Redo,
            textBox.Redo);
        var cutItem = CreateStandardMenuItem(
            Microsoft.UI.Xaml.Input.StandardUICommandKind.Cut,
            textBox.CutSelectionToClipboard);
        var copyItem = CreateStandardMenuItem(
            Microsoft.UI.Xaml.Input.StandardUICommandKind.Copy,
            textBox.CopySelectionToClipboard);
        var pasteItem = CreateStandardMenuItem(
            Microsoft.UI.Xaml.Input.StandardUICommandKind.Paste,
            () =>
            {
                if (allowImages() && GetBitmapClipboardContent() is { } clipboardContent)
                    _ = getController().PasteImageAsync(clipboardContent);
                else
                    PasteTextFromClipboard(textBox);
            });
        var selectAllItem = CreateStandardMenuItem(
            Microsoft.UI.Xaml.Input.StandardUICommandKind.SelectAll,
            textBox.SelectAll);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(
            pasteItem,
            "ChatComposerPasteMenuItem");

        var editSeparator = new MenuFlyoutSeparator();
        var selectAllSeparator = new MenuFlyoutSeparator();
        var menu = new MenuFlyout();
        menu.Items.Add(undoItem);
        menu.Items.Add(redoItem);
        menu.Items.Add(editSeparator);
        menu.Items.Add(cutItem);
        menu.Items.Add(copyItem);
        menu.Items.Add(pasteItem);
        menu.Items.Add(selectAllSeparator);
        menu.Items.Add(selectAllItem);
        // The editor owns shortcuts outside the flyout. Inside the open menu,
        // scope them to its native presenter so its advertised shortcuts work
        // without leaving another editing route active after dismissal.
        menu.Opened += (_, _) =>
        {
            DependencyObject? presenter = pasteItem;
            while (presenter is not null && presenter is not MenuFlyoutPresenter)
                presenter = VisualTreeHelper.GetParent(presenter);
            SetMenuAccelerators(presenter);
        };
        menu.Closed += (_, _) => SetMenuAccelerators(null);

        void SetMenuAccelerators(DependencyObject? scopeOwner)
        {
            foreach (var item in menu.Items.OfType<MenuFlyoutItem>())
            foreach (var accelerator in ((Microsoft.UI.Xaml.Input.StandardUICommand)item.Command).KeyboardAccelerators)
            {
                if (scopeOwner is not null)
                    accelerator.ScopeOwner = scopeOwner;
                accelerator.IsEnabled = scopeOwner is not null;
            }
        }

        menu.Opening += (_, _) =>
        {
            var state = ChatComposerContextMenuState.Project(
                textBox.CanUndo,
                textBox.CanRedo,
                textBox.SelectionLength > 0,
                ClipboardContainsPasteContent(),
                !string.IsNullOrEmpty(textBox.Text));
            undoItem.Visibility = ToVisibility(state.ShowUndo);
            redoItem.Visibility = ToVisibility(state.ShowRedo);
            cutItem.Visibility = ToVisibility(state.ShowCut);
            copyItem.Visibility = ToVisibility(state.ShowCopy);
            pasteItem.Visibility = ToVisibility(state.ShowPaste);
            selectAllItem.Visibility = ToVisibility(state.ShowSelectAll);
            editSeparator.Visibility = ToVisibility(state.ShowEditSeparator);
            selectAllSeparator.Visibility = ToVisibility(state.ShowSelectAllSeparator);
        };
        return menu;
    }

    private static Visibility ToVisibility(bool visible) =>
        visible ? Visibility.Visible : Visibility.Collapsed;

    private static MenuFlyoutItem CreateStandardMenuItem(
        Microsoft.UI.Xaml.Input.StandardUICommandKind kind,
        Action execute)
    {
        var command = new Microsoft.UI.Xaml.Input.StandardUICommand(kind);
        // Keep native shortcut hints, but do not enable menu shortcuts until
        // the opened flyout can bind them to its own native presenter.
        foreach (var accelerator in command.KeyboardAccelerators)
            accelerator.IsEnabled = false;
        command.CanExecuteRequested += (_, args) => args.CanExecute = true;
        command.ExecuteRequested += (_, _) => execute();
        return new MenuFlyoutItem
        {
            Command = command,
            Visibility = Visibility.Collapsed,
        };
    }

    private static bool ClipboardContainsPasteContent()
    {
        try
        {
            var content = global::Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            return content is not null
                && (content.Contains(
                        global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap)
                    || content.Contains(
                        global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text));
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            OpenClawTray.Services.Logger.Debug(
                $"Reactor chat composer: clipboard access failed: {ex.Message}");
            return false;
        }
    }

    private static void PasteTextFromClipboard(TextBox textBox)
    {
        try
        {
            textBox.PasteFromClipboard();
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            OpenClawTray.Services.Logger.Debug(
                $"Reactor chat composer: clipboard text paste failed: {ex.Message}");
        }
    }

    private static string PlaceholderFor(string connectionState, string agentName) => connectionState switch
    {
        "connected" => string.Format(
            Localized("Chat_Composer_Placeholder_ConnectedFormat", "Message {0}"),
            agentName),
        "connecting" => Localized("Chat_Composer_Placeholder_Connecting", "Connecting…"),
        "incompatible-gateway" => Localized(
            "Chat_Composer_Placeholder_IncompatibleGateway",
            "Gateway update required: incompatible version"),
        _ => Localized("Chat_Composer_Placeholder_NotConnected", "Not connected"),
    };

    private static string Localized(string key, string fallback)
    {
        var value = LocalizationHelper.GetString(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal)
            ? fallback
            : value;
    }
}

internal static class ComposerAutomationVisibility
{
    // Intentional Reactor escape hatch. Readiness depends on post-layout measurements
    // and temporary Loaded/SizeChanged subscriptions, so it cannot be represented by
    // static modifiers alone. Prepare runs on every render, detaches stale handlers,
    // and reapplies the correct pooled-control state before subscribing when needed.
    public static void Prepare(FrameworkElement control)
    {
        Detach(control);
        if (HasUsableLayout(control))
        {
            ApplyReadyState(control);
            return;
        }

        control.IsHitTestVisible = false;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(
            control,
            Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        control.Loaded += OnLoaded;
        control.SizeChanged += OnSizeChanged;
    }

    public static void Detach(FrameworkElement control)
    {
        control.Loaded -= OnLoaded;
        control.SizeChanged -= OnSizeChanged;
    }

    private static void OnLoaded(object sender, RoutedEventArgs args) =>
        TryEnableHitTesting(sender);

    private static void OnSizeChanged(object sender, SizeChangedEventArgs args) =>
        TryEnableHitTesting(sender);

    private static void TryEnableHitTesting(object sender)
    {
        if (sender is not FrameworkElement control || !HasUsableLayout(control))
            return;

        ApplyReadyState(control);
    }

    private static void ApplyReadyState(FrameworkElement control)
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(
            control,
            Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Control);
        control.IsHitTestVisible = true;
        var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer
            .FromElement(control)
            ?? Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer
                .CreatePeerForElement(control);
        peer?.RaisePropertyChangedEvent(
            Microsoft.UI.Xaml.Automation.AutomationElementIdentifiers.IsOffscreenProperty,
            true,
            false);
        Detach(control);
    }

    private static bool HasUsableLayout(FrameworkElement control) =>
        control.IsLoaded
        && control.Visibility == Visibility.Visible
        && control.ActualWidth > 0
        && control.ActualHeight > 0;
}
