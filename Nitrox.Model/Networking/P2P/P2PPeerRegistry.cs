using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;

namespace Nitrox.Model.Networking.P2P;

/// <summary>
///     Knows which local endpoints belong to a tunnel. Tunneled players reach the game server from the loopback address, so
///     without this they can't be told apart from a player on the host machine.
/// </summary>
public sealed class P2PPeerRegistry
{
    /// <summary>
    ///     How long an endpoint is remembered after its tunnel closed, as the game server might still have to handle packets from it.
    /// </summary>
    private static readonly TimeSpan closedRetention = TimeSpan.FromSeconds(60);

    private readonly Dictionary<int, Entry> entriesByPort = [];
    private readonly LockObject entriesLock = new();
    private readonly Stopwatch time = Stopwatch.StartNew();

    /// <summary>
    ///     Must be called before any datagram is sent from the endpoint.
    /// </summary>
    public void Register(int localPort, string peerId)
    {
        lock (entriesLock)
        {
            RemoveExpired();
            entriesByPort[localPort] = new Entry(peerId, null);
        }
    }

    public void MarkClosed(int localPort)
    {
        lock (entriesLock)
        {
            if (entriesByPort.TryGetValue(localPort, out Entry entry))
            {
                entriesByPort[localPort] = entry with { ClosedAt = time.Elapsed };
            }
        }
    }

    /// <summary>
    ///     Returns the user id of the remote player behind the endpoint or null if the endpoint isn't tunneled.
    /// </summary>
    public string? GetPeerId(IPEndPoint endPoint)
    {
        if (!IPAddress.Loopback.Equals(endPoint.Address.IsIPv4MappedToIPv6 ? endPoint.Address.MapToIPv4() : endPoint.Address))
        {
            return null;
        }
        lock (entriesLock)
        {
            RemoveExpired();
            return entriesByPort.TryGetValue(endPoint.Port, out Entry entry) ? entry.PeerId : null;
        }
    }

    private void RemoveExpired()
    {
        List<int>? expired = null;
        foreach (KeyValuePair<int, Entry> pair in entriesByPort)
        {
            if (pair.Value.ClosedAt is { } closedAt && time.Elapsed - closedAt > closedRetention)
            {
                (expired ??= []).Add(pair.Key);
            }
        }
        foreach (int port in expired ?? [])
        {
            entriesByPort.Remove(port);
        }
    }

    private sealed record Entry(string PeerId, TimeSpan? ClosedAt);
}
