using Nitrox.Model.Networking.P2P;
using Nitrox.Server.Subnautica.Models.Administration;
using Nitrox.Server.Subnautica.Models.Commands.ArgConverters.Core;

namespace Nitrox.Server.Subnautica.Models.Commands.ArgConverters;

/// <summary>
///     Converts a string to a <see cref="P2PUserId" />, if it looks like one.
/// </summary>
internal sealed class StringToP2PUserIdArgConverter : IArgConverter<string, P2PUserId>
{
    public Task<ConvertResult> ConvertAsync(string value) =>
        Task.FromResult(InviteCode.IsValidHostId(value)
                            ? ConvertResult.Ok(new P2PUserId(value))
                            : ConvertResult.Fail($"'{value}' is not a valid P2P user id"));
}
