using OpenClaw.Connection;
using OpenClaw.TestSupport;

namespace OpenClaw.Tray.Tests;

public sealed class UninstallGatewayCleanupHelperTests
{
    [Fact]
    public async Task LocalGatewayUrl_RecognizesOnlyLoopbackHosts()
    {
        using var temp = new TempDirectory("uninstall-gateway-");

        var stdout = await UninstallScriptHost.RunAsync(temp, ["Test-LocalGatewayUrl"], """
            foreach ($url in @(
                'ws://localhost:18789', 'WS://LOCALHOST:18789', 'ws://127.0.0.1:18789', 'ws://[::1]:18789',
                'wss://gateway.example', 'wss://localhost.example', '', 'not a url'
            )) {
                Write-Output "$url=$(Test-LocalGatewayUrl $url)"
            }
            """);

        Assert.Equal(
            [
                "ws://localhost:18789=True",
                "WS://LOCALHOST:18789=True",
                "ws://127.0.0.1:18789=True",
                "ws://[::1]:18789=True",
                "wss://gateway.example=False",
                "wss://localhost.example=False",
                "=False",
                "not a url=False",
            ],
            ReadLines(stdout));
    }

    [Theory]
    [InlineData("ws://127.0.0.1:19555", false)]
    [InlineData("wss://gateway.example", true)]
    public async Task RegistryCleanup_RemovesLegacyRecord_AndOnlyRemoteRecordsCountAsExternal(
        string remainingUrl, bool expectedExternal)
    {
        using var temp = new TempDirectory("uninstall-gateway-");
        var registry = new JsonObject
        {
            ["activeId"] = "legacy",
            ["gateways"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "legacy",
                    ["isLocal"] = true,
                    ["friendlyName"] = "Local (OpenClawGateway)",
                    ["url"] = "ws://localhost:18789",
                },
                new JsonObject
                {
                    ["id"] = "remaining",
                    ["isLocal"] = false,
                    ["friendlyName"] = "Other gateway",
                    ["url"] = remainingUrl,
                }),
        };
        File.WriteAllText(temp.Combine("gateways.json"), registry.ToJsonString());
        Directory.CreateDirectory(temp.Combine("gateways", "legacy"));
        Directory.CreateDirectory(temp.Combine("gateways", "remaining"));

        var stdout = await UninstallScriptHost.RunAsync(
            temp,
            [
                "Ensure-AppRoot", "Write-GatewayLog", "Add-CleanupWarning", "Get-JsonPropertyValue",
                "Read-JsonFile", "Write-JsonFileAtomic", "Test-LocalGatewayUrl",
                "Test-SetupManagedLocalRecord", "Test-ExternalGatewayRecord",
                "Remove-SetupManagedGatewayRecords",
            ],
            """
            $DistroName = 'OpenClawGateway'
            $result = Remove-SetupManagedGatewayRecords -DataDir $AppRoot
            Write-Output "$($result.RemainingCount)|$($result.HasExternalGateways)|$($cleanupWarnings.Count)"
            """);

