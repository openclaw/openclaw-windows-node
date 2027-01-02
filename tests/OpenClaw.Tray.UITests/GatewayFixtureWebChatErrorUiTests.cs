using System.Windows.Automation;
using OpenClaw.Connection;
using OpenClaw.GatewayFixtureHost;
using OpenClaw.Shared;

namespace OpenClaw.Tray.UITests;

public sealed partial class GatewayFixtureUiTests
{
    private const string OpenInBrowserInstead = "Open in Browser Instead";

    [GatewayFixtureUiTheory]
    [InlineData(null, "Open Connection settings to finish pairing with a gateway.")]
    [InlineData("synthetic-bootstrap", "Gateway pairing is not complete. Open Connection settings to finish pairing.")]
    [Trait("Category", "GatewayFixture")]
    public async Task WebChatError_WithoutBrowserUrlOpensConnection(string? bootstrapToken, string expectedError)
    {
        await WithAppAsync(async run =>
        {
            await OpenWebChatErrorAsync(run, expectedError);
            Assert.Null(FindButton(run, OpenInBrowserInstead));
            var openConnection = FindButton(run, "Open Connection");
            Assert.True(openConnection is { Current: { IsEnabled: true, IsOffscreen: false } });
            await CaptureIfRequestedAsync(run, "web-chat-open-connection.png");

            Invoke(openConnection);
            await WaitUiAsync(run, () => FindById(run, "ConnectionPageMarker") is { Current.IsOffscreen: false },
                "Connection page opened from the Web Chat error");
        }, connectGateway: false, configureProfile: profile => UseLegacyWebChat(profile,
            record => record with { BootstrapToken = bootstrapToken }));
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task WebChatError_WithBrowserUrlKeepsOpenInBrowser()
    {
        await WithAppAsync(async run =>
        {
            await OpenWebChatErrorAsync(run, "WebView2");
            // The shipped action starts the user's default browser, so this checks that it is offered without invoking it.
            Assert.True(FindButton(run, OpenInBrowserInstead) is { Current: { IsEnabled: true, IsOffscreen: false } });
            Assert.Null(FindButton(run, "Open Connection"));
            await CaptureIfRequestedAsync(run, "web-chat-open-in-browser.png");
        }, configureProfile: profile =>
        {
            UseLegacyWebChat(profile, record => record);
            // A file where WebView2 needs its data folder makes the embedded view fail after the URL is authorized.
            File.WriteAllText(Path.Combine(profile.DataDirectory, "WebView2"), string.Empty);
        });
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task WebChat_ReceivesGatewayLinkRequestsAndRefusesCredentialedUrls()
    {
        await WithAppAsync(async run =>
        {
            run.Gateway.WebChatDocument = """
                <!doctype html><link rel="icon" href="data:,"><script>
                window.webkit.messageHandlers.openclawLink.postMessage(
                  { type: "open-link", url: "https://user@link.example/", target: "external" });
                </script>
                """;
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            await WaitUiAsync(run, () => TrayLogLines(run).Any(line => line.Contains("Web chat link request refused.")),
                "the web chat page's link request reached Companion");
        }, configureProfile: profile => UseLegacyWebChat(profile, record => record));
    }

    private static async Task OpenWebChatErrorAsync(GatewayFixtureRun run, string expectedError)
    {
        await run.InvokeAsync("app.navigate", new { page = "chat" });
        await WaitUiAsync(run, () => FindText(run, "Web Chat Unavailable") is { Cached.IsOffscreen: false } &&
            FindText(run, expectedError) is { Cached.IsOffscreen: false }, "Web Chat error");
    }

    private static void UseLegacyWebChat(GatewayFixtureProfile profile, Func<GatewayRecord, GatewayRecord> edit)
    {
        var settingsPath = Path.Combine(profile.DataDirectory, "settings.json");
        var settings = SettingsData.FromJson(File.ReadAllText(settingsPath))!;
        File.WriteAllText(settingsPath, (settings with { UseLegacyWebChat = true }).ToJson());

        var registry = new GatewayRegistry(profile.DataDirectory);
        registry.Load();
        registry.AddOrUpdate(edit(registry.GetById(profile.GatewayId)!));
        registry.Save();
    }
}
