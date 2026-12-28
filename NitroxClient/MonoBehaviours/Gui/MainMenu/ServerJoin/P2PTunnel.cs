using System;
using System.Threading;
using System.Threading.Tasks;
using Nitrox.Eos;
using Nitrox.Model.Networking.P2P;
using UnityEngine;

namespace NitroxClient.MonoBehaviours.Gui.MainMenu.ServerJoin;

/// <summary>
///     The P2P connection to the server that is being joined or played on. Must be used from the main thread.
/// </summary>
internal static class P2PTunnel
{
    private static readonly TimeSpan connectTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Lets the last packets through, so that the server knows that the player left.
    /// </summary>
    private static readonly TimeSpan closeDelay = TimeSpan.FromMilliseconds(500);

    private static CancellationTokenSource? connecting;
    private static Task lastClose = Task.CompletedTask;
    private static IP2PTransport? transport;
    private static UdpTunnelClient? tunnel;

    public static bool IsOpen => tunnel is { IsOpen: true };

    /// <summary>
    ///     Connects to the host of the invite code, replacing any earlier tunnel.
    /// </summary>
    /// <returns>Local port that leads to the server.</returns>
    /// <exception cref="P2PException">The connection couldn't be made.</exception>
    /// <exception cref="OperationCanceledException"><see cref="Close" /> was called in the meantime.</exception>
    public static async Task<int> OpenAsync(InviteCode code)
    {
        Close();
        using CancellationTokenSource cancellation = new();
        connecting = cancellation;
        try
        {
            // The new tunnel can't be opened while an earlier one to the same host exists.
            await lastClose;
            cancellation.Token.ThrowIfCancellationRequested();
            UdpTunnelClient opened = await UdpTunnelClient.ConnectAsync(GetTransport(), code, connectTimeout, cancellation.Token);
            if (cancellation.IsCancellationRequested)
            {
                opened.Dispose();
                throw new OperationCanceledException(cancellation.Token);
            }
            tunnel = opened;
            return opened.LocalPort;
        }
        finally
        {
            if (connecting == cancellation)
            {
                connecting = null;
            }
        }
    }

    public static void Close()
    {
        connecting?.Cancel();
        connecting = null;
        if (tunnel != null)
        {
            lastClose = CloseLaterAsync(tunnel);
            tunnel = null;
        }
    }

    private static async Task CloseLaterAsync(UdpTunnelClient closingTunnel)
    {
        await Task.Delay(closeDelay).ConfigureAwait(false);
        closingTunnel.Dispose();
    }

    private static IP2PTransport GetTransport()
    {
        if (transport == null)
        {
            IP2PTransport created = EosTransportFactory.Create(message => Log.Warn(message));
            Application.quitting += created.Dispose;
            transport = created;
        }
        return transport;
    }
}
