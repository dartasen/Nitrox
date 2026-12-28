using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using Nitrox.Model.Networking.P2P;

namespace Nitrox.Test.Model.Networking.P2P;

[TestClass]
public class UdpTunnelTests
{
    private const string HOST_ID = "host000000000000000000000000000";
    private const string PLAYER_A = "playera0000000000000000000000000";
    private const string PLAYER_B = "playerb0000000000000000000000000";
    private static readonly TimeSpan timeout = TimeSpan.FromSeconds(5);

    private readonly List<IDisposable> disposables = [];
    private readonly UdpClient gameServer = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly FakeP2PNetwork network = new();
    private readonly P2PPeerRegistry registry = new();
    private readonly string secret = InviteCode.GenerateSecret();

    private InviteCode Code => new(HOST_ID, secret);

    [TestCleanup]
    public void Cleanup()
    {
        foreach (IDisposable disposable in disposables.AsEnumerable().Reverse())
        {
            disposable.Dispose();
        }
        gameServer.Dispose();
    }

    [TestMethod]
    public async Task ShouldKeepPlayersApart()
    {
        await StartServerAsync();
        using UdpClient gameA = await ConnectGameAsync(PLAYER_A);
        using UdpClient gameB = await ConnectGameAsync(PLAYER_B);

        await gameA.SendAsync(new byte[] { 1 });
        UdpReceiveResult fromA = await ReceiveAsync(gameServer);
        await gameB.SendAsync(new byte[] { 2 });
        UdpReceiveResult fromB = await ReceiveAsync(gameServer);

        fromA.Buffer.Should().Equal(1);
        fromB.Buffer.Should().Equal(2);
        registry.GetPeerId(fromA.RemoteEndPoint).Should().Be(PLAYER_A);
        registry.GetPeerId(fromB.RemoteEndPoint).Should().Be(PLAYER_B);

        await gameServer.SendAsync(new byte[] { 20 }, fromB.RemoteEndPoint);
        await gameServer.SendAsync(new byte[] { 10 }, fromA.RemoteEndPoint);
        (await ReceiveAsync(gameA)).Buffer.Should().Equal(10);
        (await ReceiveAsync(gameB)).Buffer.Should().Equal(20);
    }

    [TestMethod]
    public async Task ShouldCarryLargestLiteNetLibDatagram()
    {
        byte[] datagram = new byte[1024 + sizeof(uint)]; // Initial MTU + CRC layer
        Random.Shared.NextBytes(datagram);
        await StartServerAsync();
        using UdpClient game = await ConnectGameAsync(PLAYER_A);

        await game.SendAsync(datagram);
        UdpReceiveResult received = await ReceiveAsync(gameServer);
        await gameServer.SendAsync(received.Buffer, received.RemoteEndPoint);

        received.Buffer.Should().Equal(datagram);
        (await ReceiveAsync(game)).Buffer.Should().Equal(datagram);
    }

    [TestMethod]
    public async Task ShouldSurviveOversizedDatagram()
    {
        await StartServerAsync();
        using UdpClient game = await ConnectGameAsync(PLAYER_A);

        await game.SendAsync(new byte[2000]);
        await game.SendAsync(new byte[] { 1 });

        (await ReceiveAsync(gameServer)).Buffer.Should().Equal(1);
    }

    [TestMethod]
    public async Task ShouldSeparateConnectionsOfSamePlayer()
    {
        await StartServerAsync();
        UdpTunnelClient tunnel = await ConnectTunnelAsync(PLAYER_A);
        using UdpClient firstGame = CreateGame(tunnel);
        using UdpClient secondGame = CreateGame(tunnel);

        await firstGame.SendAsync(new byte[] { 1 });
        IPEndPoint first = (await ReceiveAsync(gameServer)).RemoteEndPoint;
        await secondGame.SendAsync(new byte[] { 2 });
        IPEndPoint second = (await ReceiveAsync(gameServer)).RemoteEndPoint;
        await gameServer.SendAsync(new byte[] { 10 }, first);
        await gameServer.SendAsync(new byte[] { 20 }, second);

        second.Should().NotBe(first);
        (await ReceiveAsync(secondGame)).Buffer.Should().Equal(20);
        registry.GetPeerId(first).Should().Be(PLAYER_A, "the game server can still have packets of the old connection");
    }

