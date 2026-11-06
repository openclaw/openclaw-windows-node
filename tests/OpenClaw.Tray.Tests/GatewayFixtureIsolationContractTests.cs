using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OpenClaw.Tray.Tests;

/// <summary>
/// Guard only the WinUI/OS adapter entrypoints not compiled by Tray.Tests.
/// Retirement condition: replace each source guard when that adapter has an
/// injected runtime and can be executed without reaching the real host.
/// </summary>
public sealed class GatewayFixtureIsolationContractTests
{
    [Fact]
    public void TrayBuild_AdvertisesUnconditionalFixtureIsolationVersion()
    {
        var project = XDocument.Parse(ReadTraySource("OpenClaw.Tray.WinUI.csproj"));
        var marker = Assert.Single(project.Descendants("RuntimeHostConfigurationOption"),
            option => (string?)option.Attribute("Include") == "OpenClaw.GatewayFixtureIsolationVersion");

        Assert.Equal("1", (string?)marker.Attribute("Value"));
        Assert.All(marker.AncestorsAndSelf(), element => Assert.Null(element.Attribute("Condition")));
    }

    [Fact]
    public void StartupAutostartReconciliationSkipsFixtureHostAccess()
    {
        var body = BodyAfter(ReadTraySource("App.xaml.cs"), "private async Task ReconcileAutoStartOnStartupAsync()");
        var guard = body.IndexOf("GatewayFixtureIsolation.IsEnabled", StringComparison.Ordinal);
        var hostCall = body.IndexOf("AutoStartManager.ReconcileAutoStartAsync", StringComparison.Ordinal);
        Assert.True(guard >= 0 && hostCall > guard);
        Assert.Contains("return;", body[guard..hostCall]);
    }

    [Fact]
    public void App_ValidatesFixtureBeforeStartupSideEffects()
    {
        var body = BodyAfter(ReadTraySource("App.xaml.cs"), "public App()");

        Assert.StartsWith("_ = GatewayFixtureIsolation.Get();", body);
        Assert.True(body.IndexOf("GatewayFixtureIsolation.Get()", StringComparison.Ordinal) <
            body.IndexOf("WaitForRestartSourceIfRequested(", StringComparison.Ordinal));
        Assert.True(body.IndexOf("GatewayFixtureIsolation.Get()", StringComparison.Ordinal) <
            body.IndexOf("s_runMarker.MarkStarted()", StringComparison.Ordinal));
    }

    [Fact]
    public void WslKeepalive_GuardsBothStartAndStaleCleanupBeforeSettingsOrHostAccess()
    {
        var body = BodyAfter(ReadTraySource("Services", "WslGatewayKeepAliveService.cs"),
            "public async Task TryEnsureAsync()");

        Assert.StartsWith("if (GatewayFixtureIsolation.IsEnabled)", body);
        var guardedPrefix = body[..body.IndexOf("try", StringComparison.Ordinal)];
        Assert.Contains("return;", guardedPrefix);
        Assert.DoesNotContain("_getSettings()", guardedPrefix);
        Assert.DoesNotContain("_getRegistry()", guardedPrefix);
        Assert.DoesNotContain("StopStaleLocalGatewayKeepAliveAsync()", guardedPrefix);
        Assert.DoesNotContain("Process.", guardedPrefix);
        Assert.Contains("await StopStaleLocalGatewayKeepAliveAsync();", body);
    }

    [Theory]
    [InlineData("public static void SetAutoStart(bool enable)")]
    [InlineData("public static Task SetAutoStartAsync(bool enable)")]
    [InlineData("public static Task<bool> ReconcileAutoStartAsync(bool configured)")]
    [InlineData("private static void SetUnpackagedAutoStart(bool enable)")]
    [InlineData("private static async Task SetPackagedAutoStartAsync(bool enable)")]
    public void AutoStart_MutationEntrypointsRejectFixtureBeforeWindowsAccess(string signature)
    {
        var body = BodyAfter(ReadTraySource("Services", "AutoStartManager.cs"), signature);

        // In particular this must be outside the unpackaged best-effort catch:
        // swallowing the refusal would make an installed-registration no-op look successful.
        Assert.StartsWith("ThrowIfFixtureMutation();", body);
    }

    [Fact]
    public void ReconcileAutoStartAsync_RunsUnpackagedWorkOffTheCaller()
    {
        var body = BodyAfter(ReadTraySource("Services", "AutoStartManager.cs"),
            "public static Task<bool> ReconcileAutoStartAsync(bool configured)");
        var packaged = body.IndexOf("return AutoStartReconciliation.ReconcileAsync(", StringComparison.Ordinal);
        Assert.True(packaged > 0);
        var unpackaged = body[..packaged];

        Assert.StartsWith("ThrowIfFixtureMutation();", unpackaged);
        Assert.Contains("return Task.Run(() => SetupStartupPolicy.ReconcileUnpackaged(", unpackaged);
        Assert.Contains("() => InstallerStartupShortcut.Remove(StartupDirectory, AppIdentity.DisplayName)", unpackaged);
        // A shortcut that survives removal must not turn a saved Off into On at launch.
        Assert.DoesNotContain("InstallerStartupShortcut.Exists(", unpackaged);
        Assert.DoesNotContain("Task.FromResult(SetupStartupPolicy.ReconcileUnpackaged(", unpackaged);
        Assert.DoesNotContain("IsAutoStartEnabled));", unpackaged);
    }

