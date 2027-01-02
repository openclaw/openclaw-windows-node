using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace OpenClaw.Tray.UITests;

/// <summary>
/// Owns one isolated OpenClaw process for the accessibility test collection.
/// Navigation is sent through the same deep-link IPC path used by installed apps.
/// </summary>
public sealed class AccessibilityAppFixture : IDisposable
{
    /// <summary>
    /// Language the Companion process under test is launched in. The app exposes control
    /// names in this language, so resource-based expectations must resolve in it too.
    /// </summary>
    internal const string LaunchLanguage = "en-US";

    private const int ShowMaximized = 3;
    private const int VirtualScreenLeft = 76;
    private const int VirtualScreenTop = 77;
    private const int VirtualScreenWidth = 78;
    private const int VirtualScreenHeight = 79;
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DeepLinkTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NavigationSettleTime = TimeSpan.FromMilliseconds(1_000);

    private readonly string _dataDirectory;
    private readonly string _executablePath;
    private readonly string? _chatFixture;
    private readonly bool _syntheticData;
    private readonly bool _agentIdentities;
    private readonly string? _nativeChatProofSignalPath;
    private readonly string? _nativeChatProofVisualDirectory;
    private readonly string _navigationSignalPath;
    private readonly Process _process;
    private readonly int _mcpPort = AllocateMcpPort();

    public IntPtr HubWindowHandle { get; private set; }

    public AccessibilityAppFixture()
        : this(initializeAxe: true)
    {
    }

    internal AccessibilityAppFixture(
        bool initializeAxe,
        string? chatFixture = null,
        string theme = "System",
        bool syntheticData = true,
        string? initialRoute = "connection",
        bool agentIdentities = false,
        Func<Process, IntPtr>? hubWindowLocator = null)
    {
        _chatFixture = chatFixture;
        _syntheticData = syntheticData;
        _agentIdentities = agentIdentities;
        _executablePath = Environment.GetEnvironmentVariable("OPENCLAW_GATEWAY_FIXTURE_APP") is { Length: > 0 } appPath
            ? OpenClaw.GatewayFixtureHost.GatewayFixtureProfile.ValidateApp(appPath)
            : Path.Combine(AppContext.BaseDirectory, "OpenClaw.Tray.WinUI.exe");
        if (!File.Exists(_executablePath))
        {
            throw new FileNotFoundException(
                "The real tray executable was not copied beside the UI test assembly.",
                _executablePath);
        }

        _dataDirectory = Path.Combine(
            Path.GetTempPath(),
            $"OpenClaw.Tray.Axe.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDirectory);
        _navigationSignalPath = Path.Combine(
            _dataDirectory,
            "accessibility-navigation.ready");
        if (!initializeAxe
            && Environment.GetEnvironmentVariable("OPENCLAW_UI_SCREENSHOT_PATH")
                is { Length: > 0 })
        {
            _nativeChatProofSignalPath = Path.Combine(
                _dataDirectory,
                "native-chat-proof.capture");
            _nativeChatProofVisualDirectory = Path.Combine(
                _dataDirectory,
                "native-chat-visual");
        }
        File.WriteAllText(
            Path.Combine(_dataDirectory, "settings.json"),
            """
            {
              "SettingsSchemaVersion": 1,
              "EnableMcpServer": true,
              "GlobalHotkeyEnabled": false,
              "AutoStart": false,
              "EnableNodeMode": false,
              "ShowDesktopCompanion": false,
              "AppTheme": "THEME"
            }
            """.Replace("THEME", theme, StringComparison.Ordinal));

        _process = StartProcess(initialRoute is null ? null : $"{OpenClawTray.AppIdentity.ProtocolScheme}://hub/{initialRoute}");
        try
        {
            HubWindowHandle = hubWindowLocator is null ? WaitForHubWindow() : hubWindowLocator(_process);
            if (initializeAxe)
                AxeHelper.Initialize(_process.Id);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal async Task SendNotificationAsync(string title, string body)
    {
        // Populate the ordinary in-app inbox through its shipped MCP producer, not host warnings.
        var tokenPath = Path.Combine(_dataDirectory, "mcp-token.txt");
        var stopwatch = Stopwatch.StartNew();
        while (!File.Exists(tokenPath) && stopwatch.Elapsed < StartupTimeout)
        {
            EnsureTargetIsAlive();
            await Task.Delay(100);
        }
        EnsureTargetIsAlive();
        var token = (await File.ReadAllTextAsync(tokenPath)).Trim();
        if (token.Length == 0)
            throw new InvalidOperationException("The isolated app did not publish an MCP credential.");
        using var client = new OpenClaw.TestSupport.McpClient($"http://127.0.0.1:{_mcpPort}/mcp", token);
        using var tools = await client.ListToolsAsync();
        if (!tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Any(tool => tool.GetProperty("name").GetString() == "system.notify"))
            throw new InvalidOperationException("The isolated app did not expose system.notify.");
        using var result = await client.CallToolExpectSuccessAsync("system.notify", new { title, body, sound = false });
        if (!result.RootElement.GetProperty("sent").GetBoolean())
            throw new InvalidOperationException("The isolated app did not admit the notification.");
    }

    public async Task NavigateAsync(
        string pageTag,
        string expectedPageName,
        string pageMarkerAutomationId)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            EnsureTargetIsAlive();
            var baselineSignalCount = ReadNavigationSignals().Count;
            await ForwardDeepLinkAsync(pageTag);

            try
            {
                await WaitForNavigationSignalAsync(
                    pageTag,
                    expectedPageName,
                    baselineSignalCount);
                await WaitForPageMarkerAsync(pageTag, pageMarkerAutomationId);
                return;
            }
            catch (TimeoutException) when (attempt == 0)
            {
                // A busy UI automation host can delay or lose one activation.
                // Re-sending is safe because same-page navigation is deduplicated.
            }
        }

        throw new InvalidOperationException(
            $"Navigation retry loop for '{pageTag}' completed unexpectedly.");
    }

    private async Task ForwardDeepLinkAsync(string pageTag)
    {
        using var sender = StartProcess($"{OpenClawTray.AppIdentity.ProtocolScheme}://hub/{pageTag}");
        using var timeout = new CancellationTokenSource(DeepLinkTimeout);
        try
        {
            await sender.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!sender.HasExited)
                sender.Kill(entireProcessTree: true);
            throw new TimeoutException(
                $"Timed out forwarding the '{pageTag}' deep link to the accessibility app.");
        }
    }

