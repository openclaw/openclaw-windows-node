using OpenClaw.Shared;
using System.Net;

namespace OpenClaw.Connection.Tests;

public sealed class SshTunnelServiceTests
{
    [Fact]
    public void ResetNotConfigured_ClearsStoppedTunnelErrorState()
    {
        using var service = new SshTunnelService(NullLogger.Instance);

        // Arrange: Set up error state
        service.MarkRestarting(exitCode: 255);
        Assert.NotEqual(TunnelStatus.NotConfigured, service.Status); // Verify we have error state
        Assert.NotNull(service.LastError); // Verify error was recorded

        // Act: Reset to NotConfigured
        service.ResetNotConfigured();

        // Assert: Verify full reset to clean NotConfigured state
        Assert.Equal(TunnelStatus.NotConfigured, service.Status);
        Assert.Null(service.LastError);
        Assert.False(service.IsActive);
    }

    [Fact]
    public void InitialState_IsNotConfiguredWithNoError()
    {
        using var service = new SshTunnelService(NullLogger.Instance);

        Assert.Equal(TunnelStatus.NotConfigured, service.Status);
        Assert.Null(service.LastError);
        Assert.False(service.IsActive);
        Assert.False(service.IsRunning);
        Assert.Null(service.LocalTunnelUrl);
    }

    [Fact]
    public void MarkRestarting_SetsRestartingStatusAndErrorMessage()
    {
        using var service = new SshTunnelService(NullLogger.Instance);

        service.MarkRestarting(exitCode: 42);

        Assert.Equal(TunnelStatus.Restarting, service.Status);
        Assert.NotNull(service.LastError);
        Assert.Contains("42", service.LastError);
    }

    [Fact]
    public void MarkRestarting_ErrorMessageContainsExitCode()
    {
        using var service = new SshTunnelService(NullLogger.Instance);

        service.MarkRestarting(exitCode: 255);

        Assert.Contains("255", service.LastError);
    }

    [Fact]
    public void TryMarkRestarting_RejectsUnknownTunnelGeneration()
    {
        using var service = new SshTunnelService(NullLogger.Instance);
        var tunnelExit = new SshTunnelExit(
            ExitCode: 42,
            Tunnel: new SshTunnelConfig("user", "host", 18789, 18789),
            Generation: 1);

        var accepted = service.TryMarkRestarting(tunnelExit);

        Assert.False(accepted);
        Assert.False(service.IsRestartPending(tunnelExit));
        Assert.Equal(TunnelStatus.NotConfigured, service.Status);
        Assert.Null(service.LastError);
    }

    [Theory]
    [InlineData(
        SshTunnelOwner.Settings,
        SshTunnelOwner.GatewayConnectionManager,
        SshTunnelOwner.GatewayConnectionManager)]
    [InlineData(
        SshTunnelOwner.GatewayConnectionManager,
        SshTunnelOwner.Settings,
        SshTunnelOwner.GatewayConnectionManager)]
    [InlineData(
        SshTunnelOwner.Settings,
        SshTunnelOwner.Settings,
        SshTunnelOwner.Settings)]
    public void ResolveOwnerForReuse_PreservesManagerOwnership(
        SshTunnelOwner currentOwner,
        SshTunnelOwner requestedOwner,
        SshTunnelOwner expectedOwner)
    {
        Assert.Equal(
            expectedOwner,
            SshTunnelService.ResolveOwnerForReuse(currentOwner, requestedOwner));
    }

    [Fact]
    public void Stop_FromNotConfigured_StatusRemainsNotConfigured()
    {
        // Stop() when no process has been started and state is NotConfigured
        // should not transition to Stopped.
        using var service = new SshTunnelService(NullLogger.Instance);

        service.Stop();

        Assert.Equal(TunnelStatus.NotConfigured, service.Status);
    }

    [Fact]
    public void Stop_FromRestarting_TransitionsToStopped()
    {
        using var service = new SshTunnelService(NullLogger.Instance);

        service.MarkRestarting(exitCode: 1);
        service.Stop();

        Assert.Equal(TunnelStatus.Stopped, service.Status);
    }

