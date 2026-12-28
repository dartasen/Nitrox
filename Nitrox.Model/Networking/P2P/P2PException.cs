using System;

namespace Nitrox.Model.Networking.P2P;

public enum P2PError
{
    /// <summary>
    ///     This build, or this machine, can't use peer-to-peer connections.
    /// </summary>
    UNAVAILABLE,
    LOGIN_FAILED,

    /// <summary>
    ///     The host didn't answer: it's offline or the invite code was revoked.
    /// </summary>
    HOST_UNREACHABLE,

    /// <summary>
    ///     The host answered but no direct connection could be made between both networks.
    /// </summary>
    DIRECT_CONNECTION_FAILED,
    REFUSED_BY_HOST,

    /// <summary>
    ///     The invite code belongs to the current player.
    /// </summary>
    OWN_INVITE_CODE
}

public sealed class P2PException(P2PError error, string message, Exception? innerException = null) : Exception(message, innerException)
{
    public P2PError Error { get; } = error;
}
