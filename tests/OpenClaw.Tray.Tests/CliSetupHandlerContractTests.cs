namespace OpenClaw.Tray.Tests;

/// <summary>
/// Source contracts for <c>CliSetupHandler</c>, which is WinUI-hosted and therefore only
/// covered by source shape here. The single-instance mutex must be held for the whole run,
/// not probed before it: a check-then-act race let a tray start while setup replaced the
/// shared WSL distro and gateway record.
/// </summary>
public sealed class CliSetupHandlerContractTests
{
    [Fact]
    public void HeadlessSetup_HoldsSingleInstanceMutexAcrossThePipeline()
    {
        var handler = Read("src", "OpenClaw.Tray.WinUI", "CliSetupHandler.cs");

        Assert.DoesNotContain("TryOpenExisting", handler);
        Assert.Contains("private static Mutex? s_instanceLock;", handler);

        var acquire = handler.IndexOf("TrayInstanceLock.TryAcquire(", StringComparison.Ordinal);
        Assert.True(acquire > 0, "Headless setup must acquire the tray single-instance mutex.");
        Assert.True(
            acquire < handler.IndexOf("var existing = ExistingConfigDetector.Detect(", StringComparison.Ordinal),
            "The mutex must be held before setup inspects or replaces app-owned state.");
        Assert.True(
            acquire < handler.IndexOf("OpenClaw.SetupEngine.Program.Main", StringComparison.Ordinal),
            "The mutex must be held for the whole SetupEngine run.");
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { TestRepositoryPaths.GetRepositoryRoot() }.Concat(parts).ToArray()));
}
