using System.Net;

namespace Nitrox.Server.Subnautica.Models.Administration;

/// <summary>
///     What a ban applies to: either an IP address or a P2P user. The IP address of a P2P user isn't known, as they appear to be
///     connected from the host machine.
/// </summary>
internal readonly record struct BanSubject
{
    public IPAddress? IP { get; }
    public string? P2PUserId { get; }

    public BanSubject(IPAddress ip)
    {
        IP = ip;
    }

    public BanSubject(P2PUserId userId)
    {
        P2PUserId = userId.Value;
    }

    public static BanSubject From(IPAddress ip, string? p2pUserId) => p2pUserId == null ? new BanSubject(ip) : new BanSubject(new P2PUserId(p2pUserId));

    public override string ToString() => P2PUserId ?? IP?.ToString() ?? "";
}
