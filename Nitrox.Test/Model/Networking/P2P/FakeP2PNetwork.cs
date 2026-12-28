using System.Collections.Concurrent;
using System.Threading.Tasks;
using Nitrox.Model.Networking.P2P;

namespace Nitrox.Test.Model.Networking.P2P;

/// <summary>
///     Connects transports within this process. Like the real one, all events of a transport happen on its own thread.
/// </summary>
internal sealed class FakeP2PNetwork
{
    private readonly ConcurrentDictionary<(string UserId, string SocketName), FakeSocket> sockets = [];

    public IP2PTransport CreateTransport(string userId) => new FakeTransport(this, userId);

    private sealed class FakeTransport : IP2PTransport
    {
        private readonly BlockingCollection<Action> events = [];
        private readonly FakeP2PNetwork network;

        public string UserId { get; }
        public int MaxDatagramSize => 1170;

        public FakeTransport(FakeP2PNetwork network, string userId)
        {
            this.network = network;
            UserId = userId;
            new Thread(() =>
            {
                foreach (Action action in events.GetConsumingEnumerable())
                {
                    action();
                }
            }) { IsBackground = true }.Start();
        }

        public Task<string> LoginAsync(CancellationToken cancellationToken = default) => Task.FromResult(UserId);

        public Task<IP2PSocket> OpenSocketAsync(string name, IP2PSocketHandler handler)
        {
            FakeSocket socket = new(network, this, name, handler);
            network.sockets[(UserId, name)] = socket;
            return Task.FromResult<IP2PSocket>(socket);
        }

        public void Post(Action action) => events.TryAdd(action);

        public void Dispose() => events.CompleteAdding();
    }

    private sealed class FakeSocket(FakeP2PNetwork network, FakeTransport transport, string name, IP2PSocketHandler handler) : IP2PSocket
    {
        private readonly ConcurrentDictionary<string, bool> connectedPeers = [];
        private readonly IP2PSocketHandler handler = handler;
        private readonly string name = name;
        private readonly FakeP2PNetwork network = network;
        private readonly FakeTransport transport = transport;

        public void Connect(string peerId)
        {
            // A missing host is silent, as in reality.
            if (!network.sockets.TryGetValue((peerId, name), out FakeSocket host))
            {
                return;
            }
            host.transport.Post(() =>
            {
                if (!host.handler.ShouldAccept(transport.UserId))
                {
                    transport.Post(() => handler.OnDisconnected(peerId, P2PError.REFUSED_BY_HOST));
                    return;
                }
                host.connectedPeers[transport.UserId] = true;
                connectedPeers[peerId] = true;
                host.handler.OnConnected(transport.UserId);
                transport.Post(() => handler.OnConnected(peerId));
            });
        }

        public void Send(string peerId, ArraySegment<byte> datagram)
        {
            byte[] copy = datagram.ToArray();
            if (connectedPeers.ContainsKey(peerId) && network.sockets.TryGetValue((peerId, name), out FakeSocket target))
            {
                target.transport.Post(() => target.handler.OnReceived(transport.UserId, new ArraySegment<byte>(copy)));
            }
        }

        public void Disconnect(string peerId)
        {
            if (connectedPeers.TryRemove(peerId, out _) && network.sockets.TryGetValue((peerId, name), out FakeSocket target))
            {
                target.connectedPeers.TryRemove(transport.UserId, out _);
                target.transport.Post(() => target.handler.OnDisconnected(transport.UserId, P2PError.REFUSED_BY_HOST));
            }
        }

        public void Dispose()
        {
            foreach (string peerId in connectedPeers.Keys)
            {
                Disconnect(peerId);
            }
            network.sockets.TryRemove(new KeyValuePair<(string, string), FakeSocket>((transport.UserId, name), this));
        }
    }
}
