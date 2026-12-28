using Nitrox.Server.Subnautica.Models.Logging.Redaction.Core;

namespace Nitrox.Server.Subnautica.Models.Logging.Redaction;

/// <summary>
///     Anyone with the invite code can reach the server, and log files are often shared.
/// </summary>
internal sealed class InviteCodeRedactor : IRedactor
{
    public string[] RedactableKeys { get; } = ["invitecode"];

    public RedactResult Redact(ReadOnlySpan<char> value) => "********";
}
