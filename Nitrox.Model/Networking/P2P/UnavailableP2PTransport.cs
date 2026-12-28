using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nitrox.Model.Networking.P2P;

/// <summary>
///     Used when Nitrox was built without a peer-to-peer SDK, or when that SDK can't be loaded.
/// </summary>
public sealed class UnavailableP2PTransport(string reason) : IP2PTransport
{
    private readonly string reason = reason;

    public int MaxDatagramSize => 0;

    public Task<string> LoginAsync(CancellationToken cancellationToken = default) => Task.FromException<string>(new P2PException(P2PError.UNAVAILABLE, reason));

    public Task<IP2PSocket> OpenSocketAsync(string name, IP2PSocketHandler handler) => Task.FromException<IP2PSocket>(new P2PException(P2PError.UNAVAILABLE, reason));

    public void Dispose()
    {
    }
}
