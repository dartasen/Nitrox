using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Nitrox.Model.Networking.P2P;

/// <summary>
///     Player's end of a tunnel. Listens on a local UDP port and forwards everything it receives to the host.
/// </summary>
public sealed class UdpTunnelClient : IP2PSocketHandler, IDisposable
{
    /// <summary>
    ///     How long it can take to notice that the tunnel was closed.
    /// </summary>
    private const int POLL_INTERVAL_MICROSECONDS = 250_000;

    private readonly TaskCompletionSource<bool> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string hostId;
    private readonly Socket localSocket;
    private readonly int maxDatagramSize;
    private readonly LockObject stateLock = new();
    private Connection? connection;
    private volatile bool disposed;
    private bool isForwarding;
    private IP2PSocket? p2pSocket;

    /// <summary>
    ///     The game must connect to this port on <see cref="IPAddress.Loopback" />.
    /// </summary>
    public int LocalPort { get; }

    /// <summary>
    ///     False once the connection to the host is lost, or closed. A closed tunnel can't be reused.
    /// </summary>
    public bool IsOpen => !disposed && connected.Task.Status == TaskStatus.RanToCompletion;

    private UdpTunnelClient(string hostId, int maxDatagramSize)
    {
        this.hostId = hostId;
        this.maxDatagramSize = maxDatagramSize;
        localSocket = TunnelProtocol.CreateLoopbackSocket();
        LocalPort = ((IPEndPoint)localSocket.LocalEndPoint).Port;
    }

    /// <summary>
    ///     Connects to the host. The tunnel is ready for use when the task completes.
    /// </summary>
    /// <exception cref="P2PException">The connection couldn't be made.</exception>
    public static async Task<UdpTunnelClient> ConnectAsync(IP2PTransport transport, InviteCode code, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        string localId = await transport.LoginAsync(cancellationToken).ConfigureAwait(false);
        if (localId == code.HostId)
        {
            throw new P2PException(P2PError.OWN_INVITE_CODE, "The invite code belongs to the local player");
        }

        UdpTunnelClient client = new(code.HostId, transport.MaxDatagramSize);
        try
        {
            client.p2pSocket = await transport.OpenSocketAsync(code.Secret, client).ConfigureAwait(false);
            client.p2pSocket.Connect(code.HostId);

            using CancellationTokenSource timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task timeoutTask = Task.Delay(timeout, timeoutCancellation.Token);
            if (await Task.WhenAny(client.connected.Task, timeoutTask).ConfigureAwait(false) == timeoutTask)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new P2PException(P2PError.HOST_UNREACHABLE, $"The host didn't answer within {timeout.TotalSeconds} seconds");
            }
            timeoutCancellation.Cancel();
            await client.connected.Task.ConfigureAwait(false);

            client.StartForwarding();
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (stateLock)
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            // Closing a socket while another thread waits for data on it can hang, so the forwarding thread closes it.
            if (!isForwarding)
            {
                localSocket.Close();
            }
        }
        p2pSocket?.Dispose();
    }

    bool IP2PSocketHandler.ShouldAccept(string peerId) => false;

    void IP2PSocketHandler.OnConnected(string peerId)
    {
        if (peerId == hostId)
        {
            connected.TrySetResult(true);
        }
    }

    void IP2PSocketHandler.OnDisconnected(string peerId, P2PError reason)
    {
        if (peerId != hostId)
        {
            return;
        }
        if (!connected.TrySetException(new P2PException(reason, $"Connection to the host failed: {reason}")))
        {
            Dispose();
        }
    }

    void IP2PSocketHandler.OnReceived(string peerId, ArraySegment<byte> datagram)
    {
        if (disposed || peerId != hostId || Volatile.Read(ref connection) is not { } current)
        {
            return;
        }
        // Replies to an earlier connection must not reach the current one.
        if (!TunnelProtocol.TryReadConnectionNumber(datagram, out long number) || number != current.Number)
        {
            return;
        }
        try
        {
            localSocket.SendTo(datagram.Array!, datagram.Offset + TunnelProtocol.HEADER_SIZE, datagram.Count - TunnelProtocol.HEADER_SIZE, SocketFlags.None, current.LocalEndPoint);
        }
        catch (SocketException)
        {
            // Lost datagrams are normal for UDP.
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void StartForwarding()
    {
        lock (stateLock)
        {
            if (disposed)
            {
                return;
            }
            isForwarding = true;
        }
        new Thread(() =>
        {
            try
            {
                ForwardToHost();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "P2P tunnel stopped unexpectedly");
            }
            finally
            {
                Dispose();
                localSocket.Close();
            }
        }) { IsBackground = true, Name = "Nitrox P2P tunnel" }.Start();
    }

    private void ForwardToHost()
    {
        byte[] buffer = new byte[TunnelProtocol.MAX_UDP_DATAGRAM_SIZE];
        bool warnedAboutSize = false;
        while (!disposed)
        {
            EndPoint sender = new IPEndPoint(IPAddress.Loopback, 0);
            int length;
            try
            {
                if (!localSocket.Poll(POLL_INTERVAL_MICROSECONDS, SelectMode.SelectRead))
                {
                    continue;
                }
                length = localSocket.ReceiveFrom(buffer, TunnelProtocol.HEADER_SIZE, buffer.Length - TunnelProtocol.HEADER_SIZE, SocketFlags.None, ref sender);
            }
            catch (SocketException ex) when (TunnelProtocol.IsTransient(ex))
            {
                continue;
            }

            Connection? current = connection;
            if (current == null || !current.LocalEndPoint.Equals(sender))
            {
                // Based on the clock so that numbers also grow when the game was restarted in between.
                long number = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), (current?.Number ?? 0) + 1);
                current = new Connection((IPEndPoint)sender, number);
                Volatile.Write(ref connection, current);
            }

            int totalLength = length + TunnelProtocol.HEADER_SIZE;
            if (totalLength > maxDatagramSize)
            {
                if (!warnedAboutSize)
                {
                    warnedAboutSize = true;
                    Log.Warn($"Dropped a datagram of {length} bytes because it's too large for the P2P tunnel");
                }
                continue;
            }
            TunnelProtocol.WriteConnectionNumber(buffer, current.Number);
            p2pSocket!.Send(hostId, new ArraySegment<byte>(buffer, 0, totalLength));
        }
    }

    private sealed record Connection(IPEndPoint LocalEndPoint, long Number);
}
