using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Nitrox.Model.Networking.P2P;

/// <summary>
///     Host's end of the tunnels. Gives each remote player their own local UDP socket, so that the game server sees them as
///     separate connections.
/// </summary>
public sealed class UdpTunnelServer : IP2PSocketHandler, IDisposable
{
    private readonly Func<string, bool> isPeerAllowed;
    private readonly TimeSpan idleTimeout;
    private readonly Action<string> logWarning;
    private readonly int maxDatagramSize;
    private readonly int maxPeers;
    private readonly Dictionary<string, Peer> peers = [];
    private readonly LockObject peersLock = new();
    private readonly P2PPeerRegistry registry;
    private readonly IPEndPoint serverEndPoint;
    private readonly Stopwatch time = Stopwatch.StartNew();
    private bool acceptsPeers = true;
    private Timer? idleTimer;
    private volatile bool disposed;
    private IP2PSocket? p2pSocket;
    private bool warnedAboutSize;

    private UdpTunnelServer(P2PPeerRegistry registry, Options options, int maxDatagramSize)
    {
        this.registry = registry;
        this.maxDatagramSize = maxDatagramSize;
        serverEndPoint = new IPEndPoint(IPAddress.Loopback, options.ServerPort);
        isPeerAllowed = options.IsPeerAllowed;
        maxPeers = options.MaxPeers;
        idleTimeout = options.IdleTimeout;
        logWarning = options.LogWarning;
    }

    /// <summary>
    ///     Starts accepting players that know the secret.
    /// </summary>
    /// <remarks>Requires that <see cref="IP2PTransport.LoginAsync" /> completed before.</remarks>
    public static async Task<UdpTunnelServer> StartAsync(IP2PTransport transport, string secret, P2PPeerRegistry registry, Options options)
    {
        UdpTunnelServer server = new(registry, options, transport.MaxDatagramSize);
        server.p2pSocket = await transport.OpenSocketAsync(secret, server).ConfigureAwait(false);
        TimeSpan interval = TimeSpan.FromMilliseconds(Math.Max(10, options.IdleTimeout.TotalMilliseconds / 4));
        server.idleTimer = new Timer(_ => server.RemoveIdlePeers(), null, interval, interval);
        return server;
    }

    /// <summary>
    ///     Refuses new players, but keeps the tunnel working for the current ones until they leave.
    /// </summary>
    public void StopAccepting()
    {
        lock (peersLock)
        {
            acceptsPeers = false;
        }
        DisposeIfUnused();
    }