    [Fact]
    public void AutoStart_RefusalIsLoggedAndRethrown_NotConvertedToSuccess()
    {
        var body = BodyAfter(ReadTraySource("Services", "AutoStartManager.cs"),
            "private static void ThrowIfFixtureMutation()");
        body = body[..body.IndexOf("private static void SetUnpackagedAutoStart", StringComparison.Ordinal)];

        Assert.Contains("AutoStartReconciliation.ThrowIfFixtureMutation();", body);
        Assert.Contains("catch (AutoStartRefusedException ex)", body);
        Assert.Contains("Logger.Warn(ex.Message);", body);
        Assert.Contains("throw;", body);
    }

    [Fact]
    public void UnpackagedDisable_DoesNotClaimSuccessWhileTheLogonTaskRemains()
    {
        var body = BodyAfter(ReadTraySource("Services", "AutoStartManager.cs"),
            "private static void SetUnpackagedAutoStart(bool enable)");
        var disable = body[body.IndexOf("DeleteRunKey();", StringComparison.Ordinal)..];

        Assert.Contains("WindowsStartupTaskRegistration.Exists(taskName)", disable);
        Assert.Contains("WindowsStartupTaskRegistration.Unregister(taskName)", disable);
        Assert.Contains("refusal = new AutoStartRefusedException(", disable);
        var success = disable.IndexOf("Auto-start disabled", StringComparison.Ordinal);
        var refusal = disable.IndexOf("refusal = new AutoStartRefusedException(", StringComparison.Ordinal);
        Assert.True(refusal >= 0 && success > refusal, "Success is logged only after the task and Run value are gone.");
        var remove = body.IndexOf("InstallerStartupShortcut.Remove(", StringComparison.Ordinal);
        var report = body.IndexOf("throw refusal;", StringComparison.Ordinal);
        Assert.True(remove >= 0 && report > remove, "Shortcut removal still runs before the refusal is reported.");
        Assert.DoesNotContain("catch (AutoStartRefusedException)", body);
    }

    [Fact]
    public void AutoStart_FixtureRollbackAvoidsInstalledRegistrationReads()
    {
        var body = BodyAfter(ReadTraySource("Services", "AutoStartManager.cs"),
            "public static Task<bool> ResolveAutoStartAfterFailedChangeAsync(bool requested, Exception failure)");

        Assert.StartsWith("if (GatewayFixtureIsolation.IsEnabled)", body);
        Assert.Contains("return Task.FromResult(false);",
            body[..body.IndexOf("PackageHelper.IsPackaged", StringComparison.Ordinal)]);
    }

    [Fact]
    public void ToastBoundaries_DoNotInitializeInstalledRegistrationInFixtureMode()
    {
        Assert.Matches(
            @"if \(!GatewayFixtureIsolation\.IsEnabled && !AppIdentity\.IsIsolated\)\s+ToastNotificationManagerCompat\.OnActivated \+= OnToastActivated;",
            ReadTraySource("App.xaml.cs"));
        Assert.Matches(
            @"if \(!GatewayFixtureIsolation\.IsEnabled && !AppIdentity\.IsIsolated\)\s+ToastNotificationManagerCompat\.OnActivated -= OnToastActivated;",
            ReadTraySource("App.AppShutdownCoordinator.cs"));
        var body = BodyAfter(ReadTraySource("Services", "ToastService.cs"),
            "public void ShowToast(ToastContentBuilder builder, string? toastTag = null, string? deviceId = null)");
        Assert.StartsWith("if (GatewayFixtureIsolation.IsEnabled)", body);
        Assert.Contains("return;", body[..body.IndexOf("ShouldShowToast(", StringComparison.Ordinal)]);
    }

    [Fact]
    public void ChatOriginModal_AwaitsSelectorFromRetainedWindowBeforeExpansion()
    {
        var source = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "tests", "OpenClaw.Tray.UITests", "GatewayFixtureSettingsModalUiTests.cs"));

        Assert.DoesNotContain("FindById(run, \"WorkspaceAssistantSelector\")!", source);
        Assert.Matches(
            @"var (?<selector>\w+) = await WaitForModalAssistantSelectorAsync\(run, window\);\s*" +
            @"\(\(ExpandCollapsePattern\)\k<selector>\.GetCurrentPattern\(ExpandCollapsePattern\.Pattern\)\)\.Expand\(\);",
            source);
        var admission = BodyAfter(source,
            "private static async Task<AutomationElement> WaitForModalAssistantSelectorAsync(");
        admission = admission[..admission.IndexOf("[GatewayFixtureUiTheory]", StringComparison.Ordinal)];
        Assert.Contains("await WaitUiAsync(run,", admission);
        Assert.Contains("window.FindFirst(TreeScope.Descendants,", admission);
        Assert.DoesNotContain("FindById(", admission);
    }

    private static string ReadTraySource(params string[] parts) =>
        File.ReadAllText(Path.Combine(
            [TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", .. parts]));

    private static string BodyAfter(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing guarded adapter: {signature}");
        var body = source[(source.IndexOf('{', start) + 1)..];
        return Regex.Replace(body, @"//[^\r\n]*", string.Empty).TrimStart();
    }
}
