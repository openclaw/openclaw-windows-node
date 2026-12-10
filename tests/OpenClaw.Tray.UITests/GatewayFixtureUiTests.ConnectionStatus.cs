// Proves the mounted Connection Status saved-gateway row hides URL userinfo, query and
// fragment while the isolated registry keeps the original URL. Run
// ConnectionStatus_SavedGatewayRowHidesUrlSecretsWithoutChangingRecord with
// scripts/test-gateway-fixture.ps1 -Screenshots for owned-window evidence.
using System.Windows.Automation;
using OpenClaw.Connection;
using OpenClaw.GatewayFixtureHost;

namespace OpenClaw.Tray.UITests;

public sealed partial class GatewayFixtureUiTests
{
    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task ConnectionStatus_SavedGatewayRowHidesUrlSecretsWithoutChangingRecord()
    {
        // .example never resolves, and this inactive record is never connected.
        const string rawUrl = "wss://user:synthetic-password@gateway.example:18789/proxy/chat?token=synthetic-query#synthetic-fragment";
        const string expectedRow = "○ wss://gateway.example:18789/proxy/chat";
        var savedId = Guid.NewGuid().ToString();
        await WithAppAsync(async run =>
        {
            await run.InvokeAsync("app.navigate", new { page = "debug" });
            await InvokeWhenEnabledAsync(run, "DiagnosticsOpenEventTimeline", "connection timeline action");
            AutomationElement? window = null;
            AutomationElement[] texts = [];
            AutomationElement? row = null;
            await WaitUiAsync(run, () =>
            {
                window = ConnectionStatusWindow(run);
                texts = window?.FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                    .Cast<AutomationElement>().ToArray() ?? [];
                row = texts.FirstOrDefault(text => text.Current.Name.Contains("gateway.example", StringComparison.Ordinal));
                return row is not null;
            }, "Connection Status saved gateway row");

            Assert.Equal(expectedRow, row!.Current.Name);
            Assert.False(row.Current.IsOffscreen);
            Assert.DoesNotContain(texts, text => text.Current.Name.Contains("synthetic-", StringComparison.Ordinal));
            var registry = new GatewayRegistry(run.Profile.DataDirectory);
            registry.Load();
            var saved = registry.GetById(savedId)!;
            Assert.Equal(rawUrl, saved.Url);
            Assert.Equal("synthetic-shared-token", saved.SharedGatewayToken);
            Assert.Equal("synthetic-bootstrap-token", saved.BootstrapToken);
            if (Environment.GetEnvironmentVariable("OPENCLAW_GATEWAY_FIXTURE_SCREENSHOTS") == "1")
                OwnedWindowCapture.Save(run, window!, "connection-status-saved-url.png");
        }, configureProfile: profile =>
        {
            var registry = new GatewayRegistry(profile.DataDirectory);
            registry.Load();
            registry.AddOrUpdate(new GatewayRecord
            {
                Id = savedId,
                Url = rawUrl,
                FriendlyName = "Fixture saved URL",
                SharedGatewayToken = "synthetic-shared-token",
                BootstrapToken = "synthetic-bootstrap-token",
            });
            registry.Save();
        });

        static AutomationElement? ConnectionStatusWindow(GatewayFixtureRun run) => AppWindows(run).SingleOrDefault(window =>
            window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "DiagSshToggle")) is not null);
    }
}
