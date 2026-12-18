using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Win32;
using OpenClaw.SetupEngine.UI.Controls;
using OpenClaw.Shared.Themes;
using OpenClawTray.Helpers;
using OpenClawTray.Presentation;
using OpenClawTray.Services;
using OpenClawTray.Theming;
using Windows.Graphics;
using Windows.System;
using Windows.UI.ViewManagement;
using WinUIEx;
using static Microsoft.UI.Reactor.Factories;

namespace OpenClawTray.Windows;

public sealed class DesktopCompanionWindow : WindowEx, IDesktopCompanionView
{
    private readonly Action _openNotifications;
    private readonly Action _openChat;
    private readonly Action _openSettings;
    private int _scalePercent = OpenClaw.Shared.DesktopCompanionScale.DefaultPercent;
    private readonly DispatcherTimer _bubbleTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DesktopCompanionPresentation _presentation = new();
    private readonly ReactorHostControl _host = new();
    private readonly ReactorHostControl _bubbleHost = new();
    // A windowed popup is the only XAML surface that can own a system backdrop, so the
    // bubble gets real acrylic while the overlay window itself stays transparent. The Mica
    // checkbox removes it (see ApplyBubbleSurface); the same instance is restored after.
    private readonly PopoverAcrylicBackdrop _bubbleAcrylic = new();
    private readonly Popup _bubblePopup = new() { ShouldConstrainToRootBounds = false };
    private readonly DesktopCompanionChatHost _chat;
    private readonly IntPtr _hwnd;
    private readonly WinUIEx.Messaging.WindowMessageMonitor _frameMonitor;
    private FrameworkElement? _bubble;
    internal FrameworkElement BubbleHostForTests => _bubbleHost;
    private Button? _mascotTarget;
    private XamlRoot? _xamlRoot;
    private PointInt32? _dragStart;
    private PointInt32 _windowStart;
    private string? _notificationGatewayId;
    private (int Width, int Height, double Dpi, double MascotSize, bool Modal)? _regionLayout;
    private bool _closed, _positioning, _dragged, _bubbleHovered, _closeRequested, _nudge, _applyingTheme;
    private bool _shown, _hidden = true;
    private const int VisibilityTransitionMilliseconds = 180;
    private readonly TranslateTransform _visibilityTransform = new();
    private readonly UISettings _uiSettings = new();
    private Storyboard? _visibilityTransition;

    public event EventHandler? HideRequested;

