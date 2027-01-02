using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using OpenClawTray.Services;
using System.Runtime.InteropServices;

namespace OpenClaw.Tray.UITests;

[Collection(UICollection.Name)]
public sealed class WindowManagerRuntimeAnchorTests(UIThreadFixture ui)
{
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint hwnd, uint message, nuint wParam, nint lParam);

    [Theory]
    [InlineData(0u)]          // shutdown or restart
    [InlineData(0x80000000u)] // LOGOFF: ordinary sign-out
    [InlineData(0x00000001u)] // CLOSEAPP: restart or app servicing
    [InlineData(0x40000001u)] // CLOSEAPP | CRITICAL
    [InlineData(0x80000001u)] // CLOSEAPP | LOGOFF
    [InlineData(0xC0000001u)] // CLOSEAPP | CRITICAL | LOGOFF
    public async Task RuntimeAnchor_ReportsSessionEndRequestsAndOutcomesWithoutVetoing(uint reason)
    {
        await ui.RunOnUIAsync(async () =>
        {
            Window? anchor = null;
            var manager = CreateManager(window => anchor = window);
            try
            {
                manager.InitializeRuntimeAnchor();
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(Assert.IsType<Window>(anchor));
                Assert.NotEqual(0, hwnd);
                var signal = manager.SessionEnding;
                var waiting = signal.WhenSessionEnding;
                Assert.False(signal.IsSessionEnding);

                // WinUIEx retains the monitor through a weak handle; the window owner must keep it alive.
                GC.Collect();
                // Target only this fixture's hidden HWND, never HWND_BROADCAST or a system shutdown API.
                var flags = unchecked((nint)reason);
                Assert.NotEqual(0, SendMessageW(hwnd, 0x0011, 0, flags)); // WM_QUERYENDSESSION
                Assert.True(waiting.IsCompletedSuccessfully);
                SendMessageW(hwnd, 0x0016, 0, flags); // WM_ENDSESSION(FALSE)
                Assert.False(signal.IsSessionEnding);
                var next = signal.WhenSessionEnding;
                SendMessageW(hwnd, 0x0011, 0, 0);
                Assert.True(next.IsCompletedSuccessfully);
                SendMessageW(hwnd, 0x0016, 0, flags);
                Assert.False(signal.IsSessionEnding);

                var afterCancellation = signal.WhenSessionEnding;
                Assert.False(afterCancellation.IsCompleted);
                SendMessageW(hwnd, 0x0016, 1, flags); // WM_ENDSESSION(TRUE)
                Assert.True(afterCancellation.IsCompletedSuccessfully);
                Assert.True(signal.IsSessionEnding);
            }
            finally
            {
                await manager.CloseForShutdownAsync();
            }
        });
    }

    [Fact]
    public async Task RuntimeAnchor_IsHiddenReusedAndClosedWithoutOpeningAHub()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var windows = new List<Window>();
            var manager = CreateManager(window => windows.Add(Assert.IsType<Window>(window)));
            try
            {
                manager.InitializeRuntimeAnchor();
                var anchor = Assert.Single(windows);
                Assert.False(anchor.AppWindow.IsVisible);
                Assert.Null(manager.ActiveHubWindow);

                manager.InitializeRuntimeAnchor();
                Assert.Same(anchor, Assert.Single(windows));
                var closed = false;
                anchor.Closed += (_, _) => closed = true;
                await manager.CloseForShutdownAsync();
                Assert.True(closed);
                Assert.False(manager.SessionEnding.IsSessionEnding);
                manager.InitializeRuntimeAnchor();
                Assert.Single(windows);
                Assert.Null(manager.ActiveHubWindow);
            }
            finally
            {
                await manager.CloseForShutdownAsync();
            }
        });
    }

    [Fact]
    public async Task ShutdownBeforeStartup_DoesNotCreateARuntimeAnchor()
    {
        await ui.RunOnUIAsync(() =>
        {
            var windows = new List<Window>();
            var manager = CreateManager(window => windows.Add(Assert.IsType<Window>(window)));
            manager.BeginShutdown();
            manager.InitializeRuntimeAnchor();
            Assert.Empty(windows);
            Assert.Null(manager.ActiveHubWindow);
        });
    }

    [Fact]
    public async Task MainWindowVisibility_RequiresEverySetupWindowMinimizedHiddenOrClosed()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var windows = new List<Window>();
            bool? visible = null;
            var manager = CreateManager(window => windows.Add(Assert.IsAssignableFrom<Window>(window)),
                value => visible = value);
            try
            {
                manager.InitializeRuntimeAnchor();
                Assert.False(manager.HasVisibleMainWindow);
                manager.ShowNativeSetupStartupProgress();
                manager.ShowSetupRestartProgress();
                Assert.Equal(3, windows.Count);
                var first = windows[1];
                var second = windows[2];
                await TestSupport.WaitForRenderedConditionAsync(
                    () => first.AppWindow.IsVisible && second.AppWindow.IsVisible && visible == true,
                    "both setup windows visible");
                var firstPresenter = Assert.IsType<OverlappedPresenter>(first.AppWindow.Presenter);
                var secondPresenter = Assert.IsType<OverlappedPresenter>(second.AppWindow.Presenter);
                firstPresenter.Minimize();
                await TestSupport.WaitForRenderedConditionAsync(
                    () => firstPresenter.State == OverlappedPresenterState.Minimized,
                    "first setup minimized");
                Assert.True(manager.HasVisibleMainWindow);
                Assert.True(visible);
                secondPresenter.Minimize();
                await TestSupport.WaitForRenderedConditionAsync(
                    () => !manager.HasVisibleMainWindow && visible == false,
                    "all setup windows minimized");
                firstPresenter.Restore(activateWindow: false);
                await TestSupport.WaitForRenderedConditionAsync(
                    () => manager.HasVisibleMainWindow && visible == true,
                    "restored setup blocks lobster");
                first.Close();
                await TestSupport.WaitForRenderedConditionAsync(
                    () => !manager.HasVisibleMainWindow && visible == false,
                    "closed setup no longer blocks lobster");
                secondPresenter.Restore(activateWindow: false);
                await TestSupport.WaitForRenderedConditionAsync(
                    () => manager.HasVisibleMainWindow && visible == true,
                    "remaining setup restored");
                second.AppWindow.Hide();
                await TestSupport.WaitForRenderedConditionAsync(
                    () => !manager.HasVisibleMainWindow && visible == false,
                    "hidden setup no longer blocks lobster");
                second.Close();
                Assert.False(manager.HasVisibleMainWindow);
            }
            finally
            {
                await manager.CloseForShutdownAsync();
            }
        });
    }

    [Fact]
    public async Task Shutdown_DoesNotPublishVisibilityChangesThatCouldReopenTheLobster()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var windows = new List<Window>();
            var visibilityChanges = new List<bool>();
            var manager = CreateManager(window => windows.Add(Assert.IsAssignableFrom<Window>(window)),
                visibilityChanges.Add);
            try
            {
                manager.ShowSetupRestartProgress();
                var window = Assert.Single(windows);
                await TestSupport.WaitForRenderedConditionAsync(
                    () => window.AppWindow.IsVisible && manager.HasVisibleMainWindow,
                    "setup visible before shutdown");
                manager.BeginShutdown();
                visibilityChanges.Clear();

                var changed = false;
                window.AppWindow.Changed += (_, _) => changed = true;
                window.AppWindow.Hide();
                await TestSupport.WaitForRenderedConditionAsync(
                    () => changed && !window.AppWindow.IsVisible,
                    "owned window changes during shutdown");
                Assert.Empty(visibilityChanges);

                var closed = false;
                window.Closed += (_, _) => closed = true;
                window.Close();
                await TestSupport.WaitForRenderedConditionAsync(
                    () => closed, "owned window closes during shutdown");
                Assert.Empty(visibilityChanges);
            }
            finally
            {
                await manager.CloseForShutdownAsync();
            }
        });
    }

    private WindowManager CreateManager(Action<Window?> applyTheme, Action<bool>? visibilityChanged = null) =>
        new(ui.Dispatcher, new WindowManagerCallbacks(
            GetAppState: () => null,
            GetAppNotificationService: () => null,
            GetConnectionManager: () => null,
            GetGatewayRegistry: () => null,
            GetSettings: () => null,
            GetGatewayDirectConnectService: () => null,
            GetLocalAiRuntime: () => null,
            GetNodeService: () => null,
            GetPageActivator: () => null,
            GetPendingChatSessionKey: () => null,
            GetStartupArgs: () => null,
            IsDeepLinkArg: _ => false,
            RequiresSetup: () => false,
            Connect: () => { },
            Disconnect: () => { },
            SettingsSaved: (_, _) => { },
            AdvancedSetupRequested: (_, _) => { },
            SetupCompleted: (_, _) => { },
            ApplyTheme: applyTheme,
            MainWindowVisibilityChanged: visibilityChanged));
}
