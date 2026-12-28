using System;
using System.Net;
using System.Net.Sockets;

namespace Nitrox.Model.Networking.P2P;

/// <summary>
///     Shared parts of both tunnel ends. A tunneled datagram is an 8 byte, little-endian, connection number followed by the
///     original datagram.
/// </summary>
/// <remarks>
///     The connection number grows each time the game opens a new connection through the same tunnel (e.g. when retrying after
///     a wrong password). The server end then uses a new local port, so that the game server never confuses the new connection
///     with the one that is still being cleaned up.
/// </remarks>
internal static class TunnelProtocol
{
    public const int HEADER_SIZE = sizeof(long);
    public const int MAX_UDP_DATAGRAM_SIZE = ushort.MaxValue;

    /// <summary>
    ///     Windows only: when disabled, a peer that isn't listening doesn't make the next receive call fail.
    /// </summary>
    private const int SIO_UDP_CONNRESET = -1744830452;

    public static void WriteConnectionNumber(byte[] buffer, long number)
    {
        for (int i = 0; i < HEADER_SIZE; i++)
        {
            buffer[i] = (byte)(number >> (i * 8));
        }
    }

    public static bool TryReadConnectionNumber(ArraySegment<byte> datagram, out long number)
    {
        number = 0;
        if (datagram.Count < HEADER_SIZE)
        {
            return false;
        }
        for (int i = 0; i < HEADER_SIZE; i++)
        {
            number |= (long)datagram.Array![datagram.Offset + i] << (i * 8);
        }
        return true;
    }

    public static Socket CreateLoopbackSocket()
    {
        Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
        {
            ReceiveBufferSize = 1024 * 1024,
            SendBufferSize = 1024 * 1024
        };
        try
        {
            socket.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null);
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException or NotSupportedException or NotImplementedException)
        {
            // Not Windows. Receive loops tolerate the error too.
        }
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    /// <summary>
    ///     Returns true for errors about a single datagram, after which the socket is still usable.
    /// </summary>
    public static bool IsTransient(SocketException ex) =>
        ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.MessageSize or SocketError.NoBufferSpaceAvailable or SocketError.WouldBlock;
}