    internal DesktopCompanionWindow(Action openNotifications, Action openChat, Action openSettings)
    {
        _openNotifications = openNotifications;
        _openChat = openChat;
        _openSettings = openSettings;
        _chat = new DesktopCompanionChatHost(this, _presentation);
        Title = LocalizationHelper.GetString("DesktopCompanion_Name");
        SystemBackdrop = new TransparentTintBackdrop();
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsAlwaysOnTop = true;
        presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _frameMonitor = DesktopCompanionNative.CreateFrameMonitor(_hwnd);
        _bubbleTimer.Tick += OnBubbleTimeout;
        _host.Loaded += OnLoaded;
        _host.KeyDown += OnKeyDown;
        _host.RenderTransform = _visibilityTransform;
        _uiSettings.AnimationsEnabledChanged += OnAnimationsEnabledChanged;
        _bubbleHost.KeyDown += OnBubbleKeyDown;
        _bubbleHost.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnBubblePressed), true);
        _bubbleHost.SizeChanged += OnBubbleSizeChanged;
        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Activated += OnActivated;
        _host.OnRenderComplete = (_, _, _) =>
        {
            if (_closed) return;
            _host.UpdateLayout();
            UpdateRegion();
        };
        XamlInterop.Register(_host.Reconciler);
        XamlInterop.Register(_bubbleHost.Reconciler);
        var props = new DesktopCompanionSurfaceProps(_presentation, OnMascotMounted);
        _host.Mount(_ => Component<DesktopCompanionSurface, DesktopCompanionSurfaceProps>(props));
        var bubbleProps = new DesktopCompanionBubbleProps(
            _presentation, DismissBubble, OnOpenNotifications, OnReply, _chat.Content, OnBubbleMounted);
        _bubbleHost.Mount(_ => Component<DesktopCompanionBubble, DesktopCompanionBubbleProps>(bubbleProps));
        _bubblePopup.Child = _bubbleHost;
        _bubblePopup.SystemBackdrop = _bubbleAcrylic;
        _presentation.Changed += OnPresentationChanged;
        ApplyBubbleSurface();
        Content = _host;
        DesktopCompanionNative.ConfigureOverlay(_hwnd);
        Closed += OnClosed;
        _bubbleHost.ActualThemeChanged += OnBubbleThemeChanged;
        BackdropPolicy.Configured += OnAppearanceConfigured;
    }

    void IDesktopCompanionView.Show()
    {
        if (_closed || !_hidden) return;
        var wasVisible = AppWindow.IsVisible;
        _hidden = false;
        PositionInWorkArea(initial: !_shown);
        UpdateRegion();
        if (!wasVisible) _visibilityTransform.Y = _presentation.MascotSize;
        AppWindow.Show(activateWindow: false);
        _shown = true;
        AnimateVisibility();
    }

    void IDesktopCompanionView.Hide()
    {
        if (_closed || _hidden) return;
        _hidden = true;
        _bubbleTimer.Stop();
        _bubbleHovered = false;
        _chat.Hide();
        _presentation.ShowChat(false);
        _bubblePopup.IsOpen = false;
        AnimateVisibility();
    }

    private void AnimateVisibility()
    {
        var from = _visibilityTransform.Y;
        _visibilityTransition?.Stop();
        _visibilityTransition = null;
        _host.IsHitTestVisible = !_hidden;
        if (!_uiSettings.AnimationsEnabled)
        {
            CompleteVisibility();
            return;
        }
        if (!_host.IsLoaded)
        {
            if (_hidden) CompleteVisibility();
            return;
        }

        var animation = new DoubleAnimation
        {
            From = from,
            To = _hidden ? _presentation.MascotSize : 0,
            Duration = TimeSpan.FromMilliseconds(VisibilityTransitionMilliseconds),
            EasingFunction = new CubicEase { EasingMode = _hidden ? EasingMode.EaseIn : EasingMode.EaseOut },
        };
        Storyboard.SetTarget(animation, _visibilityTransform);
        Storyboard.SetTargetProperty(animation, nameof(TranslateTransform.Y));
        var transition = new Storyboard();
        transition.Children.Add(animation);
        transition.Completed += (_, _) =>
        {
            // A restore can reverse a pending exit. Only the current transition may hide the HWND.
            if (!ReferenceEquals(_visibilityTransition, transition) || _closed) return;
            _visibilityTransition = null;
            transition.Stop();
            CompleteVisibility();
        };
        _visibilityTransition = transition;
        transition.Begin();
    }

    private void CompleteVisibility()
    {
        _visibilityTransform.Y = _hidden ? _presentation.MascotSize : 0;
        if (_hidden) AppWindow.Hide();
    }

    private void OnAnimationsEnabledChanged(UISettings sender, object args)
    {
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || _uiSettings.AnimationsEnabled) return;
            _visibilityTransition?.Stop();
            _visibilityTransition = null;
            CompleteVisibility();
        }))
            Logger.Warn("Desktop lobster could not refresh its animation preference.");
    }

    public void ApplyTheme(string theme, bool refreshThemeResources = false)
    {
        ThemeHelper.ApplyTheme(this, theme, refreshThemeResources);
        // The bubble lives in a windowed popup outside the window content, so it takes the theme and font itself.
        var requested = ThemeHelper.GetRequestedTheme(theme);
        _applyingTheme = true;
        try
        {
            if (refreshThemeResources)
                _bubbleHost.RequestedTheme = _bubbleHost.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
            _bubbleHost.RequestedTheme = requested;
        }
        finally { _applyingTheme = false; }
        ThemeHelper.ApplyWindowFont(_bubbleHost);
        ApplyBubbleSurface();
    }

    /// <summary>
    /// Gives the bubble the Companion appearance: its acrylic follows the Mica checkbox, a Gateway theme paints the
    /// dashboard's popover colors, and High Contrast and the Windows look keep Fluent's acrylic resources.
    /// </summary>
    private void ApplyBubbleSurface()
    {
        if (_closed) return;
        var theme = _bubbleHost.ActualTheme;
        var mode = theme == ElementTheme.Light ? ThemeColorMode.Light : ThemeColorMode.Dark;
        var highContrast = new AccessibilitySettings().HighContrast;
        var surface = PopoverSurfacePolicy.Choose(BackdropPolicy.UseMica, BackdropPolicy.Theme,
            highContrast, DesktopAcrylicController.IsSupported(), mode);
        // The Windows look paints Fluent's fill and stroke for the bubble's own mode as plain colors, like a theme's.
        // In the running Companion, the {ThemeResource} style behind Theme.Ref kept the windowed popup's frame on the
        // app mode's fill: a dark Companion on light Windows that cleared a theme with Mica off showed a white bubble
        // under its white text.
        if (surface.Fill is null && !highContrast)
            surface = surface with
            {
                Fill = FluentColor(surface.FillResource, theme),
                Stroke = FluentColor(PopoverSurfacePolicy.StrokeResource, theme),
            };
        // The acrylic renders in the bubble's theme, not the Windows app mode the application theme follows.
        _bubbleAcrylic.Theme = theme;
        Microsoft.UI.Xaml.Media.SystemBackdrop? backdrop = surface.Acrylic ? _bubbleAcrylic : null;
        if (!ReferenceEquals(_bubblePopup.SystemBackdrop, backdrop))
            _bubblePopup.SystemBackdrop = backdrop;
        _presentation.SetBubbleSurface(surface);
    }

    // App reconfigures the backdrop policy on every appearance, theme and High Contrast change.
    private void OnAppearanceConfigured(object? sender, EventArgs args)
    {
        try { ApplyBubbleSurface(); }
        catch (Exception ex)
        {
            Logger.Warn($"Desktop lobster could not follow the appearance: {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
        }
    }

    // Light and dark palettes differ; a System app theme can flip without an appearance change.
    private void OnBubbleThemeChanged(FrameworkElement sender, object args)
    {
        if (!_applyingTheme) ApplyBubbleSurface();
    }

    // Color tokens, not their brushes: a brush in WinUI's dictionary for the mode the app isn't running in can be bound
    // to the app mode's colors until that mode renders.
    private static ThemeColor FluentColor(string brushKey, ElementTheme theme)
    {
        var color = OpenClawTray.FunctionalUI.Core.Theme.ResolveColor(brushKey[..^"Brush".Length], theme);
        return new ThemeColor(color.A, color.R, color.G, color.B);
    }

    public void ApplyScale(int percent)
    {
        if (_closed) return;
        var normalized = OpenClaw.Shared.DesktopCompanionScale.Normalize(percent);
        if (_scalePercent == normalized) return;
        _scalePercent = normalized;
        PositionInWorkArea();
    }

    void IDesktopCompanionView.Close()
    {
        _closeRequested = true;
        if (!_closed) Close();
    }

    // A user close (Alt+F4) dismisses the bubble. Hiding the lobster is the Settings toggle's job.
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeRequested || _closed) return;
        args.Cancel = true;
        DismissBubble();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange) UpdateRegion();
        if (args.DidPositionChange || args.DidSizeChange) RefreshBubblePlacement();
    }

    public void Present(AppNotification? notification)
    {
        if (_closed) return;
        if (_presentation.IsChatOpen)
        {
            if (notification is null ||
                AppNotificationActionRoutes.TryGetChatSessionKey(notification.ActionRoute, out _)) return;
            _chat.Hide();
            _bubbleHovered = false;
        }
        _bubbleTimer.Stop();
        if (notification is null) _bubbleHovered = false;
        _notificationGatewayId = (Application.Current as App)?.Registry?.GetActive()?.Id;
        _presentation.Present(notification);
        PositionInWorkArea();
        if (notification is not null && !_bubbleHovered)
            _bubbleTimer.Start();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_closed || _xamlRoot is not null) return;
        _xamlRoot = _host.XamlRoot;
        _bubblePopup.XamlRoot = _xamlRoot;
        _xamlRoot.Changed += OnXamlRootChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        PositionInWorkArea();
        if (!_hidden) AnimateVisibility();
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => PositionInWorkArea();
    private void OnDisplaySettingsChanged(object? sender, EventArgs args) => Reposition();
    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs args) => Reposition();
    private void Reposition()
    {
        if (!DispatcherQueue.TryEnqueue(() => { if (!_closed) PositionInWorkArea(); }))
            Logger.Warn("Desktop lobster could not refresh its display placement.");
    }

    private void PositionInWorkArea(bool initial = false)
    {
        if (_closed || _positioning) return;
        _positioning = true;
        try
        {
            var scale = DesktopCompanionNative.GetDpiForWindow(_hwnd) / 96d;
            var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var mascotSize = Math.Min(DesktopCompanionPresentation.DefaultMascotSize * _scalePercent / 100,
                Math.Min(work.Width, work.Height) / scale);
            _presentation.SetMascotSize(mascotSize);
            var width = Math.Min(work.Width, (int)Math.Ceiling(Math.Max(_presentation.IsChatOpen ? 440 : 360, mascotSize) * scale));
            var height = Math.Min(work.Height, (int)Math.Ceiling(((_presentation.IsChatOpen ? 640 : 420) +
                mascotSize - DesktopCompanionPresentation.DefaultMascotSize) * scale));
            _chat.Content.MaxHeight = Math.Max(0, height / scale - mascotSize - 84);
            var pos = AppWindow.Position;
            var bounds = DesktopCompanionBounds.Clamp(
                initial ? work.X + work.Width - width - 16 : pos.X + AppWindow.Size.Width - width,
                initial ? work.Y + work.Height - height - 8 : pos.Y + AppWindow.Size.Height - height,
                width, height, new(work.X, work.Y, work.Width, work.Height));
            if (pos.X != bounds.X || pos.Y != bounds.Y ||
                AppWindow.Size.Width != width || AppWindow.Size.Height != height)
                AppWindow.MoveAndResize(new(bounds.X, bounds.Y, width, height));
            UpdateRegion();
        }
        finally { _positioning = false; }
    }

    private void UpdateRegion()
    {
        if (_closed) return;
        var scale = _host.XamlRoot?.RasterizationScale ?? DesktopCompanionNative.GetDpiForWindow(_hwnd) / 96d;
        var layout = (Width: AppWindow.Size.Width, Height: AppWindow.Size.Height, Dpi: scale,
            MascotSize: _presentation.MascotSize, Modal: _presentation.IsModal);
        if (_regionLayout == layout) return;
        DesktopCompanionNative.SetRegion(_hwnd, layout.Width, layout.Height, layout.Dpi, layout.MascotSize,
            modal: layout.Modal);
        _regionLayout = layout;
    }

    private void OnPresentationChanged(object? sender, EventArgs args)
    {
        UpdateRegion();
        UpdateBubblePopup();
    }

    /// <summary>
    /// Anchors the popup bubble above the mascot, right-aligned to the overlay window. Geometry
    /// comes from the native window size, because XAML layout lags a MoveAndResize.
    /// </summary>
    private void UpdateBubblePopup()
    {
        if (_closed || _xamlRoot is null) return;
        var visible = !_hidden && (_presentation.IsChatOpen || _presentation.Notification is not null) && !_presentation.IsModal;
        if (!visible)
        {
            _bubblePopup.IsOpen = false;
            return;
        }
        var scale = _xamlRoot.RasterizationScale;
        var width = AppWindow.Size.Width / scale;
        var height = AppWindow.Size.Height / scale;
        var bottom = height - (_presentation.MascotSize - DesktopCompanionPresentation.BubbleOverlap) - 4;
        _bubbleHost.Width = Math.Max(0, width - 8);
        _bubbleHost.MaxHeight = Math.Max(0, bottom - 4);
        _bubblePopup.HorizontalOffset = 4;
        _bubblePopup.VerticalOffset = Math.Max(0, bottom - _bubbleHost.ActualHeight);
        _bubblePopup.IsOpen = true;
    }

    // A windowed popup keeps its screen position until an offset changes, so a drag or a
    // monitor change must nudge one to re-anchor it to the moved owner.
    private void RefreshBubblePlacement()
    {
        if (_closed || !_bubblePopup.IsOpen) return;
        UpdateBubblePopup();
        _nudge = !_nudge;
        _bubblePopup.HorizontalOffset = _nudge ? 4.01 : 4;
    }

    private void OnBubbleSizeChanged(object sender, SizeChangedEventArgs args) => UpdateBubblePopup();
    private void OnBubbleTimeout(object? sender, object args) => Present(null);
    private void OnBubbleEntered(object sender, PointerRoutedEventArgs args)
    {
        _bubbleHovered = true;
        _bubbleTimer.Stop();
    }
    private void OnBubbleExited(object sender, PointerRoutedEventArgs args)
    {
        _bubbleHovered = false;
        if (!_presentation.IsChatOpen && _presentation.Notification is not null) _bubbleTimer.Start();
    }
    private void OnOpenNotifications()
    {
        DismissBubble();
        _openNotifications();
    }

    private void DismissBubble()
    {
        _bubbleTimer.Stop();
        _chat.Hide();
        _presentation.ShowChat(false);
        PositionInWorkArea();
        _mascotTarget?.Focus(FocusState.Programmatic);
    }

    private void OnReply()
    {
        if (_notificationGatewayId != (Application.Current as App)?.Registry?.GetActive()?.Id)
        {
            DismissBubble();
            (Application.Current as App)?.ShowHub("connection");
            return;
        }
        if (AppNotificationActionRoutes.TryGetChatSessionKey(_presentation.Notification?.ActionRoute, out var key))
            OpenQuickChat(key);
    }

    private void OpenQuickChat(string? sessionKey = null)
    {
        if (_closed) return;
        _bubbleTimer.Stop();
        _presentation.ShowChat(true);
        PositionInWorkArea();
        ActivateForInput();
        _ = _chat.OpenAsync(sessionKey);
    }

    // Activating the window with its quick chat on screen returns the user to that chat; deactivation reports nothing.
    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (!_closed && args.WindowActivationState != WindowActivationState.Deactivated)
            _chat.ReportFocused();
    }

    private void ActivateForInput()
    {
        Activate();
        if (!DesktopCompanionNative.SetForegroundWindow(_hwnd))
            Logger.Warn("Windows declined the desktop lobster foreground activation request.");
    }

    private void OnBubblePressed(object sender, PointerRoutedEventArgs args)
    {
        if (!_presentation.IsChatOpen) return;
        for (var element = args.OriginalSource as DependencyObject; element is not null;
            element = VisualTreeHelper.GetParent(element))
        {
            if (element is not TextBox input) continue;
            // The windowed popup can receive pointer input while another window's
            // text editor still owns keyboard input. Activate its owner before focusing.
            ActivateForInput();
            var revision = _presentation.Revision;
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && _presentation.IsChatOpen && _presentation.Revision == revision && input.IsLoaded)
                    input.Focus(FocusState.Pointer);
            }))
                Logger.Warn("Desktop lobster could not dispatch its requested input focus.");
            return;
        }
    }

    private void OnBubbleMounted(FrameworkElement element)
    {
        _bubble = element;
        _bubble.PointerEntered += OnBubbleEntered;
        _bubble.PointerExited += OnBubbleExited;
    }

    private void OnMascotMounted(FrameworkElement element)
    {
        _mascotTarget = (Button)element;
        _mascotTarget.Click += OnMascotClick;
        // Button handles these before routed instance handlers. Observe handled events
        // while retaining its native keyboard, accessibility and pointer capture behavior.
        _mascotTarget.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnMascotPressed), true);
        _mascotTarget.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnMascotMoved), true);
        _mascotTarget.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnMascotReleased), true);
        _mascotTarget.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnMascotCaptureLost), true);
        _mascotTarget.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnMascotCaptureLost), true);
        _mascotTarget.RightTapped += OnMascotRightTapped;
    }

    private void OnMascotPressed(object sender, PointerRoutedEventArgs args)
    {
        if (!args.GetCurrentPoint(_mascotTarget).Properties.IsLeftButtonPressed) return;
        _dragStart = DesktopCompanionNative.CursorPosition();
        _windowStart = AppWindow.Position;
        _dragged = false;
        _mascotTarget?.CapturePointer(args.Pointer);
    }

    private void OnMascotMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_dragStart is not { } start) return;
        var cursor = DesktopCompanionNative.CursorPosition();
        var dx = cursor.X - start.X;
        var dy = cursor.Y - start.Y;
        if (!_dragged && Math.Abs(dx) + Math.Abs(dy) < 6) return;
        if (_mascotTarget?.Content is OnboardingMascot mascot) mascot.WakeUp();
        _dragged = true;
        AppWindow.Move(new(_windowStart.X + dx, _windowStart.Y + dy));
    }

    private void OnMascotReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_dragStart is null) return;
        _dragStart = null;
        _mascotTarget?.ReleasePointerCapture(args.Pointer);
        PositionInWorkArea();
        args.Handled = _dragged;
    }

    private void OnMascotCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        _dragStart = null;
        PositionInWorkArea();
        // Button can raise Click after releasing capture. Suppress only that gesture,
        // then allow keyboard/UI Automation invocation and subsequent ordinary clicks.
        if (!DispatcherQueue.TryEnqueue(() => { if (_dragStart is null) _dragged = false; }))
            Logger.Warn("Desktop lobster could not finish its drag gesture.");
    }

    private void OnMascotRightTapped(object sender, RightTappedRoutedEventArgs args)
    {
        ShowMenu(args.GetPosition(_mascotTarget));
        args.Handled = true;
    }

    private void OnMascotClick(object sender, RoutedEventArgs args)
    {
        if (!_dragged) OpenQuickChat();
    }

    private void ShowMenu(global::Windows.Foundation.Point? position)
    {
        if (_closed || _mascotTarget is null) return;
        var menu = new MenuFlyout();
        AddMenuItem(menu, "DesktopCompanion_Open", _openChat);
        AddMenuItem(menu, "DesktopCompanion_Notifications", _openNotifications);
        menu.Items.Add(new MenuFlyoutSeparator());
        AddMenuItem(menu, "DesktopCompanion_Settings", _openSettings);
        if (position is { } point) menu.ShowAt(_mascotTarget, point);
        else menu.ShowAt(_mascotTarget);
    }

    private static void AddMenuItem(MenuFlyout menu, string key, Action action)
    {
        var item = new MenuFlyoutItem { Text = LocalizationHelper.GetString(key) };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Application or VirtualKey.F10)
        {
            ShowMenu(null);
            args.Handled = true;
            return;
        }
        if (args.Key != VirtualKey.Escape) return;
        DismissBubble();
        args.Handled = true;
    }

    // Menu keys in the composer keep their own text-box menu; only Escape is shared.
    private void OnBubbleKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape) return;
        DismissBubble();
        args.Handled = true;
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        if (_closed) return;
        _closed = true;
        _uiSettings.AnimationsEnabledChanged -= OnAnimationsEnabledChanged;
        _visibilityTransition?.Stop();
        _visibilityTransition = null;
        AppWindow.Changed -= OnAppWindowChanged;
        AppWindow.Closing -= OnAppWindowClosing;
        Activated -= OnActivated;
        _bubbleTimer.Stop();
        _bubbleTimer.Tick -= OnBubbleTimeout;
        _frameMonitor.Dispose();
        if (_xamlRoot is { } root) root.Changed -= OnXamlRootChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _host.Loaded -= OnLoaded;
        _host.KeyDown -= OnKeyDown;
        _bubbleHost.KeyDown -= OnBubbleKeyDown;
        _bubbleHost.RemoveHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnBubblePressed));
        _bubbleHost.SizeChanged -= OnBubbleSizeChanged;
        _presentation.Changed -= OnPresentationChanged;
        _bubbleHost.ActualThemeChanged -= OnBubbleThemeChanged;
        BackdropPolicy.Configured -= OnAppearanceConfigured;
        _bubblePopup.IsOpen = false;
        _bubblePopup.Child = null;
        _host.OnRenderComplete = null;
        if (_bubble is { } bubble)
        {
            bubble.PointerEntered -= OnBubbleEntered;
            bubble.PointerExited -= OnBubbleExited;
        }
        if (_mascotTarget is { } target)
        {
            target.Click -= OnMascotClick;
            target.RemoveHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnMascotPressed));
            target.RemoveHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnMascotMoved));
            target.RemoveHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnMascotReleased));
            target.RemoveHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnMascotCaptureLost));
            target.RemoveHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnMascotCaptureLost));
            target.RightTapped -= OnMascotRightTapped;
        }
        _chat.Dispose();
        _bubbleHost.Dispose();
        _host.Dispose();
        Content = null;
        _presentation.Present(null);
        _bubble = null;
        _mascotTarget = null;
        HideRequested?.Invoke(this, EventArgs.Empty);
    }
}
