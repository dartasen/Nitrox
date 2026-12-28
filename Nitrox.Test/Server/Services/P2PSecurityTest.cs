using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nitrox.Model.Configuration;
using Nitrox.Model.Core;
using Nitrox.Model.DataStructures.Unity;
using Nitrox.Model.MultiplayerSession;
using Nitrox.Model.Networking.P2P;
using Nitrox.Model.Subnautica.MultiplayerSession;
using Nitrox.Model.Subnautica.Packets;
using Nitrox.Server.Subnautica.Models.Administration;
using Nitrox.Server.Subnautica.Models.AppEvents;
using Nitrox.Server.Subnautica.Models.Communication;
using Nitrox.Server.Subnautica.Models.Configuration;
using Nitrox.Server.Subnautica.Models.GameLogic;
using Nitrox.Server.Subnautica.Models.Serialization;

namespace Nitrox.Server.Subnautica.Services;

/// <summary>
///     Players connected through a P2P tunnel reach the server from 127.0.0.1, so they must not be handled as local players.
/// </summary>
[TestClass]
public class P2PSecurityTest
{
    private const string P2P_USER_ID = "0002a1b2c3d4e5f60718293a4b5c6d7e";
    private static readonly IPEndPoint tunnelEndPoint = new(IPAddress.Loopback, 50001);
    private static readonly IPEndPoint localEndPoint = new(IPAddress.Loopback, 50002);

    private readonly P2PPeerRegistry registry = new();
    private readonly string savePath = Path.Combine(Path.GetTempPath(), $"nitrox-test-{Guid.NewGuid():N}");
    private readonly ServerJsonSerializer serializer = new(NullLogger<ServerJsonSerializer>.Instance);
    private readonly SessionManager sessionManager;

    private string BanFilePath => Path.Combine(savePath, $"Bans{serializer.FileEnding}");

    public P2PSecurityTest()
    {
        Directory.CreateDirectory(savePath);
        registry.Register(tunnelEndPoint.Port, P2P_USER_ID);
        sessionManager = new SessionManager(new ISessionCleaner.Trigger(() => []), registry, NullLogger<SessionManager>.Instance);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(savePath, true);

    [TestMethod]
    public void OnlyRealLocalPlayerIsOnHostMachine()
    {
        sessionManager.IsOnHostMachine(sessionManager.GetOrCreateSession(localEndPoint).Id).Should().BeTrue();
        sessionManager.IsOnHostMachine(sessionManager.GetOrCreateSession(tunnelEndPoint).Id).Should().BeFalse();
    }

    [TestMethod]
    public void TunneledPlayerStaysTunneledAfterTunnelClosed()
    {
        SessionId existing = sessionManager.GetOrCreateSession(tunnelEndPoint).Id;

        registry.MarkClosed(tunnelEndPoint.Port);

        sessionManager.IsOnHostMachine(existing).Should().BeFalse();
        registry.GetPeerId(tunnelEndPoint).Should().Be(P2P_USER_ID, "a delayed packet could still create a new session");
    }

    [TestMethod]
    public async Task BanOfTunneledPlayerOnlyAppliesToThem()
    {
        BanService banService = await StartBanServiceAsync();
        PlayerManager playerManager = CreatePlayerManager(banService);

        await banService.BanAsync(new BanSubject(new P2PUserId(P2P_USER_ID)), "tunneled", "griefing", "admin", TimeSpan.Zero);

        Reserve(playerManager, tunnelEndPoint, "tunneled").ReservationState.Should().HaveFlag(MultiplayerSessionReservationState.PLAYER_BANNED);
        Reserve(playerManager, localEndPoint, "local").ReservationState.Should().Be(MultiplayerSessionReservationState.RESERVED);
    }

    [TestMethod]
    public async Task IpBanDoesNotApplyToTunneledPlayers()
    {
        BanService banService = await StartBanServiceAsync();
        PlayerManager playerManager = CreatePlayerManager(banService);

        await banService.BanAsync(new BanSubject(IPAddress.Loopback), null, null, "admin", TimeSpan.Zero);

        Reserve(playerManager, tunnelEndPoint, "tunneled").ReservationState.Should().Be(MultiplayerSessionReservationState.RESERVED);
        Reserve(playerManager, localEndPoint, "local").ReservationState.Should().HaveFlag(MultiplayerSessionReservationState.PLAYER_BANNED);
    }

    [TestMethod]
    public async Task BansSurviveRestart()
    {
        BanSubject user = new(new P2PUserId(P2P_USER_ID));
        BanSubject otherUser = new(new P2PUserId("ffffffffffffffffffffffffffffffff"));
        BanSubject ip = new(IPAddress.Parse("203.0.113.7"));
        BanService banService = await StartBanServiceAsync();
        foreach (BanSubject subject in new[] { user, otherUser, ip })
        {
            await banService.BanAsync(subject, null, null, "admin", TimeSpan.Zero);
        }
        await ((ISaveState)banService).OnEventAsync(new ISaveState.Args(savePath));

        BanService restarted = await StartBanServiceAsync();

        (await restarted.GetActiveBansAsync()).Select(ban => ban.Subject).Should().BeEquivalentTo([user, otherUser, ip]);
        (await restarted.UnbanAsync(user)).Should().BeTrue();
        restarted.IsBanned(user).Should().BeFalse();
        restarted.IsBanned(otherUser).Should().BeTrue();
    }

    [TestMethod]
    public async Task LoadsBanFileFromBeforeP2P()
    {
        await File.WriteAllTextAsync(BanFilePath, """{"Bans":[{"IP":"203.0.113.7","PlayerName":"old","Reason":"","BannedBy":"admin","BannedAtUtc":"2026-01-01T00:00:00+00:00","ExpiresAtUtc":null}]}""");

        BanService banService = await StartBanServiceAsync();

        banService.IsBanned(new BanSubject(IPAddress.Parse("203.0.113.7"))).Should().BeTrue();
    }

    private async Task<BanService> StartBanServiceAsync()
    {
        BanService banService = new(serializer, Options.Create(new ServerStartOptions { SaveName = savePath }), NullLogger<BanService>.Instance);
        await banService.StartAsync(CancellationToken.None);
        return banService;
    }

    private PlayerManager CreatePlayerManager(BanService banService) =>
        new(sessionManager, banService, Options.Create(new SubnauticaServerOptions()), NullLogger<PlayerManager>.Instance);

    private MultiplayerSessionReservation Reserve(PlayerManager playerManager, IPEndPoint endPoint, string name) =>
        playerManager.ReservePlayerContext(sessionManager.GetOrCreateSession(endPoint).Id, endPoint, new PlayerSettings(new NitroxColor(1, 1, 1)), new AuthenticationContext(name, default));
}
