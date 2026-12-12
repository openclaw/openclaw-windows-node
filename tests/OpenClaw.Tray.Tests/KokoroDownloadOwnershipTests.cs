using System.Diagnostics;

namespace OpenClaw.Tray.Tests;

public sealed class KokoroDownloadOwnershipTests
{
    private const string HarnessTimeoutVariable = "OPENCLAW_TEST_KOKORO_HARNESS_TIMEOUT_SECONDS";
    // Bounds one cold pwsh run, which compiles the extracted production methods with Add-Type before the
    // scenario. That takes about 2 s idle, but on loaded hosted runners the first scenario exceeded 45 s while
    // sibling cold-process tests took 26-42 s. This is a hang guard, not a behavior gate: the harness bounds
    // each scenario continuation itself.
    private static readonly TimeSpan HarnessTimeout =
        int.TryParse(Environment.GetEnvironmentVariable(HarnessTimeoutVariable), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(120);

    [Theory]
    [InlineData("success")]
    [InlineData("canceled")]
    [InlineData("failure")]
    [InlineData("duplicate-click")]
    [InlineData("preview-failure")]
    [InlineData("storage-failure")]
    [InlineData("storage-refresh-after-success")]
    public async Task PreviewCompletion_PreservesPendingDownloadAndTerminalState(string scenario) =>
        await RunHarnessScenarioAsync(scenario);

    [Theory]
    [InlineData("prefetch-join-provider-change")]
    [InlineData("prefetch-join-tts-enable")]
    public async Task SettingsChangeThatStartsPrefetch_AttachesOpenVoiceSettingsPage(string scenario) =>
        await RunHarnessScenarioAsync(scenario);

    private static async Task RunHarnessScenarioAsync(string scenario)
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var start = new ProcessStartInfo("pwsh")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
        {
            "-NoLogo", "-NoProfile", "-NonInteractive", "-File",
            Path.Combine(root, "tests", "OpenClaw.Tray.Tests", "KokoroDownloadOwnershipHarness.ps1"),
            "-RepositoryRoot", root, "-Scenario", scenario,
        })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start the Kokoro source-method harness.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(HarnessTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }

        var output = await stdout;
        var error = await stderr;
        Assert.True(process.ExitCode == 0, $"{scenario}: {output}{Environment.NewLine}{error}");
        Assert.Contains($"PASS {scenario}", output);
    }
}
