using OpenClaw.Connection;
using OpenClaw.Connection.NativeGateway;
using OpenClaw.Shared;
using OpenClawTray.Pages;
using OpenClawTray.Services;
using System.Xml.Linq;

namespace OpenClaw.Tray.Tests;

public sealed class ConnectionPageProtocolCompatibilityTests
{
    [Theory]
    [InlineData(
        GatewayProtocolCompatibilityState.GatewayTooOld,
        2,
        "ConnectionPage_ProtocolGatewayUpdateRequired",
        "ConnectionPage_ProtocolGatewayUpdateDetail")]
    [InlineData(
        GatewayProtocolCompatibilityState.GatewayTooNew,
        5,
        "ConnectionPage_ProtocolWindowsUpdateRequired",
        "ConnectionPage_ProtocolWindowsUpdateDetail")]
    [InlineData(
        GatewayProtocolCompatibilityState.Mismatch,
        null,
        "ConnectionPage_ProtocolUnknownMismatch",
        null)]
    public void ProtocolMismatch_ProjectsDirectionalLocalizedRecoveryWithManualActions(
        GatewayProtocolCompatibilityState state,
        int? expectedProtocol,
        string expectedHeaderKey,
        string? expectedDetailKey)
    {
        var compatibility = new GatewayProtocolCompatibility
        {
            State = state,
            GatewayExpectedProtocol = expectedProtocol,
            Retryable = false
        };
        var snapshot = new GatewayConnectionSnapshot
        {
            OverallState = OverallConnectionState.Error,
            OperatorState = RoleConnectionState.Error,
            OperatorErrorKind = GatewayErrorKind.ProtocolMismatch,
            OperatorProtocolCompatibility = compatibility,
            ProtocolCompatibility = compatibility,
            ProtocolCompatibilityRole = GatewayProtocolCompatibilityRole.Operator,
            GatewayId = "gw-1",
            GatewayUrl = "wss://gateway.example"
        };

        var plan = ConnectionPagePlan.Build(
            snapshot,
            new GatewayRecord { Id = "gw-1", Url = "wss://gateway.example" },
            self: null,
            settings: null,
            savedGatewayCount: 1);

        Assert.Equal(ConnectionPageMode.Recovery, plan.Mode);
        Assert.Equal(RecoveryCategory.ProtocolMismatch, plan.Recovery);
        Assert.Equal(expectedHeaderKey, plan.StripHeadlineResourceKey);
        Assert.Equal(expectedDetailKey, plan.StripSubResourceKey);
        Assert.Equal(expectedHeaderKey, plan.RecoveryHeaderResourceKey);
        Assert.Equal(
            expectedDetailKey is null ? [] : [expectedDetailKey],
            plan.RecoveryBulletResourceKeys);
        Assert.Equal(expectedProtocol, plan.ProtocolExpectedVersion);
        Assert.Equal(3, plan.ProtocolMinimumVersion);
        Assert.Equal(4, plan.ProtocolMaximumVersion);
        Assert.Equal(4, plan.ProtocolCurrentVersion);
        Assert.Equal(ConnectionPrimaryAction.None, plan.StripPrimaryAction);
        Assert.Null(plan.StripPrimaryLabel);
        Assert.True(plan.AllowConnectionToggle);
    }

