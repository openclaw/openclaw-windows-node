using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace OpenClaw.E2ETests.Setup;

internal readonly record struct TcpPortRange(int Start, int End)
{
    public bool Contains(int port) => port >= Start && port <= End;
}

/// <summary>
/// Reads Windows TCP port policy in-process. Fixture construction must not start netsh.exe:
/// on hosted runners it intermittently failed to exit for over 60 seconds.
/// </summary>
internal static class WindowsTcpPorts
{
    private const int SioAcquirePortReservation = unchecked((int)0x98000064);

    // iphlpapi's export for the NSI parameter behind "netsh interface ipv4|ipv6 show dynamicport tcp";
    // both families report this one range. It is undocumented, and returns the start port in network order.
    [DllImport("iphlpapi.dll")]
    private static extern uint InternalGetTcpDynamicPortRange(out ushort networkOrderStartPort, out ushort numberOfPorts);

    public static TcpPortRange GetDynamicRange()
    {
        var error = InternalGetTcpDynamicPortRange(out var networkOrderStart, out var count);
        if (error != 0)
            throw new Win32Exception((int)error, "Could not read the Windows TCP dynamic port range.");

        var start = (ushort)IPAddress.NetworkToHostOrder((short)networkOrderStart);
        var end = start + count - 1;
        if (start == 0 || count == 0 || end > 65_535)
            throw new InvalidDataException($"Windows reported an invalid TCP dynamic port range: start {start}, {count} ports.");
        return new TcpPortRange(start, end);
    }

    /// <summary>
    /// Returns false when Windows refuses a runtime reservation of <paramref name="port"/> for any
    /// loopback probe family: excluded ranges, including administered exclusions that an exclusive
    /// bind still accepts, and ports in use. Each reservation is released before this returns.
    /// </summary>
    public static bool CanReserve(int port)
    {
        var portRange = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(portRange, checked((ushort)port));
        BinaryPrimitives.WriteUInt16LittleEndian(portRange.AsSpan(2), 1);
        foreach (var address in MirroredWslPortLease.BindProbeAddresses)
        {
            using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.IOControl(SioAcquirePortReservation, portRange, new byte[16]);
            }
            catch (SocketException)
            {
                return false;
            }
        }

        return true;
    }
}

internal sealed class MirroredWslPortLease : IDisposable
{
    public const int CandidateRangeStart = 20_000;
    public const int CandidateRangeEnd = 39_999;
    private const int CandidateCount = CandidateRangeEnd - CandidateRangeStart + 1;
    internal static IReadOnlyList<IPAddress> BindProbeAddresses { get; } =
        Socket.OSSupportsIPv6
            ? [IPAddress.Loopback, IPAddress.IPv6Loopback]
            : [IPAddress.Loopback];

    private FileStream? _leaseStream;

    private MirroredWslPortLease(
        int port,
        FileStream leaseStream,
        TcpPortRange windowsDynamicRange)
    {
        Port = port;
        _leaseStream = leaseStream;
        WindowsDynamicRange = windowsDynamicRange;
    }

    public int Port { get; }
    public TcpPortRange WindowsDynamicRange { get; }

    public static MirroredWslPortLease Acquire()
    {
        var startOffset = RandomNumberGenerator.GetInt32(CandidateCount);
        var leaseDirectory = Path.Combine(Path.GetTempPath(), "OpenClaw.E2E.WslPortLeases");
        return Acquire(
            CreateCandidateSequence(startOffset),
            WindowsTcpPorts.GetDynamicRange(),
            port => WindowsTcpPorts.CanReserve(port) && CanBindLoopbackExclusively(port),
            leaseDirectory);
    }

    internal static IEnumerable<int> CreateCandidateSequence(int startOffset)
    {
        if (startOffset is < 0 or >= CandidateCount)
            throw new ArgumentOutOfRangeException(nameof(startOffset));

        for (var offset = 0; offset < CandidateCount; offset++)
            yield return CandidateRangeStart + ((startOffset + offset) % CandidateCount);
    }

    internal static MirroredWslPortLease Acquire(
        IEnumerable<int> candidates,
        TcpPortRange windowsDynamicRange,
        Func<int, bool> canBind,
        string leaseDirectory)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(canBind);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseDirectory);

        Directory.CreateDirectory(leaseDirectory);
        foreach (var candidate in candidates)
        {
            if (candidate is < CandidateRangeStart or > CandidateRangeEnd)
                throw new ArgumentOutOfRangeException(nameof(candidates), candidate, "Candidate is outside the WSL-safe range.");
            if (windowsDynamicRange.Contains(candidate))
                continue;

            FileStream? leaseStream;
            try
            {
                leaseStream = new FileStream(
                    Path.Combine(leaseDirectory, $"{candidate}.lock"),
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }
            catch (IOException)
            {
                continue;
            }

            try
            {
                if (!canBind(candidate))
                {
                    leaseStream.Dispose();
                    continue;
                }

                return new MirroredWslPortLease(candidate, leaseStream, windowsDynamicRange);
            }
            catch
            {
                leaseStream.Dispose();
                throw;
            }
        }

        throw new InvalidOperationException(
            $"Could not allocate a mirrored-WSL-safe Gateway port in {CandidateRangeStart}-{CandidateRangeEnd}. " +
            $"Every candidate was in the Windows TCP dynamic range {windowsDynamicRange.Start}-{windowsDynamicRange.End}, " +
            "excluded or in use, or leased by another fixture.");
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _leaseStream, null)?.Dispose();
    }

    internal static bool CanBindLoopbackExclusively(int port)
    {
        var listeners = new List<TcpListener>(BindProbeAddresses.Count);
        try
        {
            foreach (var address in BindProbeAddresses)
            {
                var listener = new TcpListener(address, port);
                listeners.Add(listener);
                listener.Server.ExclusiveAddressUse = true;
                listener.Start();
            }

            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            foreach (var listener in listeners)
                listener.Stop();
        }
    }
}
