using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nitrox.Model.Networking.P2P;

/// <summary>
///     Sends datagrams between players who are identified by a user id instead of an IP address.
/// </summary>
public interface IP2PTransport : IDisposable
{
    /// <summary>
    ///     The largest datagram that <see cref="IP2PSocket.Send" /> accepts.
    /// </summary>
    int MaxDatagramSize { get; }

    /// <summary>
    ///     Logs in, if needed, and returns the user id of the local player.
    /// </summary>
    /// <exception cref="P2PException">Peer-to-peer isn't available or login failed.</exception>
    Task<string> LoginAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     Opens a named socket. Only peers using the same name can reach each other.
    /// </summary>
    /// <remarks>Requires a successful <see cref="LoginAsync" />.</remarks>
    Task<IP2PSocket> OpenSocketAsync(string name, IP2PSocketHandler handler);
}

/// <summary>
///     Disposing the socket closes all its connections.
/// </summary>
public interface IP2PSocket : IDisposable
{
    void Connect(string peerId);

    /// <summary>
    ///     Sends a datagram without delivery or order guarantees. The data is copied before this method returns.
    /// </summary>
    void Send(string peerId, ArraySegment<byte> datagram);

    void Disconnect(string peerId);
}

/// <summary>
///     Receives socket events. All methods are called on the transport's thread and must not block.
/// </summary>
public interface IP2PSocketHandler
{
    /// <summary>
    ///     Decides whether a peer that isn't connected yet may connect.
    /// </summary>
    bool ShouldAccept(string peerId);

    void OnConnected(string peerId);

    void OnDisconnected(string peerId, P2PError reason);

    /// <param name="peerId">The sender.</param>
    /// <param name="datagram">Only valid during the call.</param>
    void OnReceived(string peerId, ArraySegment<byte> datagram);
}
