using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OpenClawTray.Helpers;
using OpenClawTray.Services;
using Windows.Foundation;
using Windows.System;

namespace OpenClawTray.Chat;

/// <summary>
/// Binds chat actions to Reactor's actual inline hyperlinks, not replacement controls.
/// Pass to MessageBlocks so wrapping, selection and keyboard focus remain native.
/// </summary>
internal sealed class ChatMarkdownLinkActions
{
    private readonly Func<string, bool>? _tryCopy;
    private readonly Func<Uri, Task<bool>> _launchExternal;
    private readonly Func<Uri, bool>? _openInline;
    private readonly Func<bool>? _openExternallyByDefault;
    private readonly Func<Uri, CancellationToken, Task<ChatMarkdownPreviewResult?>>? _loadLinkPreview;
    private readonly Func<Uri, bool>? _canLoadLinkPreview;
    private readonly ChatMarkdownLinkActionCallbacks? _previewCallbacks;

    internal ChatMarkdownLinkActions(
        Func<string, bool>? tryCopy,
        Func<Uri, Task<bool>> launchExternal,
        Func<Uri, bool>? openInline = null,
        Func<bool>? openExternallyByDefault = null,
        Func<Uri, CancellationToken, Task<ChatMarkdownPreviewResult?>>? loadLinkPreview = null,
        Func<Uri, bool>? canLoadLinkPreview = null,
        ChatMarkdownLinkActionCallbacks? previewCallbacks = null)
    {
        if (loadLinkPreview is not null)
        {
            ArgumentNullException.ThrowIfNull(canLoadLinkPreview);
            ArgumentNullException.ThrowIfNull(previewCallbacks);
        }

        _tryCopy = tryCopy;
        _launchExternal = launchExternal;
        _openInline = openInline;
        _openExternallyByDefault = openExternallyByDefault;
        _loadLinkPreview = loadLinkPreview;
        _canLoadLinkPreview = canLoadLinkPreview;
        _previewCallbacks = previewCallbacks;
    }

    private sealed record Binding(Uri Target, ChatMarkdownLinkActions Actions, RichTextBlock Owner);
    private sealed class PreviewState
    {
        internal FrameworkElement? Scope;
        internal Uri? Target;
        internal ChatMarkdownLinkActions? Actions;
        internal RichTextBlock? Owner;
        internal Point Position;
        internal long Generation;
        internal Microsoft.UI.Dispatching.DispatcherQueueTimer? OpenTimer;
        internal Microsoft.UI.Dispatching.DispatcherQueueTimer? CloseTimer;
        internal CancellationTokenSource? Request;
        internal Flyout? Flyout;
        internal ChatMarkdownLinkActionCallbacks? PreviewCallbacks;
        internal Action? PreviewSourceChangedHandler;
        internal long PreviewSourceGeneration;
        internal bool PointerInsideFlyout;
        internal ChatMarkdownPreviewRetryGuard RetryGuard { get; } = new();
        internal bool PreserveRetryGuardOnClose;
    }

    // A ConditionalWeakTable keyed by a projected WinUI object loses entries when the GC collects
    // the projection wrapper, and the next event then arrives on a new wrapper with no state.
    // Store state on the native element so every wrapper for the same object finds it.
    private sealed class NativeSlot<T> where T : class
    {
        private readonly DependencyProperty _property;

        internal NativeSlot(string name) => _property = DependencyProperty.RegisterAttached(
            name, typeof(object), typeof(ChatMarkdownLinkActions), new PropertyMetadata(null));

        internal bool TryGetValue(DependencyObject owner, [NotNullWhen(true)] out T? value) =>
            (value = owner.GetValue(_property) as T) is not null;

        internal T GetValue(DependencyObject owner, Func<T> create)
        {
            if (TryGetValue(owner, out var value)) return value;
            value = create();
            owner.SetValue(_property, value);
            return value;
        }

        internal void AddOrUpdate(DependencyObject owner, T value) => owner.SetValue(_property, value);

        internal bool Remove(DependencyObject owner)
        {
            if (!TryGetValue(owner, out _)) return false;
            owner.ClearValue(_property);
            return true;
        }
    }

    private static readonly NativeSlot<Binding> Bindings = new("ChatLinkBinding");
    private static readonly NativeSlot<PreviewState> PreviewStates = new("ChatLinkPreviewState");

    // The rich-text setter runs after Reactor reconciles the inlines. Bind here, not in
    // the deferred typography pass: a streamed replacement can already accept input.
    internal void Bind(RichTextBlock owner)
    {
        foreach (var paragraph in owner.Blocks.OfType<Paragraph>())
            foreach (var link in paragraph.Inlines.OfType<Hyperlink>())
                Bind(link, owner);
    }

