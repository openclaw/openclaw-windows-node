// Guards the remaining WinUI-only URL display boundaries until mounted-control tests cover them.
// The saved Connection Status row is covered by the mounted Gateway fixture UI test.
// Run with: dotnet test --filter FullyQualifiedName~GatewayUrlDisplayWiringTests
using OpenClaw.Connection;
using OpenClaw.Shared;
using System.Text;
using System.Text.Json;

namespace OpenClaw.Tray.Tests;

/// <summary>Display wiring and input preservation for decoded and chat Gateway URLs.</summary>
public sealed class GatewayUrlDisplayWiringTests
{
    private const string RawUrl = "wss://user:synthetic-password@gateway.example:18789/proxy/chat?token=synthetic-query#synthetic-fragment";
    private const string DisplayUrl = "wss://gateway.example:18789/proxy/chat";

    [Fact]
    public void SetupPreviews_SanitizeDecodedUrlWithoutChangingConnectionInputOrTokenHint()
    {
        var code = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            url = RawUrl,
            bootstrapToken = "synthetic-bootstrap-token",
        })));
        var decoded = SetupCodeDecoder.Decode(code);

        Assert.True(decoded.Success);
        Assert.Equal(DisplayUrl, GatewayUrlHelper.SanitizeForDisplay(decoded.Url));
        Assert.Equal(RawUrl, decoded.Url);
        Assert.Equal("synthetic-bootstrap-token", decoded.Token);

        // Retirement: replace these guards when mounted tests drive both TextChanged
        // handlers, assert their preview and token hint, and observe the original target.
        var status = ReadSource("Windows", "ConnectionStatusWindow.xaml.cs");
        var page = ReadSource("Pages", "ConnectionPage.xaml.cs");
        Assert.Contains("SetupCodePreview.Text = $\"→ {(decoded.Url is null ? \"?\" : GatewayUrlHelper.SanitizeForDisplay(decoded.Url))}", status);
        Assert.Contains("decoded.Token?[..Math.Min(8, decoded.Token?.Length ?? 0)]", status);
        Assert.Contains("GatewayUrlHelper.SanitizeForDisplay(decoded.Url)", page);
        Assert.Contains("GatewayUrlHelper.SanitizeForDisplay(gw.Url)", page);
        Assert.DoesNotContain("FriendlyName! : gw.Url", page);
        Assert.Contains("AddSetupCodePreviewUrl.Text = string.Format(LocalizationHelper.GetString(\"ConnectionPage_PreviewGateway\"), previewUrl)", page);
        Assert.Contains("decoded.Token!.Substring(0, Math.Min(8, decoded.Token.Length))", page);
        Assert.Contains("ScheduleConnectivityTest(decoded.Url)", page);
        Assert.DoesNotContain("ConnectionPage_PreviewGateway\"), decoded.Url", page);
    }

    [Fact]
    public void ChatConnectionFailure_SanitizesOnlyErrorTextAndKeepsActiveBuilderDelegation()
    {
        // Retirement: a mounted WebView navigation-failure test checks the visible error
        // and target. Invalid-URL behavior is covered through GatewayChatUrlBuilder.
        var source = ReadSource("Pages", "ChatPage.xaml.cs");
        Assert.Contains("GatewayChatHelper.TryBuildChatUrl(credential.GatewayUrl, credential.Token", source);
        Assert.Contains("GatewayUrlHelper.SanitizeForDisplay(credential.GatewayUrl)", source);
        Assert.Contains("GatewayUrlHelper.SanitizeForDisplay(gatewayUrl)", source);
        Assert.DoesNotContain("ChatPage_CannotConnectToGateway\"), credential.GatewayUrl)", source);
        Assert.DoesNotContain("ChatPage_TimedOutChat\"), gatewayUrl)", source);
        Assert.DoesNotContain("ChatPage_InvalidGatewayUrl\"), gatewayUrl)", source);
    }

    private static string ReadSource(string directory, string filename) => File.ReadAllText(Path.Combine(
        TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", directory, filename));
}
