using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Automation;
using OpenClaw.GatewayFixtureHost;

namespace OpenClaw.Tray.UITests;

/// <summary>Captures only an owned external app HWND, including its complete native bounds.</summary>
internal static class OwnedWindowCapture
{
    private static readonly TimeSpan FirstPaintTimeout =
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_TEST_FIRST_PAINT_TIMEOUT_SECONDS"), out var seconds)
            && seconds > 0 ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FirstPaintPollInterval = TimeSpan.FromMilliseconds(100);

    internal static T WithPhysicalCoordinates<T>(Func<T> read)
    {
        var previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try { return read(); }
        finally { SetThreadDpiAwarenessContext(previous); }
    }

    internal sealed record WindowGeometry(string Hwnd, uint ProcessId, DateTime ProcessStartedUtc, uint Dpi,
        Rectangle WindowPixels, Rectangle ClientPixels, Size SystemMaxTrackPixels);

    internal static WindowGeometry ReadCurrentProcessGeometry(IntPtr handle) => WithPhysicalCoordinates(() =>
    {
        GetWindowThreadProcessId(handle, out var owner);
        Assert.Equal((uint)Environment.ProcessId, owner);
        Assert.True(GetWindowRect(handle, out var window), "Cannot measure the owned window rectangle.");
        Assert.True(GetClientRect(handle, out var client), "Cannot measure the owned client rectangle.");
        var dpi = GetDpiForWindow(handle);
        Assert.True(dpi > 0);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        const int smCxMaxTrack = 59, smCyMaxTrack = 60;
        return new WindowGeometry($"0x{handle:X}", owner, process.StartTime.ToUniversalTime(), dpi,
            Rectangle.FromLTRB(window.Left, window.Top, window.Right, window.Bottom),
            Rectangle.FromLTRB(client.Left, client.Top, client.Right, client.Bottom),
            new Size(GetSystemMetricsForDpi(smCxMaxTrack, dpi), GetSystemMetricsForDpi(smCyMaxTrack, dpi)));
    });