    [TestMethod]
    public async Task ShouldRejoinAfterLeaving()
    {
        await StartServerAsync(maxPeers: 1);
        IPEndPoint first;
        using (UdpTunnelClient tunnel = await ConnectTunnelAsync(PLAYER_A))
        using (UdpClient game = CreateGame(tunnel))
        {
            await game.SendAsync(new byte[] { 1 });
            first = (await ReceiveAsync(gameServer)).RemoteEndPoint;
        }

        using UdpClient rejoinedGame = await ConnectGameAsync(PLAYER_A);
        await rejoinedGame.SendAsync(new byte[] { 2 });
        UdpReceiveResult received = await ReceiveAsync(gameServer);

        received.Buffer.Should().Equal(2);
        received.RemoteEndPoint.Should().NotBe(first);
    }

    [TestMethod]
    public async Task ShouldRefuseWhenFullOrNotAllowed()
    {
        await StartServerAsync(maxPeers: 1, isPeerAllowed: id => id != PLAYER_B);

        (await Awaiting(() => ConnectTunnelAsync(PLAYER_B)).Should().ThrowAsync<P2PException>()).Which.Error.Should().Be(P2PError.REFUSED_BY_HOST);
        await ConnectTunnelAsync(PLAYER_A);
        (await Awaiting(() => ConnectTunnelAsync("playerc0000000000000000000000000")).Should().ThrowAsync<P2PException>()).Which.Error.Should().Be(P2PError.REFUSED_BY_HOST);
    }

    [TestMethod]
    public async Task ShouldFailWhenHostIsOffline()
    {
        Func<Task> connect = () => UdpTunnelClient.ConnectAsync(CreateTransport(PLAYER_A), Code, TimeSpan.FromMilliseconds(50));

        (await connect.Should().ThrowAsync<P2PException>()).Which.Error.Should().Be(P2PError.HOST_UNREACHABLE);
    }

    [TestMethod]
    public async Task ShouldRefuseOwnInviteCode()
    {
        Func<Task> connect = () => UdpTunnelClient.ConnectAsync(CreateTransport(HOST_ID), Code, timeout);

        (await connect.Should().ThrowAsync<P2PException>()).Which.Error.Should().Be(P2PError.OWN_INVITE_CODE);
    }

    [TestMethod]
    public async Task ShouldCancelConnect()
    {
        using CancellationTokenSource cancellation = new(50);
        Func<Task> connect = () => UdpTunnelClient.ConnectAsync(CreateTransport(PLAYER_A), Code, timeout, cancellation.Token);

        await connect.Should().ThrowAsync<OperationCanceledException>();
    }

    [TestMethod]
    public async Task ShouldKeepCurrentPlayersWhenNoLongerAccepting()
    {
        UdpTunnelServer server = await StartServerAsync();
        UdpTunnelClient tunnel = await ConnectTunnelAsync(PLAYER_A);
        using UdpClient game = CreateGame(tunnel);

        server.StopAccepting();
        await game.SendAsync(new byte[] { 1 });

        (await ReceiveAsync(gameServer)).Buffer.Should().Equal(1);
        await Awaiting(() => ConnectTunnelAsync(PLAYER_B)).Should().ThrowAsync<P2PException>();
        tunnel.IsOpen.Should().BeTrue();
    }

    [TestMethod]
    public async Task ShouldCloseClientWhenServerStops()
    {
        UdpTunnelServer server = await StartServerAsync();
        UdpTunnelClient tunnel = await ConnectTunnelAsync(PLAYER_A);

        server.Dispose();

        SpinWait.SpinUntil(() => !tunnel.IsOpen, timeout).Should().BeTrue();
    }

