// Exercises Diagnostics against an isolated Gateway identity.
// Run with OPENCLAW_RUN_GATEWAY_FIXTURE_UI=1 and a freshly built fixture app.
using System.Windows.Automation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OpenClaw.Connection;
using OpenClaw.GatewayFixtureHost;
using OpenClaw.Shared;
using OpenClaw.TestSupport;

namespace OpenClaw.Tray.UITests;

public sealed partial class GatewayFixtureUiTests
{
    private const string ClipboardTimeoutVariable = "OPENCLAW_TEST_CLIPBOARD_TIMEOUT_SECONDS";
    private static readonly TimeSpan ClipboardTimeout =
        int.TryParse(Environment.GetEnvironmentVariable(ClipboardTimeoutVariable), out var clipboardSeconds)
            && clipboardSeconds > 0 ? TimeSpan.FromSeconds(clipboardSeconds) : TimeSpan.FromSeconds(10);
    private const string IdentityLockTimeoutVariable = "OPENCLAW_TEST_DEVICE_IDENTITY_WAIT_TIMEOUT_SECONDS";
    private static readonly TimeSpan IdentityLockTimeout =
        int.TryParse(Environment.GetEnvironmentVariable(IdentityLockTimeoutVariable), out var identitySeconds)
            && identitySeconds > 0 ? TimeSpan.FromSeconds(identitySeconds) : TimeSpan.FromSeconds(30);

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task Diagnostics_ShowsTheActiveGatewayDeviceIdentity()
    {
        // Failure captures can contain the synthetic identity; do not write them to CI artifacts.
        using var screenshots = new EnvironmentScope("OPENCLAW_GATEWAY_FIXTURE_SCREENSHOTS", "0");
        const string secondName = "Fixture second gateway";
        const string missingName = "Fixture gateway without identity";
        string? firstName = null;
        string? firstId = null;
        string? firstPublicKey = null;
        string? firstIdentityPath = null;
        string? missingIdentityPath = null;
        string? secondId = null;
        string? secondPublicKey = null;
        await using var clipboard = ClipboardProofEnabled() ? new StaClipboard() : null;
        await WithAppAsync(async run =>
        {
            await OpenDiagnosticsIdentityAsync(run);
            var expected = ShortIdentity(firstId!);
            AutomationElement? activeIdText = null;
            AutomationElement? activeKeyText = null;
            await WaitUiAsync(run, () => (activeIdText = FindText(run, expected)) is not null
                || FindText(run, "Not found") is not null
                || FindText(run, "No device key file") is not null,
                "device identity value");
            Assert.True(activeIdText is not null,
                "Diagnostics must display the active Gateway's device ID, not the legacy file's status.");
            await WaitUiAsync(run, () => (activeKeyText = FindText(run, firstPublicKey!)) is not null,
                "active Gateway public key");
            await AssertIdentityCopyAsync(run, clipboard, "Device ID", firstId!);
            await AssertIdentityCopyAsync(run, clipboard, "Public key", firstPublicKey!);

            Assert.False(File.Exists(missingIdentityPath!));
            await SelectDiagnosticsGatewayAsync(run, missingName);
            await WaitUiAsync(run, () => FindText(run, "No device key file") is not null,
                "missing Gateway identity");
            await WaitForUnavailableIdentityAsync(run);
            Assert.False(File.Exists(missingIdentityPath!));

            await SelectDiagnosticsGatewayAsync(run, secondName);
            await WaitUiAsync(run, () => FindText(run, ShortIdentity(secondId!)) is not null
                && FindText(run, secondPublicKey!) is not null, "second Gateway identity");
            await AssertIdentityCopyAsync(run, clipboard, "Device ID", secondId!);
            await AssertIdentityCopyAsync(run, clipboard, "Public key", secondPublicKey!);

            await SelectDiagnosticsGatewayAsync(run, missingName);
            await WaitUiAsync(run, () => FindText(run, "No device key file") is not null,
                "missing Gateway selected before corrupt Gateway");
            File.WriteAllText(firstIdentityPath!, "{");
            await SelectDiagnosticsGatewayAsync(run, firstName!);
            await WaitUiAsync(run, () => FindText(run,
                    "Device identity could not be read. Open the diagnostics log for details.") is not null,
                "corrupt Gateway identity");
            await WaitForUnavailableIdentityAsync(run);
            Assert.Equal("{", File.ReadAllText(firstIdentityPath!));
        }, configureProfile: profile =>
        {
            var registry = new GatewayRegistry(profile.DataDirectory);
            registry.Load();
            var first = registry.GetActive()!;
            firstName = first.FriendlyName;
            var selected = new DeviceIdentity(registry.GetIdentityDirectory(profile.GatewayId));
            selected.Initialize();
            firstId = selected.DeviceId;
            firstPublicKey = StandardBase64(selected.PublicKeyBase64Url);
            firstIdentityPath = Path.Combine(registry.GetIdentityDirectory(profile.GatewayId), "device-key-ed25519.json");

            // A real legacy identity in the isolated root directory must not win.
            new DeviceIdentity(profile.DataDirectory).Initialize();

            var secondGatewayId = Guid.NewGuid().ToString();
            registry.AddOrUpdate(first with { Id = secondGatewayId, FriendlyName = secondName });
            var second = new DeviceIdentity(registry.GetIdentityDirectory(secondGatewayId));
            second.Initialize();
            secondId = second.DeviceId;
            secondPublicKey = StandardBase64(second.PublicKeyBase64Url);
            var missingGatewayId = Guid.NewGuid().ToString();
            missingIdentityPath = Path.Combine(registry.GetIdentityDirectory(missingGatewayId), "device-key-ed25519.json");
            registry.AddOrUpdate(first with
            {
                Id = missingGatewayId,
                FriendlyName = missingName,
                SharedGatewayToken = null
            });
            registry.Save();
        });
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    // Default runs prove busy and invalid identity display and recovery. Copy-failure
    // feedback and retry are proved only with the isolated clipboard opt-in.
    public async Task Diagnostics_RecoversFromBusyOrInvalidIdentity()
    {
        using var screenshots = new EnvironmentScope("OPENCLAW_GATEWAY_FIXTURE_SCREENSHOTS", "0");
        string? identityPath = null;
        string? deviceId = null;
        string? publicKey = null;
        await using var clipboard = ClipboardProofEnabled() ? new StaClipboard() : null;
        await WithAppAsync(async run =>
        {
            var disclosure = await OpenDiagnosticsIdentityAsync(run);
            await WaitUiAsync(run, () => FindText(run, ShortIdentity(deviceId!)) is not null,
                "offline Gateway identity");
            await AssertIdentityCopyAsync(run, clipboard, "Device ID", deviceId!);
            AutomationElement? deviceCard = null;
            await WaitUiAsync(run, () => (deviceCard = FindById(run, "DeviceIdCard")) is { Current.IsEnabled: true },
                "active device ID copy card");

            if (clipboard is not null)
            {
                Assert.True(await clipboard.InvokeAsync(() => OpenClipboard(IntPtr.Zero)),
                    "The fixture could not lock its clipboard.");
                try
                {
                    Invoke(deviceCard!);
                    await WaitUiAsync(run, () => FindById(run, "DiagnosticsCopyError") is { Current.IsOffscreen: false }
                        && FindText(run, "The clipboard is unavailable. Close any app holding the clipboard and try copying Device ID again.") is not null
                        && FindText(run, ShortIdentity(deviceId!)) is not null,
                        "clipboard failure explains clipboard recovery without blaming the identity");
                }
                finally
                {
                    Assert.True(await clipboard.InvokeAsync(CloseClipboard),
                        "The fixture could not release its clipboard lock.");
                }
                await AssertIdentityCopyAsync(run, clipboard, "Device ID", deviceId!);
                await WaitUiAsync(run, () => (deviceCard = FindById(run, "DeviceIdCard")) is { Current.IsEnabled: true },
                    "device ID copy card after clipboard recovery");
            }

            using var writerAcquired = new ManualResetEventSlim();
            using var releaseWriter = new ManualResetEventSlim();
            var writer = HoldIdentityWriterLock(identityPath!, writerAcquired, releaseWriter);
            try
            {
                Assert.True(writerAcquired.Wait(IdentityLockTimeout), "The identity writer did not acquire its lock.");
                var beforeBusyCopy = clipboard is null ? (ClipboardSnapshot?)null
                    : await CaptureOwnedClipboardAsync(run, clipboard, "clipboard before busy copy");
                if (clipboard is not null)
                    Invoke(deviceCard!);
                else
                    await ReopenDiagnosticsIdentityAsync(run, disclosure);
                await WaitUiAsync(run, () => FindById(run, "DeviceIdText")?.Current.Name == "Try again"
                    && FindById(run, "DeviceIdCard") is { Current.IsEnabled: true }
                    && FindById(run, "PublicKeyCard") is { Current.IsEnabled: true }
                    && (clipboard is null || FindById(run, "DiagnosticsCopyError") is { Current.IsOffscreen: false }),
                    "busy identity offers a visible copy retry");
                if (clipboard is not null)
                {
                    var afterBusyCopy = await CaptureOwnedClipboardAsync(run, clipboard, "clipboard after busy copy");
                    Assert.Equal(beforeBusyCopy!.Value.Sequence, afterBusyCopy.Sequence);
                    Assert.True(beforeBusyCopy.Value.Text == afterBusyCopy.Text,
                        "A busy identity must not change the fixture clipboard.");
                }
            }
            finally
            {
                releaseWriter.Set();
                await writer.WaitAsync(IdentityLockTimeout);
            }
            await WaitUiAsync(run, () => FindText(run, ShortIdentity(deviceId!)) is not null,
                "identity recovers automatically after the writer releases its lock");
            if (clipboard is not null)
            {
                await WaitUiAsync(run, () => FindText(run,
                    "Check the identity status. If it shows an error, resolve it and reopen the device identity section. Then try copying Device ID again.") is not null,
                    "copy failure explains how to retry");
                await AssertIdentityCopyAsync(run, clipboard, "Device ID", deviceId!);
                await WaitUiAsync(run, () => FindById(run, "DiagnosticsCopyError") is null or { Current.IsOffscreen: true },
                    "successful retry clears the previous copy failure");
            }
            await WaitUiAsync(run, () => (deviceCard = FindById(run, "DeviceIdCard")) is { Current.IsEnabled: true },
                "device ID copy card after retry");

            var originalIdentity = File.ReadAllText(identityPath!);
            var invalidIdentity = JsonNode.Parse(originalIdentity)!.AsObject();
            invalidIdentity["DeviceId"] = "not-a-device-id";
            File.WriteAllText(identityPath!, invalidIdentity.ToJsonString());
            var beforeCorruptCopy = clipboard is null ? (ClipboardSnapshot?)null
                : await CaptureOwnedClipboardAsync(run, clipboard, "clipboard before invalid identity copy");
            if (clipboard is not null)
                Invoke(deviceCard!);
            else
                await ReopenDiagnosticsIdentityAsync(run, disclosure);
            await WaitUiAsync(run, () => FindText(run,
                    "Device identity could not be read. Open the diagnostics log for details.") is not null,
                "identity corrupted while active");
            await WaitForUnavailableIdentityAsync(run);
            if (clipboard is not null)
            {
                await WaitUiAsync(run, () => FindById(run, "DiagnosticsCopyError") is { Current.IsOffscreen: false }
                    && FindText(run, "Copy failed") is not null
                    && FindText(run, "Check the identity status. If it shows an error, resolve it and reopen the device identity section. Then try copying Device ID again.") is not null,
                    "visible copy-time identity validation failure with retry guidance");
                var afterCorruptCopy = await CaptureOwnedClipboardAsync(run, clipboard, "clipboard after invalid identity copy");
                Assert.Equal(beforeCorruptCopy!.Value.Sequence, afterCorruptCopy.Sequence);
                Assert.True(beforeCorruptCopy.Value.Text == afterCorruptCopy.Text,
                    "An invalid identity must not change the fixture clipboard.");
                await DismissDiagnosticsCopyErrorAsync(run);
            }

            File.WriteAllText(identityPath!, originalIdentity);
            await ReopenDiagnosticsIdentityAsync(run, disclosure);
            await WaitUiAsync(run, () => FindText(run, ShortIdentity(deviceId!)) is not null,
                "repaired Gateway identity after reopening the disclosure");
            await AssertIdentityCopyAsync(run, clipboard, "Public key", publicKey!);
            Assert.Empty(run.Gateway.Requests);
        }, connectGateway: false, configureProfile: profile =>
        {
            var registry = new GatewayRegistry(profile.DataDirectory);
            registry.Load();
            var directory = registry.GetIdentityDirectory(profile.GatewayId);
            var identity = new DeviceIdentity(directory);
            identity.Initialize();
            deviceId = identity.DeviceId;
            publicKey = StandardBase64(identity.PublicKeyBase64Url);
            identityPath = Path.Combine(directory, "device-key-ed25519.json");
        });
    }

    private bool ClipboardProofEnabled()
    {
        var enabled = Environment.GetEnvironmentVariable("OPENCLAW_RUN_ISOLATED_CLIPBOARD_PROOF") == "1";
        if (enabled)
        {
            Assert.True(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true"
                && Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted",
                "Clipboard text proof requires an isolated GitHub-hosted runner.");
        }
        output.WriteLine(enabled
            ? "Verifying clipboard text on an isolated GitHub-hosted runner."
            : "Shared desktop: verifying identity display and disabled states only; no clipboard access or copy actions.");
        return enabled;
    }

    private static async Task<AutomationElement> OpenDiagnosticsIdentityAsync(GatewayFixtureRun run)
    {
        await run.InvokeAsync("app.navigate", new { page = "debug" });
        await WaitUiAsync(run, () => FindById(run, "DebugPageMarker") is not null,
            "Diagnostics page mounted");
        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.NameProperty, "Device identity"),
            new PropertyCondition(AutomationElement.IsExpandCollapsePatternAvailableProperty, true));
        AutomationElement? disclosure = null;
        await WaitUiAsync(run, () => (disclosure = FindInApp(run, condition)) is not null,
            "device identity disclosure");
        ((ExpandCollapsePattern)disclosure!.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        return disclosure;
    }

