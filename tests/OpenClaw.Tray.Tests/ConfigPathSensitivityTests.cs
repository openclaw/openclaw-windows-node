using OpenClawTray.Helpers;

namespace OpenClaw.Tray.Tests;

public sealed class ConfigPathSensitivityTests
{
    [Theory]
    [InlineData("channels.nostr.nsec")]
    [InlineData("channels.googlechat.webhookUrl")]
    [InlineData("hooks.webhookUrls")]
    [InlineData("channels.example.privateKey")]
    [InlineData("gateway.token")]
    [InlineData("models.providers.local.apiKey")]
    [InlineData("auth.api_key")]
    public void ClassifiesSensitivePathsForThePasswordField(string path)
    {
        Assert.True(ConfigPathSensitivity.IsSensitive(path));
    }

    [Theory]
    [InlineData("channels.nostr.relays")]
    [InlineData("channels.slack.webhookUrlExtra")]
    [InlineData("")]
    public void OrdinaryPathsStayInATextBox(string path)
    {
        Assert.False(ConfigPathSensitivity.IsSensitive(path));
    }
}
