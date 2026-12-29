namespace OpenClaw.SetupEngine.Tests;

public sealed class ManagedGatewayListenerPortTests
{
    [Fact]
    public void MissingOrMalformedSetupConfig_DoesNotSubstituteTheDefaultAccount()
    {
        using var directory = new OpenClaw.TestSupport.TempDirectory();
        var path = directory.Combine("setup.json");
        Assert.Null(WslConfig.ResolveSetupUser(["--config"]));
        Assert.Null(WslConfig.ResolveSetupUser(["--config", path]));
        File.WriteAllText(path, "{");
        Assert.Null(WslConfig.ResolveSetupUser(["--config", path]));
    }

    [Fact]
    public void ReadCommand_HasNoShellVariables()
    {
        Assert.Equal(
            "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin openclaw config get gateway.port --json",
            ManagedGatewayListenerPort.ReadCommand);
        Assert.DoesNotContain("$", ManagedGatewayListenerPort.ReadCommand);
        Assert.Equal(TimeSpan.FromSeconds(15), ManagedGatewayListenerPort.ReadTimeout);
    }

    [Theory]
    [InlineData("18889", 18889)]
    [InlineData("18889\n", 18889)]
    [InlineData("\"18889\"", 18889)]
    [InlineData("config warning\n18889", 18889)]
    public void Parse_ReadsTheLastPortLine(string stdout, int expected) =>
        Assert.Equal(expected, ManagedGatewayListenerPort.Parse(stdout));

    [Theory]
    [InlineData("")]
    [InlineData("nope")]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("18889 trailing")]
    [InlineData("18889\nwarning")]
    public void Parse_RejectsUnprovenText(string stdout) =>
        Assert.Null(ManagedGatewayListenerPort.Parse(stdout));

    [Fact]
    public void Parse_RejectsMissingText() =>
        Assert.Null(ManagedGatewayListenerPort.Parse(null));
}