    private void Bind(Hyperlink link, RichTextBlock owner)
    {
        if (link.NavigateUri is { IsAbsoluteUri: true, Scheme: "http" or "https" } uri)
        {
            // Click and NavigateUri must never both launch the same URL.
            link.NavigateUri = null;
            link.Click -= OnClick;
            link.Click += OnClick;
            Bindings.AddOrUpdate(link, new(uri, this, owner));
        }
        else if (link.NavigateUri is not null && Bindings.Remove(link))
            link.Click -= OnClick;
        else if (Bindings.TryGetValue(link, out var binding) && binding.Actions != this)
        {
            Bindings.AddOrUpdate(link, binding with { Actions = this });
        }
    }

    internal static void Attach(FrameworkElement scope)
    {
        scope.RightTapped += OnRightTapped;
        scope.ContextRequested += OnContextRequested;
        scope.PreviewKeyDown += OnPreviewKeyDown;
        scope.PointerPressed += OnPointerPressed;
        scope.PointerMoved += OnPointerMoved;
        scope.PointerExited += OnPointerExited;
    }

    internal static void Detach(FrameworkElement scope)
    {
        scope.RightTapped -= OnRightTapped;
        scope.ContextRequested -= OnContextRequested;
        scope.PreviewKeyDown -= OnPreviewKeyDown;
        scope.PointerPressed -= OnPointerPressed;
        scope.PointerMoved -= OnPointerMoved;
        scope.PointerExited -= OnPointerExited;
        CancelPreview(scope);
    }

    private static async void OnClick(Hyperlink link, HyperlinkClickEventArgs args)
    {
        if (link.NavigateUri is null && Bindings.TryGetValue(link, out var binding))
        {
            if (binding.Actions.ShouldOpenExternally())
                await binding.Actions.OpenExternallyAsync(binding.Owner, binding.Target);
            else if (!binding.Actions.TryOpenInline(binding.Target))
                await binding.Actions.OpenExternallyAsync(binding.Owner, binding.Target);
        }
    }

    private static void OnRightTapped(object sender, RightTappedRoutedEventArgs args)
    {
        if (args.OriginalSource is RichTextBlock owner && owner.SelectedText.Length == 0)
        {
            var point = args.GetPosition(owner);
            args.Handled = ShowMenuAt(owner, point);
        }
    }

