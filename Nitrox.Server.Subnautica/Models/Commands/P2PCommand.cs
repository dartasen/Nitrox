using System.ComponentModel;
using Nitrox.Server.Subnautica.Models.Commands.Core;
using Nitrox.Server.Subnautica.Services;

namespace Nitrox.Server.Subnautica.Models.Commands;

/// <remarks>
///     Uses the logger instead of replying, because replies aren't redacted in log files.
/// </remarks>
[RequiresOrigin(CommandOrigin.SERVER)]
internal sealed class P2PCommand(P2PService p2pService) : ICommandHandler, ICommandHandler<P2PCommand.InviteAction>
{
    private readonly P2PService p2pService = p2pService;

    [Description("Shows the invite code that lets players join without port forwarding")]
    public Task Execute(ICommandContext context)
    {
        p2pService.LogInviteCode();
        return Task.CompletedTask;
    }

    [Description("Shows the invite code, or replaces it so that the previous one stops working")]
    public async Task Execute(ICommandContext context, InviteAction action)
    {
        if (action == InviteAction.REGENERATE)
        {
            await p2pService.RegenerateInviteCodeAsync();
        }
        p2pService.LogInviteCode();
    }

    internal enum InviteAction
    {
        SHOW,
        REGENERATE
    }
}
