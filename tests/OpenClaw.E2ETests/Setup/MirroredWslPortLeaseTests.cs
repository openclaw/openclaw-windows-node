using System.Net;
using System.Net.Sockets;

namespace OpenClaw.E2ETests.Setup;

public sealed class MirroredWslPortLeaseTests
{
    [Fact]
    public void CandidateSequence_CoversOnlyConfiguredLowRangeWithoutDuplicates()
    {
        var candidates = MirroredWslPortLease.CreateCandidateSequence(137).ToArray();

        Assert.Equal(
            MirroredWslPortLease.CandidateRangeEnd - MirroredWslPortLease.CandidateRangeStart + 1,
            candidates.Length);
        Assert.Equal(candidates.Length, candidates.Distinct().Count());
        Assert.All(candidates, port => Assert.InRange(
            port,
            MirroredWslPortLease.CandidateRangeStart,
            MirroredWslPortLease.CandidateRangeEnd));
        Assert.Equal(MirroredWslPortLease.CandidateRangeStart + 137, candidates[0]);
    }

    [Fact]
    public void BindProbe_UsesOnlyLoopbackAddressesAndReleasesThePort()
    {
        Assert.Equal(IPAddress.Loopback, MirroredWslPortLease.BindProbeAddresses[0]);
        Assert.All(MirroredWslPortLease.BindProbeAddresses, address =>
        {
            Assert.True(IPAddress.IsLoopback(address));
            Assert.NotEqual(IPAddress.Any, address);
            Assert.NotEqual(IPAddress.IPv6Any, address);
        });

        using var lease = MirroredWslPortLease.Acquire();

        Assert.True(MirroredWslPortLease.CanBindLoopbackExclusively(lease.Port));

        var rebound = new TcpListener(IPAddress.Loopback, lease.Port);
        rebound.Server.ExclusiveAddressUse = true;
        rebound.Start();
        rebound.Stop();
    }

    [Fact]
    public void BindProbe_RejectsIpv6LoopbackCollision()
    {
        if (!Socket.OSSupportsIPv6)
            return;

        using var lease = MirroredWslPortLease.Acquire();
        var ipv6Reservation = new TcpListener(IPAddress.IPv6Loopback, lease.Port);
        ipv6Reservation.Server.ExclusiveAddressUse = true;
        ipv6Reservation.Start();

        try
        {
            Assert.False(MirroredWslPortLease.CanBindLoopbackExclusively(lease.Port));
        }
        finally
        {
            ipv6Reservation.Stop();
        }

        Assert.True(MirroredWslPortLease.CanBindLoopbackExclusively(lease.Port));
    }

    [Fact]
    public void DynamicRange_ContainsThePortWindowsAssignsToAnEphemeralBind()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var ephemeralPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var dynamicRange = WindowsTcpPorts.GetDynamicRange();

        Assert.True(
            dynamicRange.Contains(ephemeralPort),
            $"Ephemeral port {ephemeralPort} is outside the reported dynamic range {dynamicRange}.");
    }

    [Fact]
    public void ReservationProbe_RejectsAPortInUseAndReleasesItsReservation()
    {
        using var lease = MirroredWslPortLease.Acquire();
        var listener = new TcpListener(IPAddress.Loopback, lease.Port);
        listener.Start();
        try
        {
            Assert.False(WindowsTcpPorts.CanReserve(lease.Port));
        }
        finally
        {
            listener.Stop();
        }

        Assert.True(WindowsTcpPorts.CanReserve(lease.Port));
        Assert.True(MirroredWslPortLease.CanBindLoopbackExclusively(lease.Port));
    }

    [Fact]
    public void Acquire_SkipsBlockedBusyAndAlreadyLeasedCandidates()
    {
        var leaseDirectory = Path.Combine(
            Path.GetTempPath(),
            $"openclaw-e2e-port-lease-test-{Guid.NewGuid():N}");
        var start = MirroredWslPortLease.CandidateRangeStart;
        var dynamicRange = new TcpPortRange(start, start);

        try
        {
            using var first = MirroredWslPortLease.Acquire(
                [start, start + 1, start + 2],
                dynamicRange,
                port => port != start + 1,
                leaseDirectory);
            Assert.Equal(start + 2, first.Port);
            Assert.Equal(dynamicRange, first.WindowsDynamicRange);

            using var second = MirroredWslPortLease.Acquire(
                [start + 2, start + 3],
                dynamicRange,
                _ => true,
                leaseDirectory);
            Assert.Equal(start + 3, second.Port);

            first.Dispose();
            using var afterRelease = MirroredWslPortLease.Acquire(
                [start + 2],
                dynamicRange,
                _ => true,
                leaseDirectory);
            Assert.Equal(start + 2, afterRelease.Port);
        }
        finally
        {
            if (Directory.Exists(leaseDirectory))
                Directory.Delete(leaseDirectory, recursive: true);
        }
    }
}
