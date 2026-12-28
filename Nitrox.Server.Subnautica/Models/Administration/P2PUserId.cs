namespace Nitrox.Server.Subnautica.Models.Administration;

/// <summary>
///     Identifies a player who is connected through P2P.
/// </summary>
internal readonly record struct P2PUserId(string Value)
{
    public override string ToString() => Value;
}
