using System.Diagnostics;
using OpenClaw.TestSupport;

namespace OpenClaw.Connection.Tests;

public sealed class CloudflareBrowserLoginTests
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task CancellationStopsOwnedHelperEvenWithOpenOutputPipes()
    {
        using var temp = new TempDirectory();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(temp.Path) { EnableRaisingEvents = true };
        watcher.Created += (_, _) => ready.TrySetResult();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList =
                {
                    "-NoProfile", "-NonInteractive", "-Command",
                    $"[Console]::Out.Write('ready'); [IO.File]::WriteAllText('{temp.Combine("ready")}', 'ready'); [Threading.Thread]::Sleep(60000)",
                },
            },
        };
        Assert.True(process.Start());
        using var cancellation = new CancellationTokenSource();
        var wait = new CloudflareBrowserLogin().WaitForHelperAsync(process, cancellation.Token);
        try
        {
            await ready.Task.WaitAsync(StepTimeout);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(StepTimeout));
            Assert.True(process.HasExited);
        }
        finally
        {
            cancellation.Cancel();
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync().WaitAsync(StepTimeout);
        }
    }
}
