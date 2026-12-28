using System.ComponentModel;
using System.Linq;
using System.Net;
using Nitrox.Model.Core;
using Nitrox.Model.DataStructures.GameLogic;
using Nitrox.Server.Subnautica.Models.Administration;
using Nitrox.Server.Subnautica.Models.Commands.Core;
using Nitrox.Server.Subnautica.Models.Communication;
using Nitrox.Server.Subnautica.Models.GameLogic;
using Nitrox.Server.Subnautica.Services;

namespace Nitrox.Server.Subnautica.Models.Commands;

[RequiresPermission(Perms.MODERATOR)]
internal sealed class BanCommand(PlayerManager playerManager, SessionManager sessionManager, BanService banService, IKickPlayer playerKicker)
    : ICommandHandler<Player, string, TimeSpan>, ICommandHandler<IPAddress, string, TimeSpan>
{
    [Description("Bans an online player by their current IP address (or P2P user id), kicking them")]
    public async Task Execute(ICommandContext context,
                              [Description("Player to ban")] Player target,
                              [Description("Ban reason")] string reason = "",
                              [Description("Duration like 30m/12h/7d/2w, omit for permanent")]
                              TimeSpan duration = default)
    {
        IPEndPoint? endPoint = sessionManager.GetEndPoint(target.SessionId);
        if (endPoint is null)
        {
            await context.ReplyAsync($"Could not determine the IP address of '{target.Name}'");
            return;
        }

        await BanSubjectAsync(context, BanSubject.From(endPoint.Address, sessionManager.GetP2PUserId(target.SessionId)), target.Name, reason, duration);
    }

    [Description("Bans a raw IP address, kicking anyone currently connected from it")]
    public async Task Execute(ICommandContext context,
                              [Description("IP address to ban")] IPAddress target,
                              [Description("Ban reason")] string reason = "",
                              [Description("Duration like 30m/12h/7d/2w, omit for permanent")]
                              TimeSpan duration = default) =>
        await BanSubjectAsync(context, new BanSubject(target), null, reason, duration);

    /// <summary>
    ///     Bans an IP address or P2P user. Every player currently connected from it is kicked; the ban itself doesn't use the
    ///     player name so reconnecting under a different name stays blocked.
    /// </summary>
    private async Task BanSubjectAsync(ICommandContext context, BanSubject subject, string? label, string? reason, TimeSpan duration)
    {
        Player[] connectedFromSubject = playerManager.GetConnectedPlayers()
                                                     .Where(player => IsConnectedFrom(player, subject))
                                                     .ToArray();
        if (connectedFromSubject.Any(player => context.OriginId == player.SessionId))
        {
            await context.ReplyAsync("You can't ban yourself");
            return;
        }
        Player outranking = connectedFromSubject.FirstOrDefault(player => context.Permissions <= player.Permissions);
        if (outranking != null)
        {
            await context.ReplyAsync($"You're not allowed to ban {outranking.Name}");
            return;
        }
        if (NitroxEnvironment.IsReleaseMode && subject.IP?.IsPrivate() == true)
        {
            Player? player = connectedFromSubject.FirstOrDefault();
            if (player != null)
            {
                await context.ReplyAsync($"Player '{player.Name}' connected with a private IP address and can't be banned");
            }
            else
            {
                await context.ReplyAsync("IP address is private and can't be banned");
            }
            return;
        }

        label ??= connectedFromSubject.Length == 1 ? connectedFromSubject[0].Name : null;
        reason = reason?.Trim();
        await banService.BanAsync(subject, label, reason, context.OriginName, duration);
        foreach (Player player in connectedFromSubject.Where(player => player.IsOnline))
        {
            await playerKicker.KickPlayer(player.SessionId, string.IsNullOrEmpty(reason) ? "Banned" : $"Banned: {reason}");
        }

        string durationText = duration != TimeSpan.Zero ? $"for {duration}" : "permanently";
        string reasonText = string.IsNullOrEmpty(reason) ? "" : $" - {reason}";
        string targetText = string.IsNullOrEmpty(label) ? subject.ToString() : $"{label} ({subject})";
        await context.ReplyAsync($"Banned {targetText} {durationText}{reasonText}");
    }

    private bool IsConnectedFrom(Player player, BanSubject subject) =>
        sessionManager.GetEndPoint(player.SessionId) is { } endPoint &&
        BanSubject.From(endPoint.Address, sessionManager.GetP2PUserId(player.SessionId)) == subject;
}
