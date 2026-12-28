using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nitrox.Model.Configuration;
using Nitrox.Model.Networking.P2P;
using Nitrox.Server.Subnautica.Models.Administration;
using Nitrox.Server.Subnautica.Models.Configuration;
using Nitrox.Server.Subnautica.Models.Serialization;
using Nitrox.Test.Model.Networking.P2P;

namespace Nitrox.Server.Subnautica.Services;

[TestClass]
public class P2PServiceTest
{
    private const string HOST_ID = "0002a1b2c3d4e5f60718293a4b5c6d7e";
    private const string PLAYER_ID = "0002ffffffffffffffffffffffffffff";
    private static readonly TimeSpan timeout = TimeSpan.FromSeconds(5);

    private readonly FakeP2PNetwork network = new();
    private readonly OptionsMonitor options = new(new SubnauticaServerOptions { EnableP2P = true, ServerPort = 50123 });
    private readonly string savePath = Path.Combine(Path.GetTempPath(), $"nitrox-test-{Guid.NewGuid():N}");
    private readonly ServerJsonSerializer serializer = new(NullLogger<ServerJsonSerializer>.Instance);
    private readonly BanService banService;

    public P2PServiceTest()
    {
        Directory.CreateDirectory(savePath);
        banService = new BanService(serializer, StartOptions, NullLogger<BanService>.Instance);
    }

    private IOptions<ServerStartOptions> StartOptions => Options.Create(new ServerStartOptions { SaveName = savePath });

    [TestInitialize]
    public Task InitializeAsync() => banService.StartAsync(CancellationToken.None);

    [TestCleanup]
    public void Cleanup() => Directory.Delete(savePath, true);

    [TestMethod]
    public async Task InviteCodeStaysTheSameAfterRestart()
    {
        P2PService first = await StartAsync();
        InviteCode code = await WaitForCodeAsync(first);
        await StopAsync(first);

        P2PService second = await StartAsync();

        (await WaitForCodeAsync(second)).Should().Be(code);
        await StopAsync(second);
    }

    [TestMethod]
    public async Task FollowsOptionWhileRunning()
    {
        options.Change(new SubnauticaServerOptions { EnableP2P = false });
        P2PService service = await StartAsync();
        await Task.Delay(100);
        service.InviteCode.Should().BeNull("P2P must be opt-in");

        options.Change(new SubnauticaServerOptions { EnableP2P = true });
        InviteCode code = await WaitForCodeAsync(service);
        (await CanConnectAsync(code)).Should().BeTrue();

        options.Change(new SubnauticaServerOptions { EnableP2P = false });
        SpinWait.SpinUntil(() => service.InviteCode == null, timeout).Should().BeTrue();
        (await CanConnectAsync(code)).Should().BeFalse();
        await StopAsync(service);
    }

    [TestMethod]
    public async Task RegeneratingRevokesPreviousCode()
    {
        P2PService service = await StartAsync();
        InviteCode previous = await WaitForCodeAsync(service);

        await service.RegenerateInviteCodeAsync();

        InviteCode current = await WaitForCodeAsync(service);
        current.Secret.Should().NotBe(previous.Secret);
        (await CanConnectAsync(previous)).Should().BeFalse();
        (await CanConnectAsync(current)).Should().BeTrue();
        await StopAsync(service);
    }

    [TestMethod]
    public async Task RefusesBannedPlayer()
    {
        P2PService service = await StartAsync();
        InviteCode code = await WaitForCodeAsync(service);
        await banService.BanAsync(new BanSubject(new P2PUserId(PLAYER_ID)), null, null, "admin", TimeSpan.Zero);

        (await CanConnectAsync(code)).Should().BeFalse();
        await StopAsync(service);
    }

    private static async Task<InviteCode> WaitForCodeAsync(P2PService service)
    {
        DateTime end = DateTime.UtcNow + timeout;
        while (service.InviteCode == null && DateTime.UtcNow < end)
        {
            await Task.Delay(10);
        }
        return service.InviteCode ?? throw new TimeoutException("No invite code");
    }

    private static async Task StopAsync(P2PService service)
    {
        await service.StopAsync(CancellationToken.None);
        await service.StoppedAsync(CancellationToken.None);
    }

    private async Task<P2PService> StartAsync()
    {
        P2PService service = new(network.CreateTransport(HOST_ID), new P2PPeerRegistry(), banService, serializer, options, StartOptions, NullLogger<P2PService>.Instance);
        await service.StartAsync(CancellationToken.None);
        await service.StartedAsync(CancellationToken.None);
        return service;
    }

    private async Task<bool> CanConnectAsync(InviteCode code)
    {
        using IP2PTransport transport = network.CreateTransport(PLAYER_ID);
        try
        {
            using UdpTunnelClient client = await UdpTunnelClient.ConnectAsync(transport, code, TimeSpan.FromMilliseconds(500), CancellationToken.None);
            return true;
        }
        catch (P2PException)
        {
            return false;
        }
    }

    private sealed class OptionsMonitor(SubnauticaServerOptions current) : IOptionsMonitor<SubnauticaServerOptions>
    {
        private Action<SubnauticaServerOptions, string> listener;

        public SubnauticaServerOptions CurrentValue { get; private set; } = current;

        public SubnauticaServerOptions Get(string name) => CurrentValue;

        public IDisposable OnChange(Action<SubnauticaServerOptions, string> newListener)
        {
            listener = newListener;
            return null;
        }

        public void Change(SubnauticaServerOptions options)
        {
            CurrentValue = options;
            listener?.Invoke(options, null);
        }
    }
}