    internal static global::System.Windows.Rect ReadOwnedBounds(GatewayFixtureRun run, AutomationElement window)
    {
        var handle = new IntPtr(window.Current.NativeWindowHandle);
        Assert.Equal(run.AppProcessId, window.Current.ProcessId);
        GetWindowThreadProcessId(handle, out var processId);
        Assert.Equal((uint)run.AppProcessId, processId);
        Assert.True(GetWindowRect(handle, out var rect));
        return new global::System.Windows.Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    internal static double OwnedDpiScale(GatewayFixtureRun run, AutomationElement window)
    {
        var handle = new IntPtr(window.Current.NativeWindowHandle);
        GetWindowThreadProcessId(handle, out var owner);
        Assert.Equal((uint)run.AppProcessId, owner);
        var dpi = GetDpiForWindow(handle);
        Assert.True(dpi > 0);
        return dpi / 96d;
    }

    internal static global::System.Windows.Rect ReadOwnedClientBounds(GatewayFixtureRun run, AutomationElement window)
    {
        var handle = new IntPtr(window.Current.NativeWindowHandle);
        Assert.Equal(run.AppProcessId, window.Current.ProcessId);
        GetWindowThreadProcessId(handle, out var owner);
        Assert.Equal((uint)run.AppProcessId, owner);
        Assert.True(GetClientRect(handle, out var client));
        var origin = new System.Drawing.Point();
        Assert.True(ClientToScreen(handle, ref origin));
        return new global::System.Windows.Rect(origin.X, origin.Y,
            client.Right - client.Left, client.Bottom - client.Top);
    }

    internal static void ResizeOwnedPixels(GatewayFixtureRun run, AutomationElement window, int width, int height)
    {
        var handle = new IntPtr(window.Current.NativeWindowHandle);
        GetWindowThreadProcessId(handle, out var owner);
        Assert.Equal((uint)run.AppProcessId, owner);
        Assert.True(SetWindowPos(handle, IntPtr.Zero, 0, 0, width, height, 0x0006),
            $"SetWindowPos failed for owned HWND 0x{handle:X}.");
    }

    internal static int CorrectedWindowWidthPixels(int currentPixels, double desiredHostDip, double measuredHostDip, double scale) =>
        Math.Max((int)Math.Ceiling(1000 * scale),
            (int)Math.Round(currentPixels + (desiredHostDip - measuredHostDip) * scale, MidpointRounding.AwayFromZero));

    /// <summary>A retained native viewport and frame measured before one capture; never re-find it afterward.</summary>
    internal sealed record ViewportSnapshot(AutomationElement Window, AutomationElement Element, int ProcessId,
        int[] WindowRuntimeId, int[] RuntimeId, global::System.Windows.Rect WindowBounds, global::System.Windows.Rect Bounds)
    {
        internal void AssertUnchanged()
        {
            Assert.Equal(WindowRuntimeId, Window.GetRuntimeId());
            Assert.Equal(RuntimeId, Element.GetRuntimeId());
            Assert.True(NativeUiOwnership.IsOwnedDescendant(Window, Element, ProcessId),
                "Captured viewport must still belong to the same native window and process.");
            Assert.False(Window.Current.IsOffscreen);
            Assert.False(Element.Current.IsOffscreen);
            Assert.Equal(WindowBounds, Window.Current.BoundingRectangle);
            Assert.Equal(Bounds, Element.Current.BoundingRectangle);
        }
    }

    /// <summary>Read within the caller's existing bounded wait, then assert the snapshot unchanged after Save.</summary>
    internal static ViewportSnapshot? TryReadViewport(AutomationElement window, int processId, string automationId)
    {
        Assert.True(NativeUiOwnership.IsOwnedDescendant(window, window, processId),
            "Viewport observation requires the owned native capture window.");
        var element = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
        if (element is null)
            return null;
        var evidence = NativeUiOwnership.Classify(window, element, processId);
        Assert.True(evidence != NativeUiOwnership.Evidence.Foreign,
            "Viewport must belong to the capture window, not another window in the process.");
        if (evidence != NativeUiOwnership.Evidence.Owned)
            return null;
        var windowBounds = window.Current.BoundingRectangle;
        var bounds = element.Current.BoundingRectangle;
        static bool Usable(global::System.Windows.Rect area) =>
            !area.IsEmpty && area.Width > 0 && area.Height > 0 &&
            double.IsFinite(area.X) && double.IsFinite(area.Y) &&
            double.IsFinite(area.Width) && double.IsFinite(area.Height);
        if (window.Current.IsOffscreen || element.Current.IsOffscreen ||
            !Usable(windowBounds) || !Usable(bounds) || !windowBounds.Contains(bounds))
            return null;
        return new(window, element, processId, window.GetRuntimeId(), element.GetRuntimeId(), windowBounds, bounds);
    }

    internal static void Save(GatewayFixtureRun run, AutomationElement window, string name,
        params AutomationElement[] assertedElements) => Save(run, window, name, CancellationToken.None, assertedElements);

    internal static void Save(GatewayFixtureRun run, AutomationElement window, string name,
        CancellationToken cancellationToken, params AutomationElement[] assertedElements)
    {
        cancellationToken.ThrowIfCancellationRequested();
        run.EnsureRunning();
        SaveCore(run.AppProcessId, run.Profile.RunId, run.ArtifactsDirectory, window, name, assertedElements, cancellationToken);
    }

    internal static void SaveCurrentProcessWindow(IntPtr handle, string runId, string artifactsDirectory, string name,
        WindowGeometry? qualifiedGeometry = null)
    {
        GetWindowThreadProcessId(handle, out var owner);
        Assert.Equal((uint)Environment.ProcessId, owner);
        Assert.Equal(handle, GetForegroundWindow());
        SaveCore(Environment.ProcessId, runId, artifactsDirectory, AutomationElement.FromHandle(handle), name, [],
            qualifiedGeometry: qualifiedGeometry);
    }

    // WinUI flyouts can have a separate compositor HWND. Capture that owned popup explicitly,
    // rather than claiming the owner's PrintWindow frame contains an open native menu.
    internal static void SaveCurrentProcessPopup(nint owner, global::System.Windows.Rect menuBounds,
        string runId, string artifactsDirectory, string name)
    {
        Assert.Equal(owner, GetForegroundWindow());
        GetWindowThreadProcessId(owner, out var ownerPid);
        Assert.Equal((uint)Environment.ProcessId, ownerPid);
        // WinUI AutomationPeer bounds can be logical under PMv2. Query the public UIA provider
        // for independent physical screen bounds instead of interpreting them as desktop pixels.
        var ownerElement = AutomationElement.FromHandle(owner);
        var item = ownerElement.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
            .Cast<AutomationElement>().FirstOrDefault(element => !element.Current.IsOffscreen && element.Current.BoundingRectangle.Width > 0);
        Assert.NotNull(item);
        var physical = item.Current.BoundingRectangle;
        Console.WriteLine($"Native menu peer bounds={menuBounds}; UIA physical bounds={physical}; owner bounds={ownerElement.Current.BoundingRectangle}");
        var point = new global::System.Drawing.Point((int)(physical.Left + physical.Width / 2),
            (int)(physical.Top + physical.Height / 2));
        var popup = GetAncestor(WindowFromPoint(point), 2); // GA_ROOT, not a foreign owner window.
        Assert.NotEqual(nint.Zero, popup);
        Assert.NotEqual(owner, popup);
        GetWindowThreadProcessId(popup, out var popupPid);
        Assert.Equal(ownerPid, popupPid);
        var popupElement = AutomationElement.FromHandle(popup);
        var visibleItems = popupElement.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
            .Cast<AutomationElement>().Where(element => !element.Current.IsOffscreen && element.Current.BoundingRectangle.Width > 0).ToArray();
        Assert.True(visibleItems.Length >= 3, "Capture requires the actual native launch menu, not an empty popup.");
        SaveCore(Environment.ProcessId, runId, artifactsDirectory, popupElement, name, visibleItems, popupContent: true);
    }

    [DllImport("user32.dll")] private static extern nint WindowFromPoint(global::System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);

    private static void SaveCore(int appProcessId, string runId, string artifactsDirectory, AutomationElement window,
        string name, AutomationElement[] assertedElements, CancellationToken cancellationToken = default,
        WindowGeometry? qualifiedGeometry = null, bool popupContent = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var handle = new IntPtr(window.Current.NativeWindowHandle);
        Assert.Equal(appProcessId, window.Current.ProcessId);
        var windowThread = GetWindowThreadProcessId(handle, out var processId);
        Assert.Equal((uint)appProcessId, processId);
        Assert.True(IsWindowVisible(handle) && !IsIconic(handle), "Owned window must be visible and not minimized.");
        var previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            Assert.True(GetWindowRect(handle, out var rect));
            var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            if (popupContent)
                Assert.True(bounds.Width > 0 && bounds.Height > 0 && assertedElements.Length >= 3,
                    "A popup uses its exact live menu geometry, not the main-window size floor.");
            else
                AssertCaptureGeometry(bounds, qualifiedGeometry,
                    qualifiedGeometry is null ? null : ReadCurrentProcessGeometry(handle));
            // UIA can publish the tree before the HWND composes its first frame, so poll for painted content.
            // Polling on the window's own UI thread would block that paint, so such callers capture once.
            var paintTimeout = windowThread == GetCurrentThreadId() ? TimeSpan.Zero : FirstPaintTimeout;
            var paintWait = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var image = new Bitmap(bounds.Width, bounds.Height);
                using (var graphics = Graphics.FromImage(image))
                {
                    var dc = graphics.GetHdc();
                    try { Assert.True(PrintWindow(handle, dc, 2), "Owned-HWND PrintWindow failed; no desktop fallback."); }
                    finally { graphics.ReleaseHdc(dc); }
                }
                Assert.True(GetWindowRect(handle, out var after));
                Assert.Equal(rect, after);
                // Exclude the title bar and native border: a rendered caption around blank content is not proof.
                var colors = new HashSet<int>();
                for (var y = popupContent ? 8 : 70; y < image.Height - (popupContent ? 8 : 20); y += Math.Max(1, image.Height / 100))
                    for (var x = popupContent ? 8 : 20; x < image.Width - (popupContent ? 8 : 20); x += Math.Max(1, image.Width / 100))
                        colors.Add(image.GetPixel(x, y).ToArgb());
                if (colors.Count < 16 && paintWait.Elapsed < paintTimeout)
                {
                    cancellationToken.WaitHandle.WaitOne(FirstPaintPollInterval);
                    continue;
                }
                Assert.True(colors.Count >= 16, $"Rejected blank native content ({colors.Count} sampled colors).");
                // Measure asserted controls for the accepted frame, not an earlier blank one.
                var assertions = assertedElements.Select(element =>
                {
                    if (popupContent)
                    {
                        // WinUI menu providers can retain the owner's UIA ancestor while painting in
                        // a separate popup HWND. Bind every live item to that HWND in physical pixels.
                        Assert.Equal(appProcessId, element.Current.ProcessId);
                        var live = element.Current.BoundingRectangle;
                        var center = new global::System.Drawing.Point((int)(live.Left + live.Width / 2), (int)(live.Top + live.Height / 2));
                        Assert.Equal(handle, GetAncestor(WindowFromPoint(center), 2));
                    }
                    else
                    {
                        var evidence = NativeUiOwnership.Classify(window, element, appProcessId);
                        Assert.True(evidence != NativeUiOwnership.Evidence.Foreign,
                            "Asserted control must belong to the captured native window and process.");
                        // A re-rendered peer proves nothing yet. Polling callers observe again; others fail as unavailable.
                        if (evidence != NativeUiOwnership.Evidence.Owned)
                            throw new ElementNotAvailableException(
                                "Asserted control ownership is not observable yet; the control was detached or re-rendered.");
                    }
                    Assert.False(element.Current.IsOffscreen);
                    var area = element.Current.BoundingRectangle;
                    Assert.True(area.Width > 0 && area.Height > 0);
                    Assert.True(area.Left >= bounds.Left && area.Top >= bounds.Top &&
                        area.Right <= bounds.Right && area.Bottom <= bounds.Bottom,
                        $"Asserted {element.Current.AutomationId} is cropped.");
                    return new { element.Current.AutomationId, element.Current.Name, element.Current.IsEnabled,
                        left = area.Left - bounds.Left, top = area.Top - bounds.Top, area.Width, area.Height };
                }).ToArray();
                if (qualifiedGeometry is not null)
                    AssertCaptureGeometry(bounds, qualifiedGeometry, ReadCurrentProcessGeometry(handle));
                // Do not publish an image that returns after owned termination.
                cancellationToken.ThrowIfCancellationRequested();
                var path = Path.Combine(artifactsDirectory, name);
                image.Save(path, ImageFormat.Png);
                File.WriteAllText(Path.ChangeExtension(path, ".json"), JsonSerializer.Serialize(new
                {
                    RunId = runId, AppProcessId = appProcessId, hwnd = $"0x{handle:X}",
                    capturedAtUtc = DateTimeOffset.UtcNow, bounds, qualifiedGeometry, popupContent, sampledContentColors = colors.Count,
                    sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))),
                    assertions, method = "PrintWindow(PW_RENDERFULLCONTENT); owned HWND only; synthetic Gateway"
                }, new JsonSerializerOptions { WriteIndented = true }));
                return;
            }
        }
        finally { SetThreadDpiAwarenessContext(previousDpi); }
    }

    /// <summary>
    /// Ordinary captures keep their minimum bounds. A caller that already proved an exact
    /// native viewport may instead pin that HWND/process/DPI/client/frame geometry for capture.
    /// This admits a narrow image, not its layout, foreground, pixels or accessibility.
    /// </summary>
    internal static void AssertCaptureGeometry(Rectangle bounds, WindowGeometry? qualifiedGeometry = null,
        WindowGeometry? measuredGeometry = null)
    {
        Assert.True(bounds.Width > 0 && bounds.Height >= 300);
        if (qualifiedGeometry is null)
        {
            Assert.True(bounds.Width >= 400);
            return;
        }
        Assert.NotNull(measuredGeometry);
        Assert.Equal(qualifiedGeometry, measuredGeometry);
        Assert.Equal(qualifiedGeometry.WindowPixels, bounds);
        Assert.True(qualifiedGeometry.Dpi > 0 && qualifiedGeometry.ProcessId > 0);
        Assert.True(qualifiedGeometry.ClientPixels.Width > 0 && qualifiedGeometry.ClientPixels.Height > 0);
        Assert.True(bounds.Width >= qualifiedGeometry.ClientPixels.Width
            && bounds.Height >= qualifiedGeometry.ClientPixels.Height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref System.Drawing.Point point);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(
        IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
}