    public string? CaptureHubScreenshotIfRequested(bool preserveWindowState = false)
    {
        var configuredPath = Environment.GetEnvironmentVariable("OPENCLAW_UI_SCREENSHOT_PATH");
        if (string.IsNullOrWhiteSpace(configuredPath))
            return null;

        EnsureTargetIsAlive();
        var foreground = false;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (!preserveWindowState)
                _ = ShowWindow(HubWindowHandle, ShowMaximized);
            _ = BringWindowToTop(HubWindowHandle);
            _ = SetForegroundWindow(HubWindowHandle);
            if (GetForegroundWindow() == HubWindowHandle)
            {
                foreground = true;
                break;
            }
            Thread.Sleep(100);
        }
        if (!foreground)
            throw new InvalidOperationException("Could not foreground the Hub window for screenshot capture.");
        Thread.Sleep(500);

        var bounds = AutomationElement.FromHandle(HubWindowHandle).Current.BoundingRectangle;
        var screenLeft = GetSystemMetrics(VirtualScreenLeft);
        var screenTop = GetSystemMetrics(VirtualScreenTop);
        var screenRight = screenLeft + GetSystemMetrics(VirtualScreenWidth);
        var screenBottom = screenTop + GetSystemMetrics(VirtualScreenHeight);
        var left = Math.Max(screenLeft, (int)Math.Floor(bounds.Left));
        var top = Math.Max(screenTop, (int)Math.Floor(bounds.Top));
        var right = Math.Min(screenRight, (int)Math.Ceiling(bounds.Right));
        var bottom = Math.Min(screenBottom, (int)Math.Ceiling(bounds.Bottom));
        var width = right - left;
        var height = bottom - top;
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException($"Hub screenshot bounds were invalid: {width}x{height}.");

