using System.IO;
using Nitrox.Model.Networking.P2P;
using Nitrox.Server.Subnautica.Models.Administration;
using Nitrox.Server.Subnautica.Models.Serialization;

namespace Nitrox.Server.Subnautica.Services;

/// <summary>
///     Lets players join with an invite code instead of an IP address, if <see cref="SubnauticaServerOptions.EnableP2P" /> is
///     set. This doesn't need an open port on the router.
/// </summary>
internal sealed class P2PService(
    IP2PTransport transport,
    P2PPeerRegistry registry,
    BanService banService,
    ServerJsonSerializer serializer,
    IOptionsMonitor<SubnauticaServerOptions> optionsProvider,
    IOptions<ServerStartOptions> startOptions,
    ILogger<P2PService> logger) : BackgroundService, IHostedLifecycleService
{
    private static readonly TimeSpan minRetryDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan slowLoginDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan maxRetryDelay = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim optionsChanged = new(0, 1);
    private readonly TaskCompletionSource serverStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim tunnelLock = new(1, 1);
    private string? hostId;
    private UdpTunnelServer? tunnel;

    /// <summary>
    ///     The code that players need to join, or null if the server can't be joined through P2P (yet).
    /// </summary>
    public InviteCode? InviteCode { get; private set; }

    private string FilePath => Path.Combine(startOptions.Value.GetServerSavePath(), $"P2PInvite{serializer.FileEnding}");

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        serverStarted.TrySetResult();
        return Task.CompletedTask;
    }

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StoppedAsync(CancellationToken cancellationToken)
    {
        if (tunnel != null)
        {
            // The last packets, which tell players that the server stopped, are still on their way.
            await Task.Delay(250, CancellationToken.None);
        }
        await tunnelLock.WaitAsync(CancellationToken.None);
        try
        {
            CloseTunnel();
        }
        finally
        {
            tunnelLock.Release();
        }
        transport.Dispose();
    }

    /// <summary>
    ///     Replaces the invite code, so that the previous one stops working. Players who already joined aren't affected.
    /// </summary>
    public async Task RegenerateInviteCodeAsync()
    {
        await tunnelLock.WaitAsync();
        try
        {
            string secret = InviteCode.GenerateSecret();
            SaveSecret(secret);
            if (tunnel != null)
            {
                UdpTunnelServer previous = tunnel;
                InviteCode = null;
                tunnel = null;
                previous.StopAccepting();
                await OpenTunnelAsync(secret);
            }
        }
        finally
        {
            tunnelLock.Release();
        }
    }

    public void LogInviteCode()
    {
        if (InviteCode is { } code)
        {
            logger.ZLogInformation($"Invite code (share it only with people you trust): {code.ToString():@InviteCode}");
        }
        else if (optionsProvider.CurrentValue.EnableP2P)
        {
            logger.ZLogInformation($"There's no invite code because the server isn't connected to Epic Online Services");
        }
        else
        {
            logger.ZLogInformation($"There's no invite code because {nameof(SubnauticaServerOptions.EnableP2P)} is off in the server settings");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await serverStarted.Task.WaitAsync(stoppingToken);
        using IDisposable? optionsListener = optionsProvider.OnChange(_ =>
        {
            try
            {
                optionsChanged.Release();
            }
            catch (SemaphoreFullException)
            {
                // Change is already going to be handled.
            }
        });

        TimeSpan retryDelay = minRetryDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait = Timeout.InfiniteTimeSpan;
            try
            {
                await ApplyOptionsAsync(stoppingToken);
                retryDelay = minRetryDelay;
            }
            catch (P2PException ex) when (ex.Error == P2PError.UNAVAILABLE)
            {
                logger.ZLogError($"Players can't join with an invite code: {ex.Message}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.ZLogWarning($"Players can't join with an invite code yet: {ex.Message}. Trying again in {retryDelay.TotalSeconds:@Seconds} seconds");
                wait = retryDelay;
                retryDelay = TimeSpan.FromTicks(long.Min(retryDelay.Ticks * 2, maxRetryDelay.Ticks));
            }
            await optionsChanged.WaitAsync(wait, stoppingToken);
        }
    }

    private async Task ApplyOptionsAsync(CancellationToken cancellationToken)
    {
        await tunnelLock.WaitAsync(cancellationToken);
        try
        {
            bool isEnabled = optionsProvider.CurrentValue.EnableP2P;
            if (isEnabled == (tunnel != null))
            {
                return;
            }
            if (!isEnabled)
            {
                CloseTunnel();
                logger.ZLogInformation($"Players can't join with an invite code anymore");
                return;
            }

            logger.ZLogInformation($"Connecting to Epic Online Services...");
            hostId = await LoginAsync(cancellationToken);
            logger.ZLogInformation($"Connected to Epic Online Services");
            if (LoadSecret() is not { } secret)
            {
                secret = InviteCode.GenerateSecret();
                SaveSecret(secret);
            }
            await OpenTunnelAsync(secret);
        }
        finally
        {
            tunnelLock.Release();
        }
        LogInviteCode();
    }

    private async Task<string> LoginAsync(CancellationToken cancellationToken)
    {
        Task<string> login = transport.LoginAsync(cancellationToken);
        if (await Task.WhenAny(login, Task.Delay(slowLoginDelay, cancellationToken)) != login && !cancellationToken.IsCancellationRequested)
        {
            if (OperatingSystem.IsMacOS())
            {
                logger.ZLogInformation($"Still waiting for Epic Online Services. If macOS asks for access to the keychain, choose \"Always Allow\"");
            }
            else
            {
                logger.ZLogInformation($"Still waiting for Epic Online Services...");
            }
        }
        return await login;
    }

    private async Task OpenTunnelAsync(string secret)
    {
        SubnauticaServerOptions options = optionsProvider.CurrentValue;
        tunnel = await UdpTunnelServer.StartAsync(transport, secret, registry, new UdpTunnelServer.Options
        {
            ServerPort = options.ServerPort,
            MaxPeers = options.MaxConnections,
            IsPeerAllowed = userId => !banService.IsBanned(new BanSubject(new P2PUserId(userId))),
            LogWarning = message => logger.ZLogWarning($"{message}")
        });
        InviteCode = new InviteCode(hostId!, secret);
    }

    private void CloseTunnel()
    {
        InviteCode = null;
        tunnel?.Dispose();
        tunnel = null;
    }

    private string? LoadSecret()
    {
        try
        {
            string? secret = serializer.Deserialize<InviteData>(FilePath)?.Secret;
            return InviteCode.IsValidSecret(secret) ? secret : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex)
        {
            logger.ZLogWarning(ex, $"Could not load the invite code, creating a new one");
            return null;
        }
    }

    private void SaveSecret(string secret)
    {
        Directory.CreateDirectory(startOptions.Value.GetServerSavePath());
        serializer.Serialize(FilePath, new InviteData { Secret = secret });
    }

    private sealed class InviteData
    {
        public string? Secret { get; init; }
    }
}