    [Fact]
    public void Stop_ClearsBrowserProxyPorts()
    {
        using var service = new SshTunnelService(NullLogger.Instance);

        // MarkRestarting keeps error state; Stop should clean proxy port tracking.
        service.MarkRestarting(exitCode: 1);
        service.Stop();

        Assert.Equal(0, service.CurrentBrowserProxyLocalPort);
        Assert.Equal(0, service.CurrentBrowserProxyRemotePort);
    }

    [Fact]
    public void LocalTunnelUrl_IsNullWhenNotRunning()
    {
        using var service = new SshTunnelService(NullLogger.Instance);

        Assert.Null(service.LocalTunnelUrl);
    }

    [Fact]
    public void CreateSnapshot_DefaultState_ReturnsNotConfiguredSnapshot()
    {
        using var service = new SshTunnelService(NullLogger.Instance);

        var snapshot = service.CreateSnapshot();

        Assert.Equal(TunnelStatus.NotConfigured, snapshot.Status);
        Assert.False(snapshot.IsRunning);
        Assert.Null(snapshot.LastError);
    }

    [Fact]
    public void CreateSnapshot_AfterMarkRestarting_CapturesErrorAndStatus()
    {
        using var service = new SshTunnelService(NullLogger.Instance);

        service.MarkRestarting(exitCode: 7);
        var snapshot = service.CreateSnapshot();

        Assert.Equal(TunnelStatus.Restarting, snapshot.Status);
        Assert.NotNull(snapshot.LastError);
        Assert.Contains("7", snapshot.LastError);
    }

    [Fact]
    public void ResetNotConfigured_FromStopped_RestoresNotConfigured()
    {
        using var service = new SshTunnelService(NullLogger.Instance);

        // Transition to Restarting then Stopped, then reset.
        service.MarkRestarting(exitCode: 1);
        service.Stop();
        Assert.Equal(TunnelStatus.Stopped, service.Status);

        service.ResetNotConfigured();

        Assert.Equal(TunnelStatus.NotConfigured, service.Status);
        Assert.Null(service.LastError);
    }

    [Fact]
    public void Dispose_DoesNotThrow()
    {
        var service = new SshTunnelService(NullLogger.Instance);

        var ex = Record.Exception(() => service.Dispose());

        Assert.Null(ex);
    }

