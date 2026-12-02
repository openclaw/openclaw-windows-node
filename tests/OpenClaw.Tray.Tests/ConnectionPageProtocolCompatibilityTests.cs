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
    [InlineData("older", "repair", "ConnectionPage_GatewayMaintenanceOlder", true, true)]
    [InlineData("newer", "upgrade", "ConnectionPage_GatewayMaintenanceNewer", false, true)]
    [InlineData("older", "repair", "ConnectionPage_GatewayMaintenanceOlder", false, false)]
    [InlineData("unknown", "diagnostics", "ConnectionPage_GatewayMaintenanceDiagnostics", false, true)]
    public void GatewayMaintenance_ProjectsTypedRecoveryGuidance(
        string direction,
        string action,
        string expectedBulletKey,
        bool supportsRepair,
        bool repairCapabilityAdvertised)
    {
        var maintenance = new NativeGatewayMaintenanceNotice(
            direction,
            [new NativeGatewayMaintenanceStore("agent", 1, 44)],
            action);
        var capabilities = new NativeGatewayRecoveryCapabilities(
            1,
            RepairOperations: repairCapabilityAdvertised,
            PassiveStatus: true,
            ArtifactPreparation: true,
            DoctorUpdatePhaseProtocol: repairCapabilityAdvertised ? 1 : null)
        {
            PackageVersion = "1.0.0"
        };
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
        Assert.Equal(supportsRepair, plan.CanStartGatewayRecovery);
    }

    [Fact]
    public void PassiveGatewayRecoveryStatus_WithoutOperationBodyRetainsIdAndBlocksAnotherRequest()
    {
        var capabilities = new NativeGatewayRecoveryCapabilities(
            1,
            RepairOperations: true,
            PassiveStatus: true,
            ArtifactPreparation: true,
            DoctorUpdatePhaseProtocol: 1)
        {
            PackageVersion = "1.0.0"
        };
        var status = new NativeGatewayPassiveStatus(
            Target: null,
            ExpectedRunning: null,
            SessionState: "recorded",
            GatewayState: "not-recorded",
            Observation: "observed",
            Reason: null,
            OperationId: "operation-1",
            Operation: null,
            RecoveryCapabilities: capabilities);

        var projection = ConnectionPagePlan.ProjectNativeGatewayRecoveryStatus(status);

        Assert.Equal("operation-1", projection.OperationId);
        Assert.Null(projection.Operation);
        Assert.Equal("ConnectionPage_GatewayRecoveryUnknown", projection.StatusResourceKey);
    }

    [Theory]
    [InlineData("cannot-inspect", "running", null)]
    [InlineData("cannot-inspect", "blocked", null)]
    [InlineData("lifecycle-busy", "blocked", "lifecycle-busy")]
    public void PassiveGatewayRecoveryStatus_ShowsTheTargetsOperationWhenLiveStateCannotBeInspected(
        string reason,
        string outcome,
        string? operationReason)
    {
        var operation = new NativeGatewayRecoveryOperationResult(
            outcome,
            RecoveryOperation(outcome, operationReason),
            Reason: operationReason);

        var projection = ConnectionPagePlan.ProjectNativeGatewayRecoveryStatus(
            PassiveCannotInspect(reason, "operation-2", operation));

        Assert.Equal("operation-2", projection.OperationId);
        Assert.Same(operation, projection.Operation);
        Assert.Null(projection.StatusResourceKey);
    }

    [Theory]
    [InlineData("not-observed", "ConnectionPage_GatewayRecoveryNoOperation")]
    [InlineData("start-disabled", "ConnectionPage_GatewayRecoveryNoOperation")]
    [InlineData("cannot-inspect", "ConnectionPage_GatewayRecoveryNoOperation")]
    [InlineData("lifecycle-busy", "ConnectionPage_GatewayRecoveryBusy")]
    [InlineData("journal-unreadable", "ConnectionPage_GatewayRecoveryStatusUnavailable")]
    [InlineData("setup-required", "ConnectionPage_GatewayRecoveryStatusUnavailable")]
    [InlineData("unknown", "ConnectionPage_GatewayRecoveryStatusUnavailable")]
    public void PassiveGatewayRecoveryStatus_ReportsNoOperationOnlyWhenTheTargetsJournalWasRead(
        string reason,
        string expectedStatusResourceKey)
    {
        var projection = ConnectionPagePlan.ProjectNativeGatewayRecoveryStatus(
            PassiveCannotInspect(reason, operationId: null, operation: null));

        Assert.Null(projection.OperationId);
        Assert.Null(projection.Operation);
        Assert.Equal(expectedStatusResourceKey, projection.StatusResourceKey);
    }

    private static readonly NativeGatewayRecoveryTarget CurrentRecoveryTarget =
        new("app", "sandbox", "1", "1.0.0", @"C:\gateway");

    private static NativeGatewayRecoveryOperation RecoveryOperation(
        string outcome,
        string? reason,
        NativeGatewayRecoveryTarget? target = null) =>
        new(
            "operation-2",
            target ?? CurrentRecoveryTarget,
            Phase: "doctor",
            Outcome: outcome,
            Restart: false,
            StartRevoked: false,
            BackupVerified: false,
            DoctorCompleted: false,
            AdmissionConfirmed: false,
            StartConfirmed: false,
            Reason: reason);

    // The package reports its target whenever it read that target's journal; a busy lock,
    // unreadable journal, or unready setup reports none.
    private static NativeGatewayPassiveStatus PassiveCannotInspect(
        string reason,
        string? operationId,
        NativeGatewayRecoveryOperationResult? operation) =>
        new(
            Target: operation is not null || reason is "not-observed" or "start-disabled" or "cannot-inspect"
                ? CurrentRecoveryTarget
                : null,
            ExpectedRunning: null,
            SessionState: "recorded",
            GatewayState: "unknown",
            Observation: "cannot-inspect",
            Reason: reason,
            OperationId: operationId,
            Operation: operation,
            RecoveryCapabilities: new NativeGatewayRecoveryCapabilities(
                1,
                RepairOperations: true,
                PassiveStatus: true,
                ArtifactPreparation: true,
                DoctorUpdatePhaseProtocol: 1));

    [Theory]
    [InlineData("blocked", null, "ConnectionPage_GatewayRecoveryBlockedTargetChanged")]
    [InlineData("expired", "queued", "ConnectionPage_GatewayRecoveryBlockedTargetChanged")]
    [InlineData("expired", "running", "ConnectionPage_GatewayRecoveryBlockedTargetChanged")]
    [InlineData("expired", "completed", "ConnectionPage_GatewayRecoveryNoOperation")]
    [InlineData("expired", null, "ConnectionPage_GatewayRecoveryNoOperation")]
    public void GatewayRecoveryResult_ExplainsAnEarlierTargetsOperationWithoutTrackingIt(
        string outcome,
        string? earlierOperationOutcome,
        string expectedStatusResourceKey)
    {
        var earlierOperation = earlierOperationOutcome is null
            ? null
            : RecoveryOperation(
                earlierOperationOutcome,
                reason: null,
                new NativeGatewayRecoveryTarget("app", "sandbox", "0", "0.9.0", @"C:\gateway-earlier"));

        // The package client returns an expired operation only for the ID that was queried, and
        // removes an earlier target's operation from a blocked start.
        var projection = ConnectionPagePlan.ProjectNativeGatewayRecoveryResult(
            new NativeGatewayRecoveryOperationResult(outcome, earlierOperation, Reason: "target-changed"),
            currentOperationId: "operation-2");

        Assert.Null(projection.OperationId);
        Assert.Equal(expectedStatusResourceKey, projection.StatusResourceKey);
    }

    [Theory]
    [InlineData("queued", "operation-2", "ConnectionPage_GatewayRecoveryQueued")]
    [InlineData("running", "operation-2", "ConnectionPage_GatewayRecoveryRunning")]
    [InlineData("unknown", "operation-2", "ConnectionPage_GatewayRecoveryUnknown")]
    [InlineData("completed", null, "ConnectionPage_GatewayRecoveryCompletionUnconfirmed")]
    [InlineData("blocked", null, "ConnectionPage_GatewayRecoveryBlocked")]
    [InlineData("failed", null, "ConnectionPage_GatewayRecoveryFailed")]
    [InlineData("expired", null, "ConnectionPage_GatewayRecoveryNoOperation")]
    [InlineData("not-found", null, "ConnectionPage_GatewayRecoveryNoOperation")]
    public void GatewayRecoveryResult_ReleasesTheTrackedOperationOnlyWhenTerminal(
        string outcome,
        string? expectedOperationId,
        string expectedStatusResourceKey)
    {
        var operation = new NativeGatewayRecoveryOperation(
            "operation-2",
            new NativeGatewayRecoveryTarget("app", "sandbox", "1", "1.0.0", @"C:\gateway"),
            Phase: "doctor",
            Outcome: outcome,
            Restart: true,
            StartRevoked: false,
            BackupVerified: false,
            DoctorCompleted: false,
            AdmissionConfirmed: false,
            StartConfirmed: false,
            Reason: null);

        var projection = ConnectionPagePlan.ProjectNativeGatewayRecoveryResult(
            new NativeGatewayRecoveryOperationResult(outcome, operation, Reason: null),
            currentOperationId: "operation-1");

        Assert.Equal(expectedOperationId, projection.OperationId);
        Assert.Equal(expectedStatusResourceKey, projection.StatusResourceKey);
    }

    [Theory]
    [InlineData(true, "operation-1", "ConnectionPage_GatewayRecoveryUnknown")]
    [InlineData(false, null, "ConnectionPage_GatewayRecoveryNoOperation")]
    public void GatewayRecoveryResult_KeepsAnUnconfirmedStartTrackedWhenItsFirstQueryFindsNothing(
        bool startUnconfirmed,
        string? expectedOperationId,
        string expectedStatusResourceKey)
    {
        var projection = ConnectionPagePlan.ProjectNativeGatewayRecoveryResult(
            new NativeGatewayRecoveryOperationResult("not-found", Operation: null, Reason: "operation-not-found"),
            currentOperationId: "operation-1",
            startUnconfirmed);

        Assert.Equal(expectedOperationId, projection.OperationId);
        Assert.Equal(expectedStatusResourceKey, projection.StatusResourceKey);
    }

    [Theory]
    [InlineData("repair", true, true, true, nameof(GatewayRecoveryCheck.Operation))]
    [InlineData("repair", false, true, true, nameof(GatewayRecoveryCheck.PassiveStatus))]
    [InlineData("upgrade", true, true, true, nameof(GatewayRecoveryCheck.PassiveStatus))]
    [InlineData("repair", true, true, false, nameof(GatewayRecoveryCheck.PassiveStatus))]
    [InlineData("repair", false, false, true, nameof(GatewayRecoveryCheck.Unavailable))]
    public void GatewayRecoveryCheck_QueriesAnOperationOnlyWhenRepairIsSupported(
        string action,
        bool repairOperations,
        bool passiveStatus,
        bool hasOperation,
        string expected)
    {
        var snapshot = new GatewayConnectionSnapshot
        {
            OverallState = OverallConnectionState.Error,
            OperatorState = RoleConnectionState.Error,
            GatewayMaintenance = new NativeGatewayMaintenanceNotice(
                "older",
                [new NativeGatewayMaintenanceStore("agent", 1, 44)],
                action),
            GatewayRecoveryCapabilities = new NativeGatewayRecoveryCapabilities(
                1,
                RepairOperations: repairOperations,
                PassiveStatus: passiveStatus,
                ArtifactPreparation: true,
                DoctorUpdatePhaseProtocol: repairOperations ? 1 : null),
            GatewayId = "gw-1",
            GatewayUrl = "wss://gateway.example"
        };
        var plan = ConnectionPagePlan.Build(
            snapshot,
            new GatewayRecord { Id = "gw-1", Url = "wss://gateway.example" },
            self: null,
            settings: null,
            savedGatewayCount: 1);

        Assert.Equal(expected, plan.GetGatewayRecoveryCheck(hasOperation).ToString());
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
        foreach (var locale in new[] { "en-us", "fr-fr", "nl-nl", "zh-cn", "zh-tw", "pt-br" })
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
            "ConnectionPage_GatewayRecoveryStart.Content",
            "ConnectionPage_GatewayRecoveryCheckStatus.Content",
            "ConnectionPage_GatewayRecoveryConfirmTitle",
            "ConnectionPage_GatewayRecoveryConfirmBody",
            "ConnectionPage_GatewayRecoveryConfirmButton",
            "ConnectionPage_GatewayRecoveryCancelButton",
            "ConnectionPage_GatewayRecoveryReady",
            "ConnectionPage_GatewayRecoveryUnsupported",
            "ConnectionPage_GatewayRecoveryQueued",
            "ConnectionPage_GatewayRecoveryRunning",
            "ConnectionPage_GatewayRecoveryCompleted",
            "ConnectionPage_GatewayRecoveryCompletionUnconfirmed",
            "ConnectionPage_GatewayRecoveryBlockedCoverage",
            "ConnectionPage_GatewayRecoveryBlocked",
            "ConnectionPage_GatewayRecoveryFailed",
            "ConnectionPage_GatewayRecoveryUnknown",
            "ConnectionPage_GatewayRecoveryBusy",
            "ConnectionPage_GatewayRecoveryStatusUnavailable",
            "ConnectionPage_GatewayRecoveryNoOperation",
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

        foreach (var locale in new[] { "en-us", "fr-fr", "nl-nl", "zh-cn", "zh-tw", "pt-br" })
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