        Assert.Equal([$"1|{expectedExternal}|0"], ReadLines(stdout));
        var saved = JsonNode.Parse(File.ReadAllText(temp.Combine("gateways.json")))!;
        Assert.Null(saved["activeId"]);
        var remaining = Assert.Single(saved["gateways"]!.AsArray());
        Assert.Equal("remaining", remaining!["id"]!.GetValue<string>());
        Assert.False(Directory.Exists(temp.Combine("gateways", "legacy")));
        Assert.True(Directory.Exists(temp.Combine("gateways", "remaining")));
    }

    [Fact]
    public async Task RegistryCleanup_LeavesUnrelatedRecordsLoadableByGatewayRegistry()
    {
        using var temp = new TempDirectory("uninstall-gateway-");
        var remote = new GatewayRecord
        {
            Id = "remote",
            Url = "wss://gateway.example",
            FriendlyName = "Ofis ağ geçidi",
            SharedGatewayToken = "test-token-placeholder",
            LastConnected = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc),
            RequiresV2Signature = true,
        };
        var tunnel = new GatewayRecord
        {
            Id = "tunnel",
            Url = "ws://localhost:28789",
            FriendlyName = "Tunnel",
            SshTunnel = new SshTunnelConfig("user", "host.example", 18789, 28789, IncludeBrowserProxyForward: true, SshPort: 2222),
            BrowserControlPort = 28791,
        };
        var native = new GatewayRecord
        {
            Id = "native",
            Url = "ws://127.0.0.1:18789",
            FriendlyName = "Local (OpenClawGateway)",
            IsLocal = true,
            NativePackageFamilyName = "OpenClaw.Gateway_fixture",
        };
        var saved = new GatewayRegistry(temp.Path);
        saved.AddOrUpdate(new GatewayRecord
        {
            Id = "managed",
            Url = "ws://localhost:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
        });
        saved.AddOrUpdate(remote);
        saved.AddOrUpdate(tunnel);
        saved.AddOrUpdate(native);
        saved.SetActive("remote");
        saved.Save();
        Directory.CreateDirectory(saved.GetIdentityDirectory("managed"));
        Directory.CreateDirectory(saved.GetIdentityDirectory("remote"));
        Directory.CreateDirectory(saved.GetIdentityDirectory("tunnel"));
        Directory.CreateDirectory(saved.GetIdentityDirectory("native"));
        File.WriteAllText(Path.Combine(saved.GetIdentityDirectory("native"), "identity-fixture.txt"), "preserve");

        var stdout = await UninstallScriptHost.RunAsync(
            temp,
            [
                "Ensure-AppRoot", "Write-GatewayLog", "Add-CleanupWarning", "Get-JsonPropertyValue",
                "Read-JsonFile", "Write-JsonFileAtomic", "Test-LocalGatewayUrl",
                "Test-SetupManagedLocalRecord", "Test-ExternalGatewayRecord",
                "Remove-SetupManagedGatewayRecords",
            ],
            """
            $DistroName = 'OpenClawGateway'
            $result = Remove-SetupManagedGatewayRecords -DataDir $AppRoot
            Write-Output "$($result.RemainingCount)|$($result.HasExternalGateways)|$($cleanupWarnings.Count)"
            """);

        Assert.Equal(["3|True|0"], ReadLines(stdout));
        var loaded = new GatewayRegistry(temp.Path);
        loaded.Load();
        Assert.Equal([remote, tunnel, native], loaded.GetAll());
        Assert.Equal("remote", loaded.GetActive()?.Id);
        Assert.False(Directory.Exists(loaded.GetIdentityDirectory("managed")));
        Assert.True(Directory.Exists(loaded.GetIdentityDirectory("remote")));
        Assert.True(Directory.Exists(loaded.GetIdentityDirectory("tunnel")));
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(loaded.GetIdentityDirectory("native"), "identity-fixture.txt")));
    }

    [Theory]
    [InlineData("~/state", null, "home", "state")]
    [InlineData("~/state", "~/custom", "home", "custom", "state")]
    [InlineData("~", null, "home")]
    public async Task ExecApprovalsPaths_ResolveConfiguredStateDirectoryUnderHome(
        string stateDirectory, string? openClawHome, params string[] expectedStateSegments)
    {
        using var temp = new TempDirectory("uninstall-gateway-");

        var stdout = await UninstallScriptHost.RunAsync(
            temp,
            ["Resolve-UsablePathValue", "Expand-ExecApprovalsHomePath", "Resolve-ExecApprovalsPaths"],
            "Resolve-ExecApprovalsPaths -DataDir $AppRoot",
            new Dictionary<string, string?>
            {
                ["OPENCLAW_STATE_DIR"] = stateDirectory,
                ["OPENCLAW_HOME"] = openClawHome,
                ["HOME"] = temp.Combine("home"),
            });

        Assert.Equal(
            [
                Path.Combine([temp.Path, .. expectedStateSegments, "exec-approvals.json"]),
                temp.Combine("exec-approvals.json"),
            ],
            ReadLines(stdout));
    }

    [Fact]
    public async Task DiagnosticPaths_StayOutOfCustomInstallRoot_AndKeepCallerLogPath()
    {
        using var temp = new TempDirectory("uninstall-gateway-");
        File.WriteAllText(temp.Combine("pre-existing.txt"), "keep");

        var stdout = await UninstallScriptHost.RunAsync(
            temp,
            [
                "Resolve-LocalDataDir", "Test-GeneratedDataRoot", "Get-UninstallDiagnosticDir",
                "Initialize-UninstallDiagnosticPaths", "Write-GatewayLog", "Write-GatewayResult",
            ],
            """
            $DataDirectoryName = 'OpenClawTray'
            $localRoot = Join-Path $AppRoot 'local-root'
            $env:OPENCLAW_TRAY_LOCALAPPDATA_DIR = $localRoot
            Remove-Item Env:OPENCLAW_TRAY_LOCAL_DATA_DIR -ErrorAction SilentlyContinue
            $generated = Join-Path $localRoot $DataDirectoryName
            $preset = $wslLogPath
            Write-GatewayLog 'preset-log'
            if ($wslLogPath -ne $preset) { throw "caller log path changed: $wslLogPath" }
            if (-not (Test-Path -LiteralPath $preset)) { throw 'caller log was not written' }

            $script:wslLogPath = $null
            $script:resultPath = $null
            $script:errorPath = $null
            Write-GatewayResult -Succeeded $true -ExitCode 0 -Message 'cleanup ok'
            $result = Join-Path $generated 'uninstall-gateway-result.json'
            if (-not (Test-Path -LiteralPath $result)) { throw 'result missing from generated data' }
            foreach ($name in @(
                'uninstall-gateway-result.json',
                'uninstall-gateway-error.log',
                'uninstall-gateway-wsl.log')) {
                if (Test-Path -LiteralPath (Join-Path $AppRoot $name)) {
                    throw "$name landed in the install root"
                }
            }
            Write-Output 'ok'
            """);

        Assert.Equal(["ok"], ReadLines(stdout));
        Assert.Equal("keep", File.ReadAllText(temp.Combine("pre-existing.txt")));
        Assert.Contains("preset-log", File.ReadAllText(temp.Combine("uninstall.log")));
        Assert.Contains(
            "cleanup ok",
            File.ReadAllText(temp.Combine("local-root", "OpenClawTray", "uninstall-gateway-result.json")));
    }

    private static string[] ReadLines(string stdout) =>
        stdout.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
}