    [Fact]
    public void NodeOnlyProtocolMismatch_PreservesConnectedOperatorWithoutRetry()
    {
        var settingsDirectory = Path.Combine(
            Path.GetTempPath(),
            "OpenClawTrayTests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsManager(settingsDirectory)
            {
                EnableNodeMode = true
            };
            var compatibility = new GatewayProtocolCompatibility
            {
                State = GatewayProtocolCompatibilityState.GatewayTooNew,
                GatewayExpectedProtocol = 5,
                Retryable = false
            };
            var snapshot = new GatewayConnectionSnapshot
            {
                OverallState = OverallConnectionState.Degraded,
                OperatorState = RoleConnectionState.Connected,
                NodeConnectionIntended = true,
                NodeState = RoleConnectionState.Error,
                NodeErrorKind = GatewayErrorKind.ProtocolMismatch,
                OperatorProtocolCompatibility = GatewayProtocolCompatibility.Compatible(4),
                NodeProtocolCompatibility = compatibility,
                ProtocolCompatibility = compatibility,
                ProtocolCompatibilityRole = GatewayProtocolCompatibilityRole.Node,
                GatewayId = "gw-1",
                GatewayUrl = "wss://gateway.example"
            };

            var plan = ConnectionPagePlan.Build(
                snapshot,
                new GatewayRecord { Id = "gw-1", Url = "wss://gateway.example" },
                self: null,
                settings,
                savedGatewayCount: 1);

            Assert.Equal(ConnectionPageMode.Cockpit, plan.Mode);
            Assert.Equal(OperatorCardState.Active, plan.OperatorCard);
            Assert.Equal(NodeCardState.OnNodeError, plan.NodeCard);
            Assert.Equal(
                "ConnectionPage_ProtocolWindowsUpdateRequired",
                plan.StripHeadlineResourceKey);
            Assert.Equal(
                "ConnectionPage_ProtocolWindowsUpdateDetail",
                plan.StripSubResourceKey);
            Assert.Equal(
                "ConnectionPage_ProtocolWindowsUpdateDetail",
                plan.NodeErrorDetailResourceKey);
            Assert.Equal(5, plan.ProtocolExpectedVersion);
            Assert.Equal(ConnectionPrimaryAction.None, plan.StripPrimaryAction);
            Assert.Null(plan.StripPrimaryLabel);
            Assert.True(plan.AllowConnectionToggle);
        }
        finally
        {
            if (Directory.Exists(settingsDirectory))
                Directory.Delete(settingsDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData("older", "repair", "ConnectionPage_GatewayMaintenanceOlder", true)]
    [InlineData("newer", "upgrade", "ConnectionPage_GatewayMaintenanceNewer", true)]
    [InlineData("older", "repair", "ConnectionPage_GatewayMaintenanceOlder", false)]
    [InlineData("unknown", "diagnostics", "ConnectionPage_GatewayMaintenanceDiagnostics", true)]
    [InlineData("unknown", "diagnostics", "ConnectionPage_GatewayMaintenanceDiagnostics", false)]
    [InlineData("older", "diagnostics", "ConnectionPage_GatewayMaintenanceDiagnostics", true)]
    public async Task GatewayMaintenance_ProjectsTypedRecoveryGuidance(
        string direction, string action, string expectedBulletKey, bool supportsPassive)
    {
        var package = new NativeGatewayPackage("OpenClaw.Gateway_123456789abcd", "1.0", "openclaw.exe", "clawctl.exe");
        var integration = new Dictionary<string, object> { ["kind"] = "isolated-session", ["version"] = 1 };
        if (supportsPassive)
            integration["gatewayRecovery"] = new { version = 1, passiveStatus = true, repairOperations = false };
        var client = new NativeGatewayPackageClient((_, _, _) => Task.FromResult(new NativeGatewayCommandResult(1,
            System.Text.Json.JsonSerializer.Serialize(new
            {
                ok = false, schemaVersion = 1, command = "gateway-service status", integration,
                gateway = new { state = "stopped", maintenance = new { version = 1, direction, action,
                    stores = new[] { new { kind = "agent", foundVersion = direction == "newer" ? 45 : 1, supportedVersion = 44 } } } }
            }))));
        var error = await Assert.ThrowsAsync<NativeGatewayMaintenanceException>(() => client.StatusAsync(package, default));
        var maintenance = error.Maintenance;
        var capabilities = error.RecoveryCapabilities;
        var snapshot = new GatewayConnectionSnapshot
        {
            OverallState = OverallConnectionState.Error,
            OperatorState = RoleConnectionState.Error,
            OperatorError = "unsafe-path-must-not-be-rendered",
            GatewayMaintenance = maintenance,
            GatewayRecoveryCapabilities = capabilities,
            GatewayId = "gw-1",
            GatewayUrl = "wss://gateway.example"
        };

        var plan = ConnectionPagePlan.Build(
            snapshot,
            new GatewayRecord { Id = "gw-1", Url = "wss://gateway.example" },
            self: null,
            settings: null,
            savedGatewayCount: 1);

        Assert.Equal(ConnectionPageMode.Recovery, plan.Mode);
        Assert.Equal(RecoveryCategory.GatewayMaintenance, plan.Recovery);
        Assert.Equal("ConnectionPage_GatewayMaintenanceHeadline", plan.StripHeadlineResourceKey);
        Assert.Equal("ConnectionPage_GatewayMaintenanceStripSub", plan.StripSubResourceKey);
        Assert.Equal("ConnectionPage_GatewayMaintenanceHeader", plan.RecoveryHeaderResourceKey);
        Assert.Equal(new[] { expectedBulletKey }, plan.RecoveryBulletResourceKeys);
        Assert.Same(maintenance, plan.GatewayMaintenance);
        Assert.Same(capabilities, plan.GatewayRecoveryCapabilities);
        Assert.Equal("gw-1", plan.RelevantGatewayId);
        Assert.Null(plan.RecoveryDetail);
        Assert.Equal(supportsPassive, plan.CanCheckGatewayRecords);
    }

    [Fact]
    public void RegistrySwitchDoesNotShowThePreviousGatewaysMaintenanceOrHostCheck()
    {
        var previous = new GatewayConnectionSnapshot
        {
            OverallState = OverallConnectionState.Error,
            GatewayId = "old",
            GatewayMaintenance = new("newer", [new("agent", 44, 1)], "upgrade"),
            GatewayRecoveryCapabilities = new(1, true, "1.0"),
        };
        var selected = new GatewayRecord { Id = "new", Url = "wss://new.example" };
        var plan = ConnectionPagePlan.Build(previous, selected, null, null, 2);
        Assert.NotEqual(RecoveryCategory.GatewayMaintenance, plan.Recovery);
        Assert.False(plan.CanCheckGatewayRecords);
        Assert.Null(plan.GatewayMaintenance);
    }

    [Theory]
    [InlineData(0, "records-only", "recorded", "not-recorded", null, "GatewayRecordsNone", null)]
    [InlineData(0, "records-only", "recorded", "launch-recorded", true, "GatewayRecordsLaunch", "GatewayRecordsAutoOn")]
    [InlineData(0, "records-only", "recorded", "last-observed", false, "GatewayRecordsPrevious", "GatewayRecordsAutoOff")]
    [InlineData(1, "setup-required", "not-configured", "unknown", null, "GatewayRecordsSetup", null)]
    [InlineData(1, "lifecycle-busy", "unknown", "unknown", null, "GatewayRecordsBusy", null)]
    [InlineData(1, "target-changed", "recorded", "unknown", null, "GatewayRecordsChanged", null)]
    [InlineData(1, "host-record-unreadable", "recorded", "unknown", null, "GatewayRecordsUnreadable", null)]
    public async Task PassiveHostRecords_ProjectOnlySavedFactsAndInspectionLimits(int exitCode, string reason,
        string sessionState, string gatewayState, bool? expectedRunning, string statusKey, string? preferenceKey)
    {
        // The external command is the fixture boundary; parsing and presentation both use production code.
        var package = new NativeGatewayPackage("OpenClaw.Gateway_123456789abcd", "1.0", "openclaw.exe", "clawctl.exe");
        var client = new NativeGatewayPackageClient((_, args, _) =>
        {
            Assert.Equal(["status", "--passive", "--json"], args);
            return Task.FromResult(new NativeGatewayCommandResult(exitCode, System.Text.Json.JsonSerializer.Serialize(new
            {
                ok = exitCode == 0, schemaVersion = 1, command = "status",
                integration = new { kind = "isolated-session", version = 1,
                    gatewayRecovery = new { version = 1, repairOperations = false, passiveStatus = true, artifactPreparation = true } },
                host = new { version = 1, observation = "cannot-inspect", sessionState, gatewayState, expectedRunning, reason }
            })));
        });

        var projection = ConnectionPagePlan.ProjectNativeGatewayRecoveryStatus(await client.GetPassiveRecoveryStatusAsync(package, default));
        Assert.Equal("ConnectionPage_" + statusKey, projection.StatusKey);
        Assert.Equal(preferenceKey is null ? null : "ConnectionPage_" + preferenceKey, projection.PreferenceKey);
    }

    [Fact]
    public void ConnectionPageApplicator_UsesPlanToShowManualRecoveryActions()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var xaml = File.ReadAllText(Path.Combine(
            root,
            "src",
            "OpenClaw.Tray.WinUI",
            "Pages",
            "ConnectionPage.xaml"));
        var codeBehind = File.ReadAllText(Path.Combine(
            root,
            "src",
            "OpenClaw.Tray.WinUI",
            "Pages",
            "ConnectionPage.xaml.cs"));

        Assert.Contains("x:Name=\"RecoveryConnectionActions\"", xaml);
        Assert.Contains(
            "RecoveryConnectionActions.Visibility = plan.AllowConnectionToggle",
            codeBehind);
        Assert.Contains(
            "_currentPlan?.AllowConnectionToggle ?? true",
            codeBehind);
        Assert.Contains("plan.ProtocolMinimumVersion", codeBehind);
        Assert.Contains("plan.ProtocolMaximumVersion", codeBehind);
        Assert.Contains("plan.ProtocolCurrentVersion", codeBehind);
    }

    [Fact]
    public void LocalizedProtocolCopy_UsesExpectedRangeAndCurrentPlaceholders()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        foreach (var locale in new[] { "en-us", "fr-fr", "nl-nl", "zh-cn", "zh-tw", "pt-br", "ru-ru" })
        {
            var document = XDocument.Load(Path.Combine(
                root,
                "src",
                "OpenClaw.Tray.WinUI",
                "Strings",
                locale,
                "Resources.resw"));
            var gatewayUpdate = GetResourceValue(
                document,
                "ConnectionPage_ProtocolGatewayUpdateDetail");
            var windowsUpdate = GetResourceValue(
                document,
                "ConnectionPage_ProtocolWindowsUpdateDetail");

            Assert.Contains("{0}", gatewayUpdate);
            Assert.Contains("{1}", gatewayUpdate);
            Assert.Contains("{2}", gatewayUpdate);
            Assert.Contains("{3}", gatewayUpdate);
            Assert.DoesNotContain("v4", gatewayUpdate, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("{0}", windowsUpdate);
            Assert.Contains("{1}", windowsUpdate);
            Assert.Contains("{2}", windowsUpdate);
            Assert.Contains("{3}", windowsUpdate);
            Assert.DoesNotContain("v4", windowsUpdate, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void GatewayMaintenanceAndRecoveryCopy_IsPresentInEverySupportedLocale()
    {
        var keys = new[]
        {
            "ConnectionPage_GatewayMaintenanceHeadline",
            "ConnectionPage_GatewayMaintenanceStripSub",
            "ConnectionPage_GatewayMaintenanceHeader",
            "ConnectionPage_GatewayMaintenanceOlder",
            "ConnectionPage_GatewayMaintenanceNewer",
            "ConnectionPage_GatewayMaintenanceUnknown",
            "ConnectionPage_GatewayMaintenanceDiagnostics",
            "ConnectionPage_GatewayRecoveryCheckStatus.Content",
            "ConnectionPage_GatewayRecordsReady",
            "ConnectionPage_GatewayRecordsUnsupported",
            "ConnectionPage_GatewayRecordsNone",
            "ConnectionPage_GatewayRecordsLaunch",
            "ConnectionPage_GatewayRecordsPrevious",
            "ConnectionPage_GatewayRecordsBusy",
            "ConnectionPage_GatewayRecordsSetup",
            "ConnectionPage_GatewayRecordsChanged",
            "ConnectionPage_GatewayRecordsUnreadable",
            "ConnectionPage_GatewayRecordsUnavailable",
            "ConnectionPage_GatewayRecordsAutoOn",
            "ConnectionPage_GatewayRecordsAutoOff",
        };
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var english = XDocument.Load(Path.Combine(
            root,
            "src",
            "OpenClaw.Tray.WinUI",
            "Strings",
            "en-us",
            "Resources.resw"));
        var olderGuidance = GetResourceValue(english, "ConnectionPage_GatewayMaintenanceOlder");
        Assert.Contains("stored data schema is older", olderGuidance, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("package is older than the stored data schema", olderGuidance, StringComparison.OrdinalIgnoreCase);

        foreach (var locale in new[] { "en-us", "fr-fr", "nl-nl", "zh-cn", "zh-tw", "pt-br", "ru-ru" })
        {
            var document = XDocument.Load(Path.Combine(
                root,
                "src",
                "OpenClaw.Tray.WinUI",
                "Strings",
                locale,
                "Resources.resw"));

            foreach (var key in keys)
                Assert.False(string.IsNullOrWhiteSpace(GetResourceValue(document, key)), $"{locale} is missing {key}");
            foreach (var diagnosticGuidance in new[]
            {
                "ConnectionPage_GatewayMaintenanceDiagnostics",
                "ConnectionPage_GatewayRecordsUnreadable",
                "ConnectionPage_GatewayRecordsUnavailable",
            })
                Assert.Contains("clawctl collect-logs", GetResourceValue(document, diagnosticGuidance), StringComparison.Ordinal);
        }
    }

    private static string GetResourceValue(XDocument document, string key) =>
        document.Root!
            .Elements("data")
            .Single(element => string.Equals(
                (string?)element.Attribute("name"),
                key,
                StringComparison.Ordinal))
            .Element("value")!
            .Value;
}
