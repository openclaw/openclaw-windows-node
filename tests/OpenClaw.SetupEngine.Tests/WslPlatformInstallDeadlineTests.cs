using System.Diagnostics;

namespace OpenClaw.SetupEngine.Tests;

public class WslPlatformInstallDeadlineTests
{
    private static readonly TimeSpan ProcessGuard = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_TEST_PROCESS_GUARD_SECONDS"), out var seconds) && seconds > 0
            ? seconds : 30);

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
    public async Task Deadline_PreservesRestartExitBeforeAnyStopAttempt()
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            ArgumentList = { "/d", "/q" },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var releaseOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool stopAttempted = false;
        try
        {
            // Hold EOF delivery so the async wait reaches its deadline after the root has exited.
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null)
                    releaseOutput.Task.Wait(ProcessGuard);
            };
            process.BeginOutputReadLine();
            await process.StandardInput.WriteLineAsync("exit 3010");
            Assert.True(process.WaitForExit(ProcessGuard));

            var wait = await WslPlatformInstallDeadline.WaitAsync(
                process, TimeSpan.Zero, CancellationToken.None, stop: _ => stopAttempted = true);

            Assert.True(wait.Exited);
            Assert.Equal(3010, wait.ExitCode);
            Assert.False(stopAttempted);
        }
        finally
        {
            releaseOutput.SetResult();
            Stop(process);
        }
    }

    [Fact]
    public async Task Deadline_RefusedTreeStopStaysUnconfirmedAfterRootExit()
    {
        using var process = StartPing(30);
        try
        {
            var wait = await WslPlatformInstallDeadline.WaitAsync(
                process, TimeSpan.Zero, CancellationToken.None, stop: root =>
                {
                    root.Kill();
                    Assert.True(root.WaitForExit(ProcessGuard));
                    return false;
                });

            Assert.False(wait.Stopped);
            Assert.False(wait.Exited);
            Assert.Null(wait.ExitCode);
        }
        finally
        {
            Stop(process);
        }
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
    public async Task Deadline_ReportsStillRunningWhenWindowsDeniesTermination()
    {
        using var process = StartPing(30);
        try
        {
            var wait = await WslPlatformInstallDeadline.WaitAsync(
                process,
                TimeSpan.FromMilliseconds(300),
                CancellationToken.None,
                stop: _ => throw DeniedTermination());

            Assert.False(wait.Exited);
            Assert.False(wait.Stopped);
            Assert.False(process.HasExited);
        }
        finally
        {
            Stop(process);
        }
    }

    [Fact]
    public async Task CallerCancel_KeepsCancellationWhenWindowsDeniesTermination()
    {
        using var process = StartPing(30);
        using var cts = new CancellationTokenSource();
        try
        {
            var waiting = WslPlatformInstallDeadline.WaitAsync(
                process,
                TimeSpan.FromMinutes(5),
                cts.Token,
                stop: _ => throw DeniedTermination());
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.False(process.HasExited);
        }
        finally
        {
            Stop(process);
        }
    }

    [Fact]
    public async Task SetupStep_DeadlineStopsTheInstallerAndSaysHowToContinue()
    {
        using var ctx = CreateContext();
        var previous = Environment.GetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable);
        Environment.SetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable, "1");
        try
        {
            var result = await PreflightWslStep.InstallWslPlatformAsync(
                ctx.Context,
                CancellationToken.None,
                start: psi =>
                {
                    AssertElevatedInstall(psi);
                    return StartPing(30);
                },
                stop: null);

            Assert.Equal(StepOutcome.Failed, result.Outcome);
            Assert.Contains("Setup stopped waiting.", result.Message);
            Assert.Contains("Install WSL yourself, then run setup again.", result.Message);
            Assert.Contains("winget install --id 9P9TQF7MRM4R --source msstore", result.Message);
            Assert.DoesNotContain("may still be running", result.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable, previous);
        }
    }

    [Fact]
    public async Task SetupStep_DeniedTerminationSaysToLetTheInstallerFinish()
    {
        using var ctx = CreateContext();
        int processId = 0;
        var previous = Environment.GetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable);
        Environment.SetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable, "1");
        try
        {
            var result = await PreflightWslStep.InstallWslPlatformAsync(
                ctx.Context,
                CancellationToken.None,
                start: psi =>
                {
                    AssertElevatedInstall(psi);
                    var process = StartPing(30);
                    processId = process.Id;
                    return process;
                },
                stop: _ => throw DeniedTermination());

            Assert.Equal(StepOutcome.Failed, result.Outcome);
            Assert.Contains("may still be running", result.Message);
            Assert.Contains("Let that installer finish before you run setup again.", result.Message);
            Assert.Contains(WslPlatformInstallDiagnostics.SelfInstallInstructions, result.Message);
            using var stillRunning = Process.GetProcessById(processId);
            Assert.False(stillRunning.HasExited);
            stillRunning.Kill(entireProcessTree: true);
            processId = 0;
        }
        finally
        {
            Environment.SetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable, previous);
            if (processId != 0)
                Stop(Process.GetProcessById(processId));
        }
    }

    [Fact]
    public async Task SetupStep_CallerCancelPropagatesAfterAStopAttempt()
    {
        using var ctx = CreateContext();
        using var cts = new CancellationTokenSource();
        var previous = Environment.GetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable);
        Environment.SetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable, "60");
        try
        {
            var waiting = PreflightWslStep.InstallWslPlatformAsync(
                ctx.Context,
                cts.Token,
                start: psi =>
                {
                    AssertElevatedInstall(psi);
                    return StartPing(30);
                },
                stop: null);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        finally
        {
            Environment.SetEnvironmentVariable(WslPlatformInstallDeadline.TimeoutEnvironmentVariable, previous);
        }
    }

    private static AggregateException DeniedTermination() =>
        new(new System.ComponentModel.Win32Exception(5, "Access is denied."));

    private static void AssertElevatedInstall(ProcessStartInfo psi)
    {
        Assert.Equal(WslConstants.WslExePath, psi.FileName);
        Assert.Equal("runas", psi.Verb);
        Assert.True(psi.UseShellExecute);
        Assert.Contains("--install", psi.ArgumentList);
        Assert.Contains("--no-distribution", psi.ArgumentList);
    }

    private static ContextLease CreateContext()
    {
        var logger = new SetupLogger(filePath: null);
        var commands = new CommandRunner(logger);
        return new ContextLease(new SetupContext(
            new SetupConfig(),
            logger,
            new TransactionJournal(filePath: null),
            commands,
            CancellationToken.None), logger);
    }

    private sealed class ContextLease(SetupContext context, SetupLogger logger) : IDisposable
    {
        public SetupContext Context { get; } = context;
        public void Dispose() => logger.Dispose();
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
