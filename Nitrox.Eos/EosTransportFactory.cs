using System;
using Nitrox.Model.Networking.P2P;

namespace Nitrox.Eos;

public static class EosTransportFactory
{
    /// <summary>
    ///     Creates the transport for Epic Online Services. A process can only have one, as the SDK can't be started twice.
    /// </summary>
    /// <remarks>Nothing is loaded and Epic isn't contacted until the first login.</remarks>
    public static IP2PTransport Create(Action<string> log)
    {
#if NITROX_EOS
        return new EosP2PTransport(log);
#else
        return new UnavailableP2PTransport("This build of Nitrox doesn't include Epic Online Services");
#endif
    }
}
