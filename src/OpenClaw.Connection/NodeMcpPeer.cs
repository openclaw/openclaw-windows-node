using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace OpenClaw.Connection;

internal static class NodeMcpPeer
{
    internal static async ValueTask<Stream> ConnectAsync(NodeMcpServer server, CancellationToken token)
    {
        int pid = server.ExecutablePath is null ? server.ProcessId : ConnectionOwner(server.Endpoint.Port, null);
        if (pid <= 4)
            throw new IOException("Unknown MCP listener.");
        using var owner = Process.GetProcessById(pid);
        var trusted = server.ExecutablePath is null
            ? owner.StartTime.ToUniversalTime().Ticks == server.StartedUtcTicks
            : await MatchesExecutableAsync(owner, server, token);
        if (!trusted || owner.HasExited)
            throw new IOException("MCP listener identity changed.");

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, server.Endpoint.Port, token);
            var local = (IPEndPoint)socket.LocalEndPoint!;
            if (ConnectionOwner(server.Endpoint.Port, local) != pid || owner.HasExited)
                throw new IOException("MCP connection owner could not be verified.");
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<bool> MatchesExecutableAsync(Process owner, NodeMcpServer server, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        var buffer = new char[32768];
        int length = buffer.Length;
        if (!QueryFullProcessImageNameW(owner.SafeHandle, 0, buffer, ref length))
            return false;
        var path = new string(buffer, 0, length);
        if (!path.Equals(server.ExecutablePath, StringComparison.Ordinal) ||
            !OpenProcessToken(owner.SafeHandle, 8, out var accessToken))
            return false;

        using (accessToken)
        using (var identity = new WindowsIdentity(accessToken.DangerousGetHandle()))
        using (var current = WindowsIdentity.GetCurrent())
        {
            if (identity.User is null || current.User is null || !current.User.Equals(identity.User))
                return false;
        }

        using var image = File.OpenRead(path);
        var started = owner.StartTime.ToUniversalTime();
        if (File.GetLastWriteTimeUtc(image.SafeFileHandle) > started ||
            File.GetCreationTimeUtc(image.SafeFileHandle) > started)
            return false;
        var hash = await SHA256.HashDataAsync(image, token);
        return Convert.ToHexString(hash).Equals(server.ExecutableSha256, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, [Out] char[] path, ref int length);

    [DllImport("advapi32.dll")]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    private static int ConnectionOwner(int serverPort, IPEndPoint? client)
    {
        const int ownerPidListeners = 3;
        const int ownerPidConnections = 4;
        const int listening = 2;
        const int established = 5;
        const int rowSize = 24; // MIB_TCPROW_OWNER_PID has six DWORD fields.
        int size = 0;
        byte[] buffer = [];
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var result = GetExtendedTcpTable(buffer, ref size, false, (int)AddressFamily.InterNetwork,
                client is null ? ownerPidListeners : ownerPidConnections, 0);
            if (result == 122)
            {
                buffer = new byte[size];
                continue;
            }
            if (result != 0 || buffer.Length < sizeof(int))
                return 0;
            int count = BitConverter.ToInt32(buffer);
            if (count > (buffer.Length - 4) / rowSize)
                return 0;
            for (int i = 0; i < count; i++)
            {
                var row = buffer.AsSpan(4 + i * rowSize, rowSize);
                if (!new IPAddress(row[4..8]).Equals(IPAddress.Loopback) ||
                    System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(row[8..]) != serverPort)
                    continue;
                if (client is null ? BitConverter.ToInt32(row) == listening :
                    BitConverter.ToInt32(row) == established && new IPAddress(row[12..16]).Equals(client.Address) &&
                    System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(row[16..]) == client.Port)
                    return BitConverter.ToInt32(row[20..]);
            }
            break;
        }
        return 0;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable([Out] byte[] table, ref int size, bool sort,
        int addressFamily, int tableClass, int reserved);
}