    public void Dispose()
    {
        Peer[] remainingPeers;
        lock (peersLock)
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            remainingPeers = peers.Values.ToArray();
            peers.Clear();
        }
        idleTimer?.Dispose();
        p2pSocket?.Dispose();
        foreach (Peer peer in remainingPeers)
        {
            CloseBridge(peer.Bridge);
        }
    }

    bool IP2PSocketHandler.ShouldAccept(string peerId)
    {
        if (!isPeerAllowed(peerId))
        {
            return false;
        }
        lock (peersLock)
        {
            if (disposed || !acceptsPeers)
            {
                return false;
            }
            if (!peers.ContainsKey(peerId))
            {
                if (peers.Count >= maxPeers)
                {
                    return false;
                }
                peers.Add(peerId, new Peer { LastActivity = time.Elapsed });
            }
            return true;
        }
    }

    void IP2PSocketHandler.OnConnected(string peerId)
    {
    }

    void IP2PSocketHandler.OnDisconnected(string peerId, P2PError reason)
    {
        RemovePeer(peerId);
        DisposeIfUnused();
    }

    void IP2PSocketHandler.OnReceived(string peerId, ArraySegment<byte> datagram)
    {
        if (!TunnelProtocol.TryReadConnectionNumber(datagram, out long number))
        {
            return;
        }

        Bridge? replaced = null;
        Bridge? bridge;
        lock (peersLock)
        {
            if (disposed || !peers.TryGetValue(peerId, out Peer? peer))
            {
                return;
            }
            bridge = peer.Bridge;
            if (bridge != null && number < bridge.Number)
            {
                return;
            }
            peer.LastActivity = time.Elapsed;
            if (bridge == null || number > bridge.Number)
            {
                replaced = bridge;
                peer.Bridge = bridge = OpenBridge(peerId, number);
            }
        }
        CloseBridge(replaced);

        try
        {
            bridge.Socket.Send(datagram.Array!, datagram.Offset + TunnelProtocol.HEADER_SIZE, datagram.Count - TunnelProtocol.HEADER_SIZE, SocketFlags.None);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Lost datagrams are normal for UDP.
        }
    }

    private Bridge OpenBridge(string peerId, long number)
    {
        Socket socket = TunnelProtocol.CreateLoopbackSocket();
        int localPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
        // Must happen before the game server can receive anything from this socket. Otherwise, it'd treat the player as local.
        registry.Register(localPort, peerId);
        socket.Connect(serverEndPoint);
        Bridge bridge = new(socket, localPort, number);
        _ = Task.Run(() => ForwardToPeerAsync(peerId, bridge));
        return bridge;
    }

    private void CloseBridge(Bridge? bridge)
    {
        if (bridge == null)
        {
            return;
        }
        bridge.Socket.Close();
        registry.MarkClosed(bridge.LocalPort);
    }

    private async Task ForwardToPeerAsync(string peerId, Bridge bridge)
    {
        byte[] buffer = new byte[TunnelProtocol.MAX_UDP_DATAGRAM_SIZE];
        TunnelProtocol.WriteConnectionNumber(buffer, bridge.Number);
        ArraySegment<byte> receiveSegment = new(buffer, TunnelProtocol.HEADER_SIZE, buffer.Length - TunnelProtocol.HEADER_SIZE);
        while (!disposed)
        {
            int length;
            try
            {
                length = await bridge.Socket.ReceiveAsync(receiveSegment, SocketFlags.None).ConfigureAwait(false);
            }
            catch (SocketException ex) when (TunnelProtocol.IsTransient(ex))
            {
                // Game server isn't listening (yet).
                await Task.Delay(10).ConfigureAwait(false);
                continue;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                return;
            }

            int totalLength = length + TunnelProtocol.HEADER_SIZE;
            if (totalLength > maxDatagramSize)
            {
                if (!warnedAboutSize)
                {
                    warnedAboutSize = true;
                    logWarning($"Dropped a datagram of {length} bytes because it's too large for the P2P tunnel");
                }
                continue;
            }
            p2pSocket?.Send(peerId, new ArraySegment<byte>(buffer, 0, totalLength));
        }
    }

    private void RemoveIdlePeers()
    {
        string[] idlePeers;
        lock (peersLock)
        {
            idlePeers = peers.Where(pair => time.Elapsed - pair.Value.LastActivity > idleTimeout).Select(pair => pair.Key).ToArray();
        }
        foreach (string peerId in idlePeers)
        {
            RemovePeer(peerId);
            p2pSocket?.Disconnect(peerId);
        }
        DisposeIfUnused();
    }

    private void RemovePeer(string peerId)
    {
        Peer? peer;
        lock (peersLock)
        {
            if (!peers.TryGetValue(peerId, out peer))
            {
                return;
            }
            peers.Remove(peerId);
        }
        CloseBridge(peer.Bridge);
    }

    private void DisposeIfUnused()
    {
        lock (peersLock)
        {
            if (acceptsPeers || peers.Count > 0)
            {
                return;
            }
        }
        Dispose();
    }

    public sealed record Options
    {
        public required int ServerPort { get; init; }
        public required int MaxPeers { get; init; }

        /// <summary>
        ///     Called on the transport's thread.
        /// </summary>
        public Func<string, bool> IsPeerAllowed { get; init; } = _ => true;

        /// <summary>
        ///     Must be longer than the time after which the game server drops a silent connection.
        /// </summary>
        public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

        public Action<string> LogWarning { get; init; } = _ => { };
    }

    private sealed class Peer
    {
        public Bridge? Bridge { get; set; }
        public TimeSpan LastActivity { get; set; }
    }

    private sealed record Bridge(Socket Socket, int LocalPort, long Number);
}
