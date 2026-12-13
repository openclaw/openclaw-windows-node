using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace OpenClaw.Connection;

internal static class NodeMcpPeer
{
    // Pin the owner of the established reverse tuple, not the listener observed before connect.
    internal static async ValueTask<Stream> ConnectAsync(NodeMcpServer server, CancellationToken token)
    {
        using var owner = Process.GetProcessById(server.ProcessId);
        if (owner.StartTime.ToUniversalTime().Ticks != server.StartedUtcTicks)
            throw new IOException("MCP process identity changed.");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, server.Endpoint.Port, token);
            var local = (IPEndPoint)socket.LocalEndPoint!;
            if (!OwnsConnection(server.ProcessId, server.Endpoint.Port, local) || owner.HasExited)
                throw new IOException("MCP connection owner could not be verified.");
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool OwnsConnection(int pid, int serverPort, IPEndPoint client)
    {
        const int ownerPidConnections = 4;
        const int established = 5;
        const int rowSize = 24; // MIB_TCPROW_OWNER_PID has six DWORD fields.
        int size = 0;
        byte[] buffer = [];
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var result = GetExtendedTcpTable(buffer, ref size, false, (int)AddressFamily.InterNetwork, ownerPidConnections, 0);
            if (result == 122)
            {
                buffer = new byte[size];
                continue;
            }
            if (result != 0 || buffer.Length < sizeof(int))
                return false;
            int count = BitConverter.ToInt32(buffer);
            if (count > (buffer.Length - 4) / rowSize)
                return false;
            for (int i = 0; i < count; i++)
            {
                var row = buffer.AsSpan(4 + i * rowSize, rowSize);
                if (BitConverter.ToInt32(row) == established &&
                    new IPAddress(row[4..8]).Equals(IPAddress.Loopback) &&
                    System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(row[8..]) == serverPort &&
                    new IPAddress(row[12..16]).Equals(client.Address) &&
                    System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(row[16..]) == client.Port)
                    return BitConverter.ToInt32(row[20..]) == pid;
            }
            break;
        }
        return false;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable([Out] byte[] table, ref int size, bool sort,
        int addressFamily, int tableClass, int reserved);
}
