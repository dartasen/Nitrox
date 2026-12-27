using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nitrox.Model.Configuration;
using Nitrox.Model.Core;
using Nitrox.Model.DataStructures;
using Nitrox.Model.DataStructures.Unity;
using Nitrox.Model.MultiplayerSession;
using Nitrox.Model.Subnautica.MultiplayerSession;
using Nitrox.Server.Subnautica.Models.AppEvents;
using Nitrox.Server.Subnautica.Models.Communication;
using Nitrox.Server.Subnautica.Models.Serialization;
using Nitrox.Server.Subnautica.Services;

namespace Nitrox.Server.Subnautica.Models.GameLogic;

[TestClass]
public class PlayerManagerTest
{
    private const string NAME = "Ryley";
    private const string OTHER_NAME = "Marguerit";
    private const MultiplayerSessionReservationState NAME_TAKEN = MultiplayerSessionReservationState.REJECTED | MultiplayerSessionReservationState.UNIQUE_PLAYER_NAME_CONSTRAINT_VIOLATED;

    private BanService banService = null!;
    private int nextPort;
    private PlayerManager playerManager = null!;
    private SessionManager sessionManager = null!;

    [TestInitialize]
    public async Task Initialize()
    {
        nextPort = 20000;
        // A unique save name makes sure that no ban list is found.
        ServerStartOptions startOptions = new() { SaveName = $"{nameof(PlayerManagerTest)}-{Guid.NewGuid()}" };
        banService = new BanService(new ServerJsonSerializer(NullLogger<ServerJsonSerializer>.Instance), Options.Create(startOptions), NullLogger<BanService>.Instance);
        await banService.StartAsync(CancellationToken.None);
        sessionManager = new SessionManager(new ISessionCleaner.Trigger(() => [playerManager]), NullLogger<SessionManager>.Instance);
        playerManager = new PlayerManager(sessionManager, banService, Options.Create(new SubnauticaServerOptions()), NullLogger<PlayerManager>.Instance);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await banService.StopAsync(CancellationToken.None);
        banService.Dispose();
    }

    [TestMethod]
    public async Task Disconnect_BeforePlayerCreation_ReleasesName()
    {
        SessionManager.Session session = Connect();
        Reserve(session, NAME).Should().Be(MultiplayerSessionReservationState.RESERVED);

        await sessionManager.RemoveSessionAsync(session.Id);

        playerManager.GetPlayerReservation(session.Id).Should().BeNull();
        Reserve(Connect(), NAME).Should().Be(MultiplayerSessionReservationState.RESERVED);
    }

    [TestMethod]
    public async Task Disconnect_AfterPlayerCreation_ReleasesNameAndPlayer()
    {
        SessionManager.Session session = Connect();
        Reserve(session, NAME);
        playerManager.CreatePlayerData(session.Id, out _);
        Reserve(Connect(), NAME).Should().Be(NAME_TAKEN);

        await sessionManager.RemoveSessionAsync(session.Id);

        playerManager.GetConnectedPlayers().Should().BeEmpty();
        Reserve(Connect(), NAME).Should().Be(MultiplayerSessionReservationState.RESERVED);
    }

    [TestMethod]
    public async Task Disconnect_AfterRejectedName_KeepsNameOfOtherSession()
    {
        SessionManager.Session owner = Connect();
        SessionManager.Session rejected = Connect();
        Reserve(owner, NAME);
        Reserve(rejected, NAME).Should().Be(NAME_TAKEN);

        await sessionManager.RemoveSessionAsync(rejected.Id);

        Reserve(Connect(), NAME).Should().Be(NAME_TAKEN);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Pending reservation")]
    [DataRow(true, DisplayName = "Connected player")]
    public async Task Reserve_WhenSessionAlreadyReserved_IsRejectedWithoutTakingName(bool createPlayer)
    {
        SessionManager.Session session = Connect();
        Reserve(session, NAME);
        if (createPlayer)
        {
            playerManager.CreatePlayerData(session.Id, out _);
        }

        Reserve(session, OTHER_NAME).Should().Be(MultiplayerSessionReservationState.REJECTED);

        Reserve(Connect(), OTHER_NAME).Should().Be(MultiplayerSessionReservationState.RESERVED);
        Reserve(Connect(), NAME).Should().Be(NAME_TAKEN);
        await sessionManager.RemoveSessionAsync(session.Id);
        Reserve(Connect(), NAME).Should().Be(MultiplayerSessionReservationState.RESERVED);
    }

    [TestMethod]
    public async Task Reserve_AfterSessionRemoved_IsRejectedWithoutTakingName()
    {
        SessionManager.Session session = Connect();
        await sessionManager.RemoveSessionAsync(session.Id);

        Reserve(session, NAME).Should().Be(MultiplayerSessionReservationState.REJECTED);

        sessionManager.GetSessionCount().Should().Be(0);
        Reserve(Connect(), NAME).Should().Be(MultiplayerSessionReservationState.RESERVED);
    }

    private SessionManager.Session Connect() => sessionManager.GetOrCreateSession(new IPEndPoint(IPAddress.Loopback, nextPort++));

    private MultiplayerSessionReservationState Reserve(SessionManager.Session session, string name) =>
        playerManager.ReservePlayerContext(session.Id, session.EndPoint, new PlayerSettings(new NitroxColor(1, 1, 1)), new AuthenticationContext(name, Optional.Empty)).ReservationState;
}