    private static string ShortIdentity(string id) => $"{id[..16]}…{id[^6..]}";

    private static async Task ReopenDiagnosticsIdentityAsync(GatewayFixtureRun run, AutomationElement disclosure)
    {
        var expander = (ExpandCollapsePattern)disclosure.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expander.Collapse();
        await WaitUiAsync(run, () => expander.Current.ExpandCollapseState == ExpandCollapseState.Collapsed,
            "device identity disclosure collapsed");
        expander.Expand();
    }

    private static string StandardBase64(string value)
    {
        var standard = value.Replace('-', '+').Replace('_', '/');
        return Convert.ToBase64String(Convert.FromBase64String(standard.PadRight((standard.Length + 3) / 4 * 4, '=')));
    }

    private static Task HoldIdentityWriterLock(
        string identityPath, ManualResetEventSlim acquired, ManualResetEventSlim release)
    {
        var path = Path.GetFullPath(identityPath);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        var name = OperatingSystem.IsWindows()
            ? $@"Local\OpenClaw.DeviceIdentity.{hash}"
            : $"OpenClaw.DeviceIdentity.{hash}";
        return Task.Factory.StartNew(() =>
        {
            using var mutex = new Mutex(false, name);
            if (!mutex.WaitOne(IdentityLockTimeout))
                throw new TimeoutException("The identity writer lock was not acquired.");
            try
            {
                acquired.Set();
                if (!release.Wait(IdentityLockTimeout))
                    throw new TimeoutException("The identity writer lock was not released.");
            }
            finally { mutex.ReleaseMutex(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static async Task DismissDiagnosticsCopyErrorAsync(GatewayFixtureRun run)
    {
        AutomationElement? error = null;
        await WaitUiAsync(run, () => (error = FindById(run, "DiagnosticsCopyError")) is { Current.IsOffscreen: false }
            && FindText(run, "Copy failed") is not null, "copy failure remains visible until dismissed");
        AutomationElement? close = null;
        await WaitUiAsync(run, () => (close = error!.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))) is not null,
            "copy failure dismiss button");
        Invoke(close!);
        await WaitUiAsync(run, () => FindById(run, "DiagnosticsCopyError") is null or { Current.IsOffscreen: true },
            "user dismisses copy failure");
    }

    private static async Task SelectDiagnosticsGatewayAsync(GatewayFixtureRun run, string name)
    {
        Invoke(await WaitForElementByIdAsync(run, "SettingsOwner", "Settings account menu"));
        var gatewayMenu = await WaitForElementByIdAsync(run, "WorkspaceOwnerGateway", "Gateway selection menu");
        ((ExpandCollapsePattern)gatewayMenu.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AutomationElement? target = null;
        await WaitUiAsync(run, () =>
        {
            target = Enumerable.Range(0, 3).Select(index => FindById(run, $"WorkspaceOwnerGateway_{index}"))
                .FirstOrDefault(item => item?.Current.Name == name);
            return target is not null;
        }, $"saved Gateway {name}");
        Invoke(target!);
    }

    private static async Task AssertIdentityCopyAsync(
        GatewayFixtureRun run, StaClipboard? clipboard, string cardName, string expected)
    {
        AutomationElement? card = null;
        await WaitUiAsync(run, () => (card = FindButton(run, cardName)) is { Current.IsEnabled: true },
            $"{cardName} copy card");
        if (clipboard is null)
            return;

        var previousSequence = GetClipboardSequenceNumber();
        Invoke(card!);
        await WaitUiAsync(run, () => FindText(run, $"{cardName} copied to clipboard.") is not null,
            $"{cardName} copy confirmation");
        await AssertOwnedClipboardAsync(run, clipboard, previousSequence, cardName, expected);
    }

    private static async Task AssertOwnedClipboardAsync(
        GatewayFixtureRun run, StaClipboard clipboard, uint previousSequence, string cardName, string expected)
    {
        var snapshot = await CaptureOwnedClipboardAsync(run, clipboard,
            $"synthetic {cardName} clipboard update owned by the fixture app", previousSequence);
        Assert.True(snapshot.Text == expected,
            $"Copying {cardName} must produce the current synthetic identity.");
    }

    private static async Task<ClipboardSnapshot> CaptureOwnedClipboardAsync(
        GatewayFixtureRun run, StaClipboard clipboard, string description, uint? previousSequence = null)
    {
        ClipboardSnapshot? snapshot = null;
        await run.WaitForAsync(async () =>
        {
            snapshot = await clipboard.InvokeAsync(() => ReadOwnedClipboard(run.AppProcessId));
            return snapshot is { } current && (!previousSequence.HasValue || current.Sequence != previousSequence.Value);
        }, description);
        return snapshot ?? throw new InvalidOperationException("The fixture-owned clipboard was not captured.");
    }

    private readonly record struct ClipboardSnapshot(uint Sequence, string Text);

    private static ClipboardSnapshot? ReadOwnedClipboard(int appProcessId)
    {
        if (!OpenClipboard(IntPtr.Zero))
            return null;
        try
        {
            var owner = GetClipboardOwner();
            if (owner == IntPtr.Zero
                || GetWindowThreadProcessId(owner, out var processId) == 0
                || processId != (uint)appProcessId)
                return null;

            var data = GetClipboardData(13); // CF_UNICODETEXT
            if (data == IntPtr.Zero)
                throw new InvalidOperationException("The fixture-owned clipboard does not contain Unicode text.");
            // Delayed rendering may advance the sequence only when the data is requested.
            var sequence = GetClipboardSequenceNumber();
            if (sequence == 0)
                return null;
            var text = GlobalLock(data);
            if (text == IntPtr.Zero)
                throw new InvalidOperationException("The fixture-owned clipboard text could not be locked.");
            try { return new ClipboardSnapshot(sequence, Marshal.PtrToStringUni(text) ?? string.Empty); }
            finally { GlobalUnlock(data); }
        }
        finally
        {
            if (!CloseClipboard())
                throw new InvalidOperationException("The clipboard could not be closed.");
        }
    }

    private static Task WaitForUnavailableIdentityAsync(GatewayFixtureRun run) =>
        WaitUiAsync(run, () => FindById(run, "DeviceIdCard") is { Current.IsEnabled: false }
            && FindById(run, "PublicKeyCard") is { Current.IsEnabled: false },
            "identity copy cards disabled");

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr memory);

    // Keep clipboard reads on a live STA while the separate app owns the data.
    private sealed class StaClipboard : IAsyncDisposable
    {
        private readonly TaskCompletionSource<System.Windows.Forms.Control> _ready =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StaClipboard()
        {
            var thread = new Thread(() =>
            {
                try
                {
                    using var control = new System.Windows.Forms.Control();
                    _ = control.Handle;
                    _ready.SetResult(control);
                    System.Windows.Forms.Application.Run();
                    _stopped.SetResult();
                }
                catch (Exception ex)
                {
                    _ready.TrySetException(ex);
                    _stopped.TrySetException(ex);
                }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        public async Task<T> InvokeAsync<T>(Func<T> action)
        {
            var control = await _ready.Task.WaitAsync(ClipboardTimeout);
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            control.BeginInvoke((Action)(() =>
            {
                try { result.SetResult(action()); }
                catch (Exception ex) { result.SetException(ex); }
            }));
            return await result.Task.WaitAsync(ClipboardTimeout);
        }

        public async ValueTask DisposeAsync()
        {
            var control = await _ready.Task.WaitAsync(ClipboardTimeout);
            control.BeginInvoke((Action)System.Windows.Forms.Application.ExitThread);
            await _stopped.Task.WaitAsync(ClipboardTimeout);
        }
    }
}