        var path = Path.GetFullPath(configuredPath, Environment.CurrentDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(
                left,
                top,
                0,
                0,
                new Size(width, height),
                CopyPixelOperation.SourceCopy);
        }

        var sampledColors = new HashSet<int>();
        var stepX = Math.Max(1, width / 32);
        var stepY = Math.Max(1, height / 32);
        for (var y = 0; y < height && sampledColors.Count < 8; y += stepY)
        {
            for (var x = 0; x < width && sampledColors.Count < 8; x += stepX)
                sampledColors.Add(bitmap.GetPixel(x, y).ToArgb());
        }
        if (sampledColors.Count < 3)
            throw new InvalidOperationException("Hub screenshot capture was blank or near-uniform.");

        bitmap.Save(path, ImageFormat.Png);

        if (new FileInfo(path).Length == 0)
            throw new InvalidOperationException("Hub screenshot capture produced an empty file.");
        return path;
    }

    public string? CaptureNativeChatVisualIfRequested()
    {
        var configuredPath = Environment.GetEnvironmentVariable("OPENCLAW_UI_SCREENSHOT_PATH");
        if (string.IsNullOrWhiteSpace(configuredPath))
            return null;
        if (_nativeChatProofSignalPath is null || _nativeChatProofVisualDirectory is null)
        {
            throw new InvalidOperationException(
                "Native chat visual capture was not configured for this fixture.");
        }

        EnsureTargetIsAlive();
        var capturedPath = Path.Combine(
            _nativeChatProofVisualDirectory,
            "NativeToolIdentity",
            "capture-00.png");
        File.WriteAllText(_nativeChatProofSignalPath, "capture");

        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(30))
        {
            EnsureTargetIsAlive();
            if (File.Exists(capturedPath) && new FileInfo(capturedPath).Length > 0)
                break;
            Thread.Sleep(100);
        }
        if (!File.Exists(capturedPath) || new FileInfo(capturedPath).Length == 0)
        {
            throw new TimeoutException(
                "The isolated app did not produce the native chat visual proof.");
        }

        var path = Path.GetFullPath(configuredPath, Environment.CurrentDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(capturedPath, path, overwrite: true);

        using (var bitmap = new Bitmap(path))
        {
            var sampledColors = new HashSet<int>();
            var sampledPixels = 0;
            var contentPixels = 0;
            var stepX = Math.Max(1, bitmap.Width / 32);
            var stepY = Math.Max(1, bitmap.Height / 32);
            for (var y = 0; y < bitmap.Height; y += stepY)
            {
                for (var x = 0; x < bitmap.Width; x += stepX)
                {
                    var color = bitmap.GetPixel(x, y);
                    sampledColors.Add(color.ToArgb());
                    sampledPixels++;
                    if (color.R < 245 || color.G < 245 || color.B < 245)
                        contentPixels++;
                }
            }
            if (sampledColors.Count < 8 || contentPixels < sampledPixels / 40)
            {
                throw new InvalidOperationException(
                    "Native chat visual capture was blank or near-uniform.");
            }
        }
        return path;
    }

    private async Task WaitForNavigationSignalAsync(
        string pageTag,
        string expectedPageName,
        int baselineSignalCount)
    {
        var stopwatch = Stopwatch.StartNew();

        while (stopwatch.Elapsed < NavigationTimeout)
        {
            EnsureTargetIsAlive();
            var signals = ReadNavigationSignals();
            if (signals
                .Skip(Math.Min(baselineSignalCount, signals.Count))
                .Any(signal => string.Equals(
                    signal,
                    expectedPageName,
                    StringComparison.Ordinal)))
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException(
            $"The '{pageTag}' page did not publish its app-owned readiness acknowledgement " +
            $"within {NavigationTimeout.TotalSeconds:0} seconds.");
    }

    private IReadOnlyList<string> ReadNavigationSignals()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!File.Exists(_navigationSignalPath))
                    return [];

                using var stream = new FileStream(
                    _navigationSignalPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                var signals = new List<string>();
                while (reader.ReadLine() is { } line)
                {
                    var parts = line.Split('\t', 2);
                    if (parts.Length == 2)
                        signals.Add(parts[1]);
                }

                return signals;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(20);
            }
        }

        throw new IOException(
            "Could not read the accessibility navigation acknowledgement file.");
    }

    private async Task WaitForPageMarkerAsync(string pageTag, string automationId)
    {
        var stopwatch = Stopwatch.StartNew();
        var condition = new PropertyCondition(
            AutomationElement.AutomationIdProperty,
            automationId);

        while (stopwatch.Elapsed < NavigationTimeout)
        {
            EnsureTargetIsAlive();
            // Chat and Settings share one Workspace window; the marker alone identifies the visible surface.
            var windows = AutomationElement.RootElement.FindAll(TreeScope.Children,
                new PropertyCondition(AutomationElement.ProcessIdProperty, _process.Id));
            foreach (AutomationElement window in windows)
            {
                if (window.FindFirst(TreeScope.Descendants, condition) is not null)
                {
                    HubWindowHandle = new IntPtr(window.Current.NativeWindowHandle);
                    return;
                }
            }

            await Task.Delay(100);
        }

        throw new TimeoutException(
            $"The app acknowledged '{pageTag}' as ready, but its '{automationId}' marker was not visible " +
            $"within {NavigationTimeout.TotalSeconds:0} seconds.");
    }

    internal async Task RefocusWorkspaceAsync()
    {
        await ForwardDeepLinkAsync("hub");
        await WaitForPageMarkerAsync("chat", "WorkspaceNavigation");
    }

    /// <summary>Waits until the current Hub window owns the foreground so synthesized keyboard input reaches it.</summary>
    internal async Task EnsureHubForegroundAsync()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (GetForegroundWindow() == HubWindowHandle) return;
            _ = BringWindowToTop(HubWindowHandle);
            _ = SetForegroundWindow(HubWindowHandle);
            await Task.Delay(100);
        }
        if (GetForegroundWindow() != HubWindowHandle)
            throw new InvalidOperationException("Could not foreground the Hub window for keyboard input.");
    }

    /// <summary>
    /// Removes every inherited OPENCLAW_* variable, then points every environment-overridable profile root at the run-owned directory so an
    /// inherited real or legacy variable cannot escape. DATA_DIR is the direct folder;
    /// APPDATA/LOCALAPPDATA are roots the product appends OpenClawTray to, and the
    /// legacy local alias is a direct folder that must equal that effective path.
    /// Everything lives under <paramref name="runDirectory"/>, which Dispose deletes. Callers must
    /// set fixture-specific OPENCLAW_* variables after this call. Product code that reads the OS
    /// known folders directly is not redirected by environment variables.
    /// </summary>
    internal static int AllocateMcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static void ApplyProfileIsolation(IDictionary<string, string?> environment, string runDirectory, int mcpPort)
    {
        if (mcpPort is < 1 or > 65535 or 8765 or 18789)
            throw new ArgumentOutOfRangeException(nameof(mcpPort), "A dedicated, non-default MCP port is required.");
        foreach (var key in environment.Keys.Where(k => k.StartsWith("OPENCLAW_", StringComparison.OrdinalIgnoreCase)).ToList())
            environment.Remove(key);
        var appDataRoot = Path.Combine(runDirectory, "roaming-root");
        var localAppDataRoot = Path.Combine(runDirectory, "local-root");
        Directory.CreateDirectory(appDataRoot);
        Directory.CreateDirectory(localAppDataRoot);
        environment["OPENCLAW_TRAY_DATA_DIR"] = runDirectory;
        environment["OPENCLAW_TRAY_APPDATA_DIR"] = appDataRoot;
        environment["OPENCLAW_TRAY_LOCALAPPDATA_DIR"] = localAppDataRoot;
        environment["OPENCLAW_TRAY_LOCAL_DATA_DIR"] = Path.Combine(localAppDataRoot, "OpenClawTray");
        environment["OPENCLAW_MCP_PORT"] = mcpPort.ToString(CultureInfo.InvariantCulture);
    }

    private Process StartProcess(string? deepLink)
    {
        var startInfo = new ProcessStartInfo(_executablePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(_executablePath)!,
        };
        if (deepLink is not null)
            startInfo.ArgumentList.Add(deepLink);
        ApplyProfileIsolation(startInfo.Environment, _dataDirectory, _mcpPort);
        startInfo.Environment["OPENCLAW_SKIP_UPDATE_CHECK"] = "1";
        startInfo.Environment["OPENCLAW_FORCE_ONBOARDING"] = "0";
        startInfo.Environment["OPENCLAW_LANGUAGE"] = LaunchLanguage;
        startInfo.Environment["OPENCLAW_ACCESSIBILITY_TEST_CHAT"] = _syntheticData ? "1" : "0";
        startInfo.Environment["OPENCLAW_ACCESSIBILITY_TEST_SESSIONS"] = _syntheticData ? "1" : "0";
        startInfo.Environment["OPENCLAW_ACCESSIBILITY_TEST_AGENT_IDENTITIES"] = _agentIdentities ? "1" : "0";
        if (!string.IsNullOrWhiteSpace(_chatFixture))
        {
            startInfo.Environment[
                "OPENCLAW_ACCESSIBILITY_TEST_CHAT_FIXTURE"] =
                _chatFixture;
        }
        startInfo.Environment["OPENCLAW_ACCESSIBILITY_NAVIGATION_SIGNAL"] =
            _navigationSignalPath;
        if (_nativeChatProofSignalPath is not null
            && _nativeChatProofVisualDirectory is not null)
        {
            startInfo.Environment["OPENCLAW_VISUAL_TEST_SIGNAL"] =
                _nativeChatProofSignalPath;
            startInfo.Environment["OPENCLAW_VISUAL_TEST"] = "1";
            startInfo.Environment["OPENCLAW_VISUAL_TEST_DIR"] =
                _nativeChatProofVisualDirectory;
            startInfo.Environment["OPENCLAW_VISUAL_TEST_SURFACE"] =
                "NativeToolIdentity";
        }

        return Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start the OpenClaw tray executable.");
    }

    private IntPtr WaitForHubWindow()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < StartupTimeout)
        {
            EnsureTargetIsAlive();
            _process.Refresh();
            if (_process.MainWindowHandle != IntPtr.Zero)
            {
                Thread.Sleep(NavigationSettleTime);
                EnsureTargetIsAlive();
                _process.Refresh();
                if (_process.MainWindowHandle != IntPtr.Zero)
                {
                    _ = ShowWindow(_process.MainWindowHandle, ShowMaximized);
                    Thread.Sleep(NavigationSettleTime);
                    return _process.MainWindowHandle;
                }
            }

            Thread.Sleep(100);
        }

        throw new TimeoutException(
            $"OpenClaw did not expose its Hub window within {StartupTimeout.TotalSeconds:0} seconds.");
    }

    private void EnsureTargetIsAlive()
    {
        if (!_process.HasExited)
            return;

        var crashLogPath = Path.Combine(_dataDirectory, "crash.log");
        var crashLog = File.Exists(crashLogPath)
            ? $" Crash log: {File.ReadAllText(crashLogPath)}"
            : string.Empty;
        throw new InvalidOperationException(
            $"OpenClaw exited unexpectedly with code {_process.ExitCode}.{crashLog}");
    }

    public void Dispose()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit(5_000);
        }
        _process.Dispose();

        // slopwatch-ignore: SW003 Test-owned temporary data cleanup is best-effort after process teardown.
        try { Directory.Delete(_dataDirectory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [DllImport("user32.dll")]
    private static extern int ShowWindow(IntPtr windowHandle, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr windowHandle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

}
