namespace OpenClaw.Tray.Tests;

/// <summary>
/// Source contracts for the tray's shared WSL setup-target admission. Both owners are WinUI-hosted
/// and only covered by source shape: a tray must not start gateway consumers against a target
/// another setup run may replace, and local gateway removal must release the tray's lease for the
/// child uninstall process that opens the same target exclusively.
/// </summary>
public sealed class SetupTargetAdmissionContractTests
{
    [Fact]
    public void Startup_AdmitsTargetOnlyForManagedLocalGateways()
    {
        var app = Read("src", "OpenClaw.Tray.WinUI", "App.xaml.cs");
        var normalized = app.Replace("\r\n", "\n");

        // Admission follows the app-owned WSL target: a remote or SSH gateway must start without it.
        // Line-level assertions keep this independent of checkout line endings and indentation.
        var startupGateway = normalized.IndexOf(
            "var startupGateway = _gatewayRegistry?.GetActive();",
            StringComparison.Ordinal);
        Assert.True(startupGateway > 0, "Startup must read the active gateway record for admission.");

        var requiresAdmission = normalized.IndexOf(
            "var requiresTargetAdmission =",
            StringComparison.Ordinal);
        Assert.True(requiresAdmission > startupGateway, "Admission must be computed from that record.");

        var managedDistro = normalized.IndexOf(
            "GatewayRecordEditing.ResolveManagedDistroName(startupGateway) is not null;",
            StringComparison.Ordinal);
        Assert.True(
            managedDistro > requiresAdmission && managedDistro - requiresAdmission < 400,
            "Target admission must key on the setup-managed distro, not on every gateway.");

        var gate = normalized.IndexOf(
            "if (!requiresTargetAdmission || TryAdmitSetupTarget(out var setupTargetMessage))",
            StringComparison.Ordinal);
        Assert.True(gate > managedDistro, "The consumers must start when no managed target is in play.");
        var consumers = normalized.IndexOf("StartGatewayConsumers();", gate, StringComparison.Ordinal);
        Assert.True(
            consumers > gate && consumers - gate < 200,
            "The admitted branch must start the gateway consumers.");

        var retry = app.IndexOf("private async Task RetrySetupTargetAdmissionAsync()", StringComparison.Ordinal);
        Assert.True(retry > 0, "Deferred gateway consumers need a bounded admission retry.");
        Assert.Contains(
            "if (!TryAdmitSetupTarget(out _))\n                continue;",
            normalized,
            StringComparison.Ordinal);

        var initialize = app.IndexOf("InitializeGatewayClient();", StringComparison.Ordinal);
        Assert.True(initialize > 0, "Gateway initialization call missing.");
        Assert.Equal(initialize, app.LastIndexOf("InitializeGatewayClient();", StringComparison.Ordinal));
        Assert.True(
            initialize > app.IndexOf("void StartGatewayConsumers()", StringComparison.Ordinal),
            "The only gateway initialization call must live in the admitted consumer starter.");
    }

    [Fact]
    public void Startup_StartsStandaloneMcpOnlyNodeBeforeTargetAdmission()
    {
        var app = Read("src", "OpenClaw.Tray.WinUI", "App.xaml.cs");

        var mcpOnly = app.IndexOf(
            "if (_settings is { EnableMcpServer: true, EnableNodeMode: false })",
            StringComparison.Ordinal);
        Assert.True(
            mcpOnly > 0,
            "Standalone local MCP must start on its own, not only from the admitted consumer starter.");

        var admission = app.IndexOf(
            "TryAdmitSetupTarget(out var setupTargetMessage)",
            StringComparison.Ordinal);
        Assert.True(admission > 0, "Target admission call missing.");
        Assert.True(
            mcpOnly < admission,
            "Local MCP needs no Gateway or WSL target; it must not wait for shared-target admission.");
    }

    [Fact]
    public void LocalGatewayRemoval_ReleasesTheTrayLeaseForTheUninstallChild()
    {
        var page = Read("src", "OpenClaw.Tray.WinUI", "Pages", "SettingsPage.xaml.cs");

        var suspension = page.IndexOf(
            "SuspendSetupTargetLeaseForExclusiveOperation()",
            StringComparison.Ordinal);
        Assert.True(suspension > 0, "Local gateway removal must release the tray's shared target lease.");

        var start = page.IndexOf("Process.Start(psi)", StringComparison.Ordinal);
        Assert.True(start > suspension, "The lease must be released before the uninstall child starts.");

        Assert.Contains(
            "setupTargetLeaseHandoff?.Dispose();",
            page,
            StringComparison.Ordinal);
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { TestRepositoryPaths.GetRepositoryRoot() }.Concat(parts).ToArray()));
}