    private static void OnContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.TryGetPosition(sender, out _))
        {
            if (args.OriginalSource is RichTextBlock owner && owner.SelectedText.Length == 0 &&
                args.TryGetPosition(owner, out var point))
                args.Handled = ShowMenuAt(owner, point);
        }
        else
            args.Handled = ShowFocusedMenu(sender);
    }

    private static void OnPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.F10 && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down))
            args.Handled = ShowFocusedMenu((UIElement)sender);
    }

    private static bool ShowFocusedMenu(UIElement scope)
    {
        if (FocusManager.GetFocusedElement(scope.XamlRoot) is not Hyperlink link ||
            !Bindings.TryGetValue(link, out var binding)) return false;
        var rect = link.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        return ShowMenu(binding.Owner, link, new Point(rect.X, rect.Bottom));
    }

    private static async void OnPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (args.OriginalSource is not RichTextBlock owner) return;
        var pointer = args.GetCurrentPoint(owner);
        if (pointer.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.MiddleButtonPressed &&
            LinkAt(owner, pointer.Position) is { } link && Bindings.TryGetValue(link, out var binding))
        {
            args.Handled = true;
            await binding.Actions.OpenExternallyAsync(owner, binding.Target);
        }
    }

    private static void OnPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (sender is not FrameworkElement scope)
            return;
        if (args.OriginalSource is not RichTextBlock owner)
        {
            EndPreviewForPointer(scope);
            return;
        }

        var position = args.GetCurrentPoint(owner).Position;
        if (LinkAt(owner, position) is not { } link ||
            !Bindings.TryGetValue(link, out var binding) ||
            binding.Actions._loadLinkPreview is null ||
            binding.Actions._previewCallbacks is not { } previewCallbacks ||
            binding.Actions._canLoadLinkPreview?.Invoke(binding.Target) == false)
        {
            EndPreviewForPointer(scope);
            return;
        }

        var state = PreviewStates.GetValue(scope, static () => new PreviewState());
        if (state.RetryGuard.ShouldSuppress(
                binding.Target, owner, previewCallbacks, previewCallbacks.PreviewSourceGeneration))
        {
            state.Position = position;
            return;
        }
        state.RetryGuard.Clear();
        if (state.Target == binding.Target && ReferenceEquals(state.Owner, owner))
        {
            state.Position = position;
            state.CloseTimer?.Stop();
            state.CloseTimer = null;
            return;
        }

        ClearPreview(state);
        state.Scope = scope;
        state.Target = binding.Target;
        state.Actions = binding.Actions;
        state.Owner = owner;
        state.Position = position;
        state.PreviewCallbacks = previewCallbacks;
        if (state.PreviewCallbacks is { } callbacks)
        {
            state.PreviewSourceGeneration = callbacks.PreviewSourceGeneration;
            state.PreviewSourceChangedHandler = () => ClearPreview(state);
            callbacks.PreviewSourceChanged += state.PreviewSourceChangedHandler;
        }
        var generation = state.Generation;
        var timer = owner.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(250);
        state.OpenTimer = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            state.OpenTimer = null;
            if (state.Generation == generation && IsPreviewSourceCurrent(state))
                OpenPreview(state, generation);
            else
                ClearPreview(state);
        };
        timer.Start();
    }

    private static void OnPointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is FrameworkElement scope)
            EndPreviewForPointer(scope);
    }

    private static void EndPreviewForPointer(FrameworkElement scope)
    {
        if (!PreviewStates.TryGetValue(scope, out var state))
            return;

        switch (ChatMarkdownPreviewExitPolicy.GetAction(state.PointerInsideFlyout, state.Flyout is not null))
        {
            case ChatMarkdownPreviewExitAction.None:
                return;
            case ChatMarkdownPreviewExitAction.Clear:
                ClearPreview(state);
                return;
            case ChatMarkdownPreviewExitAction.ScheduleClose:
                state.OpenTimer?.Stop();
                state.OpenTimer = null;
                SchedulePreviewClose(state);
                return;
        }
    }

    private static void OpenPreview(PreviewState state, long generation)
    {
        if (state.Owner is not { } owner ||
            state.Target is not { } target ||
            state.Actions?._loadLinkPreview is not { } loadPreview)
            return;
        if (!IsPreviewSourceCurrent(state) || state.Actions._canLoadLinkPreview?.Invoke(target) == false)
        {
            ClearPreview(state);
            return;
        }

        var cancellation = new CancellationTokenSource();
        state.Request = cancellation;
        var flyout = new Flyout
        {
            Content = BuildPreviewContent(
                ChatMarkdownPresentation.Localized("Chat_LinkReader_Loading", "Loading link preview"),
                null,
                state),
        };
        state.Flyout = flyout;
        flyout.Closed += (_, _) => OnPreviewFlyoutClosed(state, flyout);
        flyout.ShowAt(owner, new FlyoutShowOptions
        {
            Position = state.Position,
            ShowMode = FlyoutShowMode.Transient,
        });
        _ = LoadPreviewAsync();

        async Task LoadPreviewAsync()
        {
            try
            {
                var preview = await loadPreview(target, cancellation.Token).ConfigureAwait(false);
                owner.DispatcherQueue.TryEnqueue(() =>
                {
                    if (state.Generation != generation ||
                        !IsPreviewSourceCurrent(state) ||
                        !ReferenceEquals(state.Request, cancellation) ||
                        cancellation.IsCancellationRequested ||
                        !ReferenceEquals(state.Flyout, flyout))
                        return;
                    if (preview is { } previewResult && !previewResult.IsCurrent())
                    {
                        ClearPreview(state);
                        return;
                    }
                    if (state.Actions?._canLoadLinkPreview?.Invoke(target) != true)
                    {
                        ClearPreview(state);
                        return;
                    }
                    if (preview is not { } currentPreview ||
                        string.IsNullOrWhiteSpace(currentPreview.Title) &&
                        string.IsNullOrWhiteSpace(currentPreview.Description))
                    {
                        SuppressRetryAndHide(state, target, owner, flyout);
                        return;
                    }
                    flyout.Content = BuildPreviewContent(
                        currentPreview.Title, currentPreview.Description, state);
                });
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Logger.Warn($"Chat link preview failed ({ex.GetType().Name}).");
                owner.DispatcherQueue.TryEnqueue(() =>
                {
                    if (state.Generation == generation && IsPreviewSourceCurrent(state) &&
                        ReferenceEquals(state.Flyout, flyout))
                        SuppressRetryAndHide(state, target, owner, flyout);
                });
            }
        }
    }

    private static FrameworkElement BuildPreviewContent(string? title, string? description, PreviewState state)
    {
        var stack = new StackPanel { Spacing = 8, MaxWidth = 360 };
        if (!string.IsNullOrWhiteSpace(title))
        {
            stack.Children.Add(new TextBlock
            {
                Text = title,
                Style = Application.Current.Resources["BodyStrongTextBlockStyle"] as Style,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            });
        }
        var isDark = state.Owner?.ActualTheme == ElementTheme.Dark;
        if (!string.IsNullOrWhiteSpace(description))
        {
            stack.Children.Add(new TextBlock
            {
                Text = description,
                Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
                Foreground = ThemeRef.Resolve("TextFillColorSecondaryBrush", isDark) as Brush,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            });
        }
        var card = new Border
        {
            Padding = new Thickness(12),
            MaxWidth = 384,
            Background = ThemeRef.Resolve("CardBackgroundFillColorDefaultBrush", isDark) as Brush,
            BorderBrush = ThemeRef.Resolve("CardStrokeColorDefaultBrush", isDark) as Brush,
            BorderThickness = new Thickness(1),
            Child = stack,
        };
        card.PointerEntered += (_, _) =>
        {
            state.PointerInsideFlyout = true;
            state.CloseTimer?.Stop();
            state.CloseTimer = null;
        };
        card.PointerExited += (_, _) =>
        {
            state.PointerInsideFlyout = false;
            SchedulePreviewClose(state);
        };
        return card;
    }

    private static void SchedulePreviewClose(PreviewState state)
    {
        state.CloseTimer?.Stop();
        var timer = state.Owner?.DispatcherQueue.CreateTimer();
        if (timer is null)
        {
            if (state.Scope is { } scope)
                CancelPreview(scope);
            return;
        }
        timer.Interval = TimeSpan.FromMilliseconds(250);
        state.CloseTimer = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!state.PointerInsideFlyout && state.Scope is { } scope)
                CancelPreview(scope);
        };
        timer.Start();
    }

    private static void CancelPreview(FrameworkElement scope)
    {
        if (PreviewStates.TryGetValue(scope, out var state))
            ClearPreview(state);
    }

    private static bool IsPreviewSourceCurrent(PreviewState state) =>
        state.PreviewCallbacks is { } callbacks &&
        callbacks.PreviewSourceGeneration == state.PreviewSourceGeneration;

    private static void OnPreviewFlyoutClosed(PreviewState state, Flyout flyout)
    {
        if (ReferenceEquals(state.Flyout, flyout))
            ResetPreviewState(
                state,
                flyoutToClose: null,
                preserveRetryGuard: state.PreserveRetryGuardOnClose);
    }

    private static void ClearPreview(PreviewState state) =>
        ResetPreviewState(state, state.Flyout);

    private static void SuppressRetryAndHide(
        PreviewState state, Uri target, RichTextBlock owner, Flyout flyout)
    {
        if (state.PreviewCallbacks is { } callbacks)
            state.RetryGuard.Suppress(target, owner, callbacks, state.PreviewSourceGeneration);
        state.PreserveRetryGuardOnClose = true;
        flyout.Hide();
    }

    private static void ResetPreviewState(
        PreviewState state,
        Flyout? flyoutToClose,
        bool preserveRetryGuard = false)
    {
        if (state.PreviewCallbacks is { } callbacks &&
            state.PreviewSourceChangedHandler is { } sourceChangedHandler)
        {
            callbacks.PreviewSourceChanged -= sourceChangedHandler;
        }
        state.Generation++;
        state.OpenTimer?.Stop();
        state.OpenTimer = null;
        state.CloseTimer?.Stop();
        state.CloseTimer = null;
        var request = state.Request;
        state.Request = null;
        state.Flyout = null;
        state.Target = null;
        state.Actions = null;
        state.PreviewCallbacks = null;
        state.PreviewSourceChangedHandler = null;
        state.PreviewSourceGeneration = 0;
        state.Owner = null;
        state.Scope = null;
        state.PointerInsideFlyout = false;
        state.PreserveRetryGuardOnClose = false;
        if (!preserveRetryGuard)
            state.RetryGuard.Clear();
        if (request is not null)
        {
            try { request.Cancel(); }
            catch (ObjectDisposedException) { }
            request.Dispose();
        }
        flyoutToClose?.Hide();
    }

    private static Hyperlink? LinkAt(RichTextBlock owner, Point point)
    {
        var position = owner.GetPositionFromPoint(point);
        if (position is null) return null;
        // GetPositionFromPoint snaps to the nearest caret, even in empty space after a line.
        // Accept only a glyph beside that caret, within the hyperlink's own content range.
        foreach (var paragraph in owner.Blocks.OfType<Paragraph>())
        {
            foreach (var link in paragraph.Inlines.OfType<Hyperlink>())
            {
                if (position.Offset < link.ContentStart.Offset || position.Offset > link.ContentEnd.Offset) continue;
                var caret = position.GetCharacterRect(LogicalDirection.Forward);
                if (HitsAdjacentGlyph(-1) || HitsAdjacentGlyph(1)) return link;

                bool HitsAdjacentGlyph(int delta)
                {
                    var offset = position.Offset + delta;
                    if (offset < link.ContentStart.Offset || offset > link.ContentEnd.Offset) return false;
                    var neighbor = position.GetPositionAtOffset(delta, LogicalDirection.Forward);
                    if (neighbor is null) return false;
                    var other = neighbor.GetCharacterRect(LogicalDirection.Forward);
                    return point.Y >= Math.Max(caret.Top, other.Top) && point.Y <= Math.Min(caret.Bottom, other.Bottom) &&
                        point.X >= Math.Min(caret.Left, other.Left) && point.X <= Math.Max(caret.Right, other.Right);
                }
            }
        }
        return null;
    }

    internal static bool ShowMenuAt(RichTextBlock owner, Point point) => ShowMenu(owner, LinkAt(owner, point), point);

    private static bool ShowMenu(RichTextBlock owner, Hyperlink? link, Point point)
    {
        if (link is null || !Bindings.TryGetValue(link, out var binding)) return false;
        var menu = new MenuFlyout();
        var inline = new MenuFlyoutItem
        {
            Text = ChatMarkdownPresentation.Localized("Chat_Link_OpenSidePanel", "Open in side panel"),
        };
        inline.Click += async (_, _) =>
        {
            if (!binding.Actions.TryOpenInline(binding.Target))
                await binding.Actions.OpenExternallyAsync(owner, binding.Target);
        };
        var open = new MenuFlyoutItem { Text = ChatMarkdownPresentation.Localized("Chat_Link_OpenExternal", "Open in default browser") };
        open.Click += async (_, _) => await binding.Actions.OpenExternallyAsync(owner, binding.Target);
        var copy = new MenuFlyoutItem { Text = ChatMarkdownPresentation.Localized("Chat_Link_Copy", "Copy link") };
        copy.Click += (_, _) =>
        {
            var url = binding.Target.AbsoluteUri;
            var copied = binding.Actions.Copy(url);
            ShowFeedback(owner, copied ? ChatMarkdownPresentation.Localized("Chat_Copy_Copied", "Copied")
                : ChatMarkdownPresentation.Localized("Chat_Copy_Failed", "Copy failed"));
        };
        menu.Items.Add(inline);
        menu.Items.Add(open);
        menu.Items.Add(copy);
        menu.ShowAt(owner, point);
        return true;
    }

    private bool Copy(string url) => _tryCopy?.Invoke(url) ?? ClipboardHelper.TryCopyText(url, flush: true);

    private bool ShouldOpenExternally()
    {
        return _openExternallyByDefault?.Invoke() == true ||
            IsDown(VirtualKey.Control) || IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Menu);

        bool IsDown(VirtualKey key) =>
            Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);
    }

    private bool TryOpenInline(Uri target) => _openInline?.Invoke(target) == true;

    private async Task OpenExternallyAsync(RichTextBlock owner, Uri target)
    {
        if (!ChatBrowserNavigationPolicy.IsAllowed(target))
            return;

        try
        {
            if (await _launchExternal(target)) return;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            Logger.Warn($"Chat link launch failed (0x{ex.HResult:X8}).");
        }
        ShowFeedback(owner, ChatMarkdownPresentation.Localized("WorkspaceShell_LinkFailed", "Windows could not open the link."));
    }

    internal static async Task OpenDeferredExternallyAsync(Uri target)
    {
        if (!ChatBrowserNavigationPolicy.IsAllowed(target))
            return;

        try
        {
            if (await Launcher.LaunchUriAsync(target))
                return;
            Logger.Warn("Deferred chat link launch was not accepted by Windows.");
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            Logger.Warn($"Deferred chat link launch failed (0x{ex.HResult:X8}).");
        }
    }

    private static void ShowFeedback(FrameworkElement owner, string message)
    {
        if (!owner.IsLoaded) return;
        var text = new TextBlock { Text = message };
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        var flyout = new Flyout { Content = text };
        var timer = owner.DispatcherQueue.CreateTimer();
        timer.Interval = ChatCopyButton.DefaultResetAfter;
        timer.IsRepeating = false;
        timer.Tick += (_, _) => flyout.Hide();
        flyout.Closed += (_, _) => timer.Stop();
        flyout.ShowAt(owner, new FlyoutShowOptions { ShowMode = FlyoutShowMode.Transient });
        timer.Start();
    }
}