    [TestMethod]
    public async Task ShouldRemoveIdlePeers()
    {
        await StartServerAsync(maxPeers: 1, idleTimeout: TimeSpan.FromMilliseconds(100));
        UdpTunnelClient tunnel = await ConnectTunnelAsync(PLAYER_A);

        SpinWait.SpinUntil(() => !tunnel.IsOpen, timeout).Should().BeTrue();
        (await ConnectTunnelAsync(PLAYER_B)).IsOpen.Should().BeTrue();
    }

    [TestMethod]
    public async Task ShouldCarryLiteNetLibConnection()
    {
        byte[] message = new byte[50_000]; // Needs fragmentation
        Random.Shared.NextBytes(message);
        TaskCompletionSource<byte[]> serverReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<byte[]> clientReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        EventBasedNetListener serverListener = new();
        serverListener.ConnectionRequestEvent += request => request.AcceptIfKey("nitrox");
        serverListener.NetworkReceiveEvent += (peer, reader, _, _) =>
        {
            byte[] data = reader.GetRemainingBytes();
            peer.Send(data, DeliveryMethod.ReliableOrdered);
            serverReceived.TrySetResult(data);
        };
        NetManager server = new(serverListener) { UnsyncedEvents = true, IPv6Enabled = false };
        server.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0).Should().BeTrue();
        disposables.Add(new Disposable(() => server.Stop()));
        await StartServerAsync(serverPort: server.LocalPort);

        UdpTunnelClient tunnel = await ConnectTunnelAsync(PLAYER_A);
        EventBasedNetListener clientListener = new();
        clientListener.PeerConnectedEvent += peer => peer.Send(message, DeliveryMethod.ReliableOrdered);
        clientListener.NetworkReceiveEvent += (_, reader, _, _) => clientReceived.TrySetResult(reader.GetRemainingBytes());
        NetManager client = new(clientListener) { UnsyncedEvents = true, IPv6Enabled = false };
        client.Start().Should().BeTrue();
        disposables.Add(new Disposable(() => client.Stop()));
        client.Connect("127.0.0.1", tunnel.LocalPort, NetDataWriter.FromString("nitrox"));

        (await serverReceived.Task.WaitAsync(timeout)).Should().Equal(message);
        (await clientReceived.Task.WaitAsync(timeout)).Should().Equal(message);
    }

    private async Task<UdpTunnelServer> StartServerAsync(int? serverPort = null, int maxPeers = 10, Func<string, bool> isPeerAllowed = null, TimeSpan? idleTimeout = null)
    {
        UdpTunnelServer server = await UdpTunnelServer.StartAsync(CreateTransport(HOST_ID), secret, registry, new UdpTunnelServer.Options
        {
            ServerPort = serverPort ?? ((IPEndPoint)gameServer.Client.LocalEndPoint)!.Port,
            MaxPeers = maxPeers,
            IsPeerAllowed = isPeerAllowed ?? (_ => true),
            IdleTimeout = idleTimeout ?? TimeSpan.FromMinutes(1)
        });
        disposables.Add(server);
        return server;
    }

    private async Task<UdpTunnelClient> ConnectTunnelAsync(string playerId)
    {
        UdpTunnelClient tunnel = await UdpTunnelClient.ConnectAsync(CreateTransport(playerId), Code, timeout);
        disposables.Add(tunnel);
        return tunnel;
    }

    private async Task<UdpClient> ConnectGameAsync(string playerId) => CreateGame(await ConnectTunnelAsync(playerId));

    private IP2PTransport CreateTransport(string userId)
    {
        IP2PTransport transport = network.CreateTransport(userId);
        disposables.Add(transport);
        return transport;
    }

    private static UdpClient CreateGame(UdpTunnelClient tunnel)
    {
        UdpClient game = new(new IPEndPoint(IPAddress.Loopback, 0));
        game.Connect(IPAddress.Loopback, tunnel.LocalPort);
        return game;
    }

    private static async Task<UdpReceiveResult> ReceiveAsync(UdpClient client)
    {
        using CancellationTokenSource cancellation = new(timeout);
        return await client.ReceiveAsync(cancellation.Token);
    }

    private sealed class Disposable(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
