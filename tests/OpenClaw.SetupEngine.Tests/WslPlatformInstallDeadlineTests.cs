using System.Diagnostics;

namespace OpenClaw.SetupEngine.Tests;

public class WslPlatformInstallDeadlineTests
{
    [Fact]
    public void Resolve_UsesFifteenMinutesWhenUnsetOrInvalid()
    {
        var previous = Environment.GetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable, null);
            Assert.Equal(TimeSpan.FromMinutes(15), WslPlatformInstallDeadline.Resolve());

            Environment.SetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable, "nope");
            Assert.Equal(TimeSpan.FromMinutes(15), WslPlatformInstallDeadline.Resolve());

            Environment.SetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable, "20");
            Assert.Equal(TimeSpan.FromSeconds(20), WslPlatformInstallDeadline.Resolve());
        }
        finally
        {
            Environment.SetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable, previous);
        }
    }

    [Fact]
    public async Task Deadline_StopsARunningInstaller()
    {
        using var process = StartPing(30);
        try
        {
            var wait = await WslPlatformInstallDeadline.WaitAsync(
                process, TimeSpan.FromSeconds(1), CancellationToken.None);

            Assert.False(wait.Exited);
            Assert.True(wait.Stopped);
            Assert.True(process.HasExited);
        }
        finally
        {
            Stop(process);
        }
    }

    [Fact]
    public async Task CompletedInstall_KeepsItsExitCode()
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            ArgumentList = { "/c", "exit", "3" },
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

        var wait = await WslPlatformInstallDeadline.WaitAsync(
            process, TimeSpan.FromSeconds(15), CancellationToken.None);

        Assert.True(wait.Exited);
        Assert.Equal(3, wait.ExitCode);
    }

    [Fact]
    public async Task CallerCancel_StopsTheInstallerAndPropagates()
    {
        using var process = StartPing(30);
        using var cts = new CancellationTokenSource();
        try
        {
            var waiting = WslPlatformInstallDeadline.WaitAsync(
                process, TimeSpan.FromMinutes(5), cts.Token);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.True(process.HasExited);
        }
        finally
        {
            Stop(process);
        }
    }

    [Fact]
    public async Task Deadline_ReportsStillRunningWhenTheInstallerCannotBeStopped()
    {
        using var process = StartPing(30);
        try
        {
            var wait = await WslPlatformInstallDeadline.WaitAsync(
                process,
                TimeSpan.FromMilliseconds(300),
                CancellationToken.None,
                stop: _ => false);

            Assert.False(wait.Exited);
            Assert.False(wait.Stopped);
            Assert.False(process.HasExited);
        }
        finally
        {
            Stop(process);
        }
    }

    private static Process StartPing(int count) =>
        Process.Start(new ProcessStartInfo
        {
            FileName = "ping.exe",
            ArgumentList = { "-n", count.ToString(), "127.0.0.1" },
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }
}