    [Fact]
    public async Task StopIfOwnedAsync_CancellationInterruptsOperationLockWait()
    {
        using var service = new SshTunnelService(NullLogger.Instance);
        var operationLockField = typeof(SshTunnelService).GetField(
            "_operationLock",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);
        var operationLock = Assert.IsType<object>(operationLockField?.GetValue(service));
        using var cts = new CancellationTokenSource();
        using var releaseLock = new ManualResetEventSlim();
        var lockEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var lockHolder = Task.Run(() =>
        {
            lock (operationLock)
            {
                lockEntered.TrySetResult();
                releaseLock.Wait();
            }
        });
        await lockEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            var stop = Task.Run(
                async () => await service.StopIfOwnedAsync(
                    new SshTunnelConfig("user", "host", 18789, 45678),
                    ownershipGeneration: 1,
                    cts.Token));
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => stop.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            releaseLock.Set();
            await lockHolder.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public void EnsurePortIsUnoccupied_RejectsExistingListener()
    {
        var snapshot = new WindowsTcpListenerSnapshotResult(
            [
                new WindowsTcpListenerInfo(
                    IPAddress.Loopback,
                    45678,
                    1234,
                    "other",
                    @"C:\other.exe",
                    DateTime.UtcNow)
            ],
            Ipv4Complete: true,
            Ipv6Complete: true);

        Assert.Throws<InvalidOperationException>(
            () => SshTunnelService.EnsurePortIsUnoccupied(snapshot, 45678));
    }

    [Fact]
    public void ListenerOwnershipChecks_IgnoreSamePortOnNonLoopbackAddress()
    {
        var startedAt = DateTime.UtcNow;
        var snapshot = new WindowsTcpListenerSnapshotResult(
            [
                new WindowsTcpListenerInfo(
                    IPAddress.Parse("192.168.10.20"),
                    45678,
                    9999,
                    "other",
                    @"C:\other.exe",
                    startedAt),
                new WindowsTcpListenerInfo(
                    IPAddress.Loopback,
                    45678,
                    4321,
                    "ssh",
                    @"C:\Windows\System32\OpenSSH\ssh.exe",
                    startedAt)
            ],
            Ipv4Complete: true,
            Ipv6Complete: true);

        Assert.True(SshTunnelService.ValidateListenerOwnership(
            snapshot,
            45678,
            4321,
            startedAt));

        var nonLoopbackOnly = snapshot with { Listeners = [snapshot.Listeners[0]] };
        SshTunnelService.EnsurePortIsUnoccupied(nonLoopbackOnly, 45678);
    }

    [Fact]
    public void EnsurePortIsUnoccupied_RejectsWildcardListener()
    {
        var snapshot = new WindowsTcpListenerSnapshotResult(
            [
                new WindowsTcpListenerInfo(
                    IPAddress.Any,
                    45678,
                    1234,
                    "other",
                    @"C:\other.exe",
                    DateTime.UtcNow)
            ],
            Ipv4Complete: true,
            Ipv6Complete: true);

        Assert.Throws<InvalidOperationException>(
            () => SshTunnelService.EnsurePortIsUnoccupied(snapshot, 45678));
    }

    [Fact]
    public void ValidateListenerOwnership_RejectsWildcardOwnedByTheSshProcess()
    {
        var startedAt = DateTime.UtcNow;
        var snapshot = new WindowsTcpListenerSnapshotResult(
            [
                new WindowsTcpListenerInfo(
                    IPAddress.Any,
                    45678,
                    4321,
                    "ssh",
                    @"C:\Windows\System32\OpenSSH\ssh.exe",
                    startedAt)
            ],
            Ipv4Complete: true,
            Ipv6Complete: true);

        var thrown = Assert.Throws<InvalidOperationException>(
            () => SshTunnelService.ValidateListenerOwnership(snapshot, 45678, 4321, startedAt));
        Assert.Contains("wildcard", thrown.Message, StringComparison.OrdinalIgnoreCase);

        var ipv6 = snapshot with
        {
            Listeners = [snapshot.Listeners[0] with { Address = IPAddress.IPv6Any }]
        };
        Assert.Throws<InvalidOperationException>(
            () => SshTunnelService.ValidateListenerOwnership(ipv6, 45678, 4321, startedAt));
    }

    [Fact]
    public void ValidateListenerOwnership_AcceptsOnlyExactLaunchedProcess()
    {
        var startedAt = DateTime.UtcNow;
        var owned = new WindowsTcpListenerSnapshotResult(
            [
                new WindowsTcpListenerInfo(
                    IPAddress.Loopback,
                    45678,
                    4321,
                    "ssh",
                    @"C:\Windows\System32\OpenSSH\ssh.exe",
                    startedAt)
            ],
            Ipv4Complete: true,
            Ipv6Complete: true);
        var unrelated = owned with
        {
            Listeners =
            [
                owned.Listeners[0] with { ProcessId = 9999 }
            ]
        };

        Assert.True(SshTunnelService.ValidateListenerOwnership(owned, 45678, 4321, startedAt));
        Assert.Throws<InvalidOperationException>(
            () => SshTunnelService.ValidateListenerOwnership(unrelated, 45678, 4321, startedAt));
    }

    [Fact]
    public void ListenerOwnershipChecks_FailClosedWhenSnapshotIsIncomplete()
    {
        var incomplete = new WindowsTcpListenerSnapshotResult(
            [],
            Ipv4Complete: true,
            Ipv6Complete: false);

        Assert.Throws<InvalidOperationException>(
            () => SshTunnelService.EnsurePortIsUnoccupied(incomplete, 45678));
        Assert.Throws<InvalidOperationException>(
            () => SshTunnelService.ValidateListenerOwnership(
                incomplete,
                45678,
                4321,
                DateTime.UtcNow));
    }

    [Fact]
    public async Task WaitForCurrentForwardReady_IsFalseWithoutMatchingRunningTunnel()
    {
        using var service = new SshTunnelService(NullLogger.Instance);

        Assert.Null(await service.WaitForCurrentForwardReadyAsync(
            new SshTunnelConfig("user", "host", 18789, 45678),
            CancellationToken.None));
    }

    [Fact]
    public async Task WaitForCurrentForwardReady_ReturnsTheGenerationOnceTheLaunchedSshOwnsTheForward()
    {
        var config = new SshTunnelConfig("user", "host", 18789, FreeLoopbackPort());
        using var service = new SshTunnelService(NullLogger.Instance) { SshExecutable = FindFakeSsh() };
        service.EnsureStarted(config.User, config.Host, config.RemotePort, config.LocalPort);

        var generation = await service.WaitForCurrentForwardReadyAsync(config, CancellationToken.None);

        Assert.Equal(service.OwnershipGeneration, generation);
        Assert.True(service.IsCurrentForwardOwned(config, generation!.Value));
        Assert.False(service.IsCurrentForwardOwned(config with { RemotePort = 18790 }, generation.Value));
        service.Stop();
        Assert.False(service.IsCurrentForwardOwned(config, generation.Value));
    }

    [Fact]
    public async Task WaitForCurrentForwardReady_RejectsATunnelStoppedAfterTheOwnedSnapshot()
    {
        var config = new SshTunnelConfig("user", "host", 18789, FreeLoopbackPort());
        SshTunnelService? service = null;
        var stoppedAfterOwnedSnapshot = false;
        service = new SshTunnelService(NullLogger.Instance)
        {
            SshExecutable = FindFakeSsh(),
            CaptureListeners = () =>
            {
                var snapshot = WindowsTcpListenerSnapshot.Capture();
                if (!stoppedAfterOwnedSnapshot && snapshot.Listeners.Any(listener =>
                    listener.Port == config.LocalPort && listener.Address.Equals(IPAddress.Loopback)))
                {
                    service!.Stop();
                    stoppedAfterOwnedSnapshot = true;
                }
                return snapshot;
            },
        };
        using (service)
        {
            service.EnsureStarted(config.User, config.Host, config.RemotePort, config.LocalPort);

            Assert.Null(await service.WaitForCurrentForwardReadyAsync(config, CancellationToken.None));
            Assert.True(stoppedAfterOwnedSnapshot);
        }
    }

    [Fact]
    public void ValidateExactForwardOwnership_IgnoresForeignIpv6LoopbackButNotForeignIpv4()
    {
        // ssh binds only 127.0.0.1 and the Dashboard opens there, so [::1] cannot receive it.
        var startedAt = DateTime.UtcNow;
        var owned = new WindowsTcpListenerInfo(
            IPAddress.Loopback, 45678, 4321, "ssh", @"C:\Windows\System32\OpenSSH\ssh.exe", startedAt);
        var foreignIpv6 = new WindowsTcpListenerInfo(
            IPAddress.IPv6Loopback, 45678, 9999, "other", @"C:\other.exe", startedAt);
        var snapshot = new WindowsTcpListenerSnapshotResult([owned, foreignIpv6], Ipv4Complete: true, Ipv6Complete: true);

        Assert.True(SshTunnelService.ValidateListenerOwnership(
            snapshot, 45678, 4321, startedAt, exactIPv4Loopback: true));
        Assert.False(SshTunnelService.ValidateListenerOwnership(
            snapshot with { Listeners = [foreignIpv6] }, 45678, 4321, startedAt, exactIPv4Loopback: true));
        Assert.Throws<InvalidOperationException>(() => SshTunnelService.ValidateListenerOwnership(
            snapshot with { Listeners = [owned, owned with { ProcessId = 9999 }] },
            45678, 4321, startedAt, exactIPv4Loopback: true));
        Assert.Throws<InvalidOperationException>(() => SshTunnelService.ValidateListenerOwnership(
            snapshot with { Listeners = [owned, foreignIpv6 with { Address = IPAddress.IPv6Any }] },
            45678, 4321, startedAt, exactIPv4Loopback: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryRestart_DeclinesADashboardStartedTunnelButRestartsASettingsTunnel(bool dashboard)
    {
        var config = new SshTunnelConfig("user", "host", 18789, FreeLoopbackPort());
        WindowsTcpListenerSnapshotResult? lastVerifiedSnapshot = null;
        using var service = new SshTunnelService(NullLogger.Instance)
        {
            SshExecutable = FindFakeSsh(),
            CaptureListeners = () => lastVerifiedSnapshot = WindowsTcpListenerSnapshot.Capture(),
        };
        var exited = new TaskCompletionSource<SshTunnelExit>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.TunnelExited += (_, exit) => exited.TrySetResult(exit);
        if (dashboard)
            service.EnsureStartedForDashboard(config);
        else
            service.EnsureStarted(config.User, config.Host, config.RemotePort, config.LocalPort);
        var generation = await service.WaitForCurrentForwardReadyAsync(config, CancellationToken.None);
        Assert.NotNull(generation);
        // Readiness and IsCurrentForwardOwned validate the snapshot they capture against the service's own
        // ssh process id, so the 127.0.0.1 listener in that snapshot is the verified process.
        static int VerifiedPid(WindowsTcpListenerSnapshotResult? snapshot, int port) => snapshot!.Listeners
            .Single(listener => listener.Port == port && listener.Address.Equals(IPAddress.Loopback))
            .ProcessId;
        var readinessPid = VerifiedPid(lastVerifiedSnapshot, config.LocalPort);
        using (var ssh = System.Diagnostics.Process.GetProcessById(readinessPid))
        {
            _ = ssh.SafeHandle;
            lastVerifiedSnapshot = null;
            Assert.True(service.IsCurrentForwardOwned(config, generation.Value));
            Assert.Equal(readinessPid, VerifiedPid(lastVerifiedSnapshot, config.LocalPort));
            ssh.Kill();
        }

        var exit = await exited.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(service.TryMarkRestarting(exit));

        Assert.Equal(!dashboard, service.TryRestart(exit));
        Assert.Equal(!dashboard, service.IsRunning);
        service.Stop();
    }

    private static int FreeLoopbackPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // Stop clears the current config before ssh exits; until the process is gone it can still accept on
    // the forward ports, so a direct Dashboard profile must still see them as ssh-held.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsLocalPortForwarded_ReportsTheForwardUntilStoppedSshExits(bool browserProxy)
    {
        var config = new SshTunnelConfig("user", "host", 18789, FreeLoopbackPort(), IncludeBrowserProxyForward: browserProxy);
        bool? reportedDuringStop = null;
        bool? proxyReportedDuringStop = null;
        SshTunnelService? service = null;
        service = new SshTunnelService(NullLogger.Instance)
        {
            SshExecutable = FindFakeSsh(),
            BeforeStopKill = () =>
            {
                Assert.Null(service!.ActiveConfig);
                reportedDuringStop = service.IsLocalPortForwarded(config.LocalPort);
                proxyReportedDuringStop = service.IsLocalPortForwarded(config.LocalPort + 2);
            },
        };
        using (service)
        {
            service.EnsureStarted(config.User, config.Host, config.RemotePort, config.LocalPort, browserProxy);
            Assert.NotNull(await service.WaitForCurrentForwardReadyAsync(config, CancellationToken.None));
            Assert.True(service.IsLocalPortForwarded(config.LocalPort));
            Assert.False(service.IsLocalPortForwarded(config.LocalPort + 1));

            service.Stop();

            Assert.True(reportedDuringStop);
            Assert.Equal(browserProxy, proxyReportedDuringStop);
            Assert.False(service.IsLocalPortForwarded(config.LocalPort));
            Assert.False(service.IsLocalPortForwarded(config.LocalPort + 2));
        }
    }

    // An ssh process that survives Kill and the stop wait must keep its ports reported even after a
    // later tunnel is started and stopped, and release them only when it actually exits.
    [Fact]
    public async Task IsLocalPortForwarded_KeepsEachSurvivingStoppedSshUntilItsOwnExit()
    {
        var first = new SshTunnelConfig("user", "host", 18789, FreeLoopbackPort());
        // Our own handle to the surviving fake ssh, opened and pinned while it is alive, so cleanup never
        // targets a reused pid. The hook matches the service's Process by reference, never through this handle.
        System.Diagnostics.Process? survivor = null;
        System.Diagnostics.Process? retired = null;
        var secondExited = false; // asserted outside the hook, since Stop logs and swallows hook exceptions
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new SshTunnelService(NullLogger.Instance)
        {
            SshExecutable = FindFakeSsh(),
            StopExitWaitMs = 200,
            AfterRetiredForwardReleased = process =>
            {
                if (ReferenceEquals(process, retired))
                    released.TrySetResult();
            },
            KillForStop = process =>
            {
                if (survivor is null)
                {
                    retired = process;
                    var opened = System.Diagnostics.Process.GetProcessById(process.Id);
                    _ = opened.SafeHandle;
                    survivor = opened;
                    return;
                }
                // Make the second stop deterministic: it must not depend on exiting within StopExitWaitMs.
                process.Kill(entireProcessTree: true);
                secondExited = process.WaitForExit(10_000);
            },
        };
        try
        {
            service.EnsureStarted(first.User, first.Host, first.RemotePort, first.LocalPort);
            Assert.NotNull(await service.WaitForCurrentForwardReadyAsync(first, CancellationToken.None));
            service.Stop();
            Assert.NotNull(survivor);
            Assert.True(service.IsLocalPortForwarded(first.LocalPort));

            // Allocate only now that the first fake ssh owns its port, so the two ports cannot collide.
            var second = new SshTunnelConfig("user", "host", 18789, FreeLoopbackPort());
            service.EnsureStarted(second.User, second.Host, second.RemotePort, second.LocalPort);
            Assert.NotNull(await service.WaitForCurrentForwardReadyAsync(second, CancellationToken.None));
            service.Stop();
            Assert.True(secondExited);

            Assert.True(service.IsLocalPortForwarded(first.LocalPort));
            Assert.False(service.IsLocalPortForwarded(second.LocalPort));

            survivor!.Kill();
            Assert.True(survivor.WaitForExit(10_000));
            await released.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(service.IsLocalPortForwarded(first.LocalPort));
        }
        finally
        {
            service.Dispose();
            if (survivor is not null)
            {
                try { if (!survivor.HasExited) survivor.Kill(); }
                catch (InvalidOperationException) { }
                survivor.Dispose();
            }
        }
    }

    private static string FindFakeSsh()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null
            && !File.Exists(Path.Combine(current.FullName, "openclaw-windows-node.slnx")))
        {
            current = current.Parent;
        }

        Assert.NotNull(current);
        var configuration = System.Reflection.Assembly.GetExecutingAssembly()
            .GetCustomAttributes(typeof(System.Reflection.AssemblyConfigurationAttribute), false)
            .OfType<System.Reflection.AssemblyConfigurationAttribute>()
            .Single().Configuration;
        var hostPath = Path.Combine(
            current.FullName, "tests", "OpenClaw.Shared.TestHost", "bin", configuration, "net10.0",
            "OpenClaw.Shared.TestHost.exe");
        Assert.True(File.Exists(hostPath), $"Process test host was not built: {hostPath}");
        return hostPath;
    }

    [Fact]
    public void ValidateListenerOwnership_RejectsForeignIpv6LoopbackBesideTheOwnedForward()
    {
        // Browsers may try [::1] for localhost; a foreign listener there must fail the check.
        var startedAt = DateTime.UtcNow;
        var snapshot = new WindowsTcpListenerSnapshotResult(
            [
                new WindowsTcpListenerInfo(
                    IPAddress.Loopback, 45678, 4321, "ssh", @"C:\Windows\System32\OpenSSH\ssh.exe", startedAt),
                new WindowsTcpListenerInfo(
                    IPAddress.IPv6Loopback, 45678, 9999, "other", @"C:\other.exe", startedAt)
            ],
            Ipv4Complete: true,
            Ipv6Complete: true);

        Assert.Throws<InvalidOperationException>(
            () => SshTunnelService.ValidateListenerOwnership(snapshot, 45678, 4321, startedAt));
    }

    [Theory]
    [InlineData(null, 20_000)]
    [InlineData("", 20_000)]
    [InlineData("0", 20_000)]
    [InlineData("-5", 20_000)]
    [InlineData("soon", 20_000)]
    [InlineData("1500", 1_500)]
    public void ForwardReadyTimeout_UsesAPositiveOverrideElseTheDefault(string? raw, int expectedMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), SshTunnelService.ResolveForwardReadyTimeout(raw));
    }
}
