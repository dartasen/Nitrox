using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Security.Cryptography;

namespace Nitrox.Model.Networking.P2P;

/// <summary>
///     Text that lets a player reach a server through a peer-to-peer connection, without knowing its IP address.
///     Format: <c>NX1-&lt;host id&gt;-&lt;secret&gt;</c>.
/// </summary>
/// <remarks>
///     The secret names the peer-to-peer socket. A host ignores requests for any other socket, so changing the secret revokes
///     earlier codes.
/// </remarks>
public sealed record InviteCode
{
    private const string PREFIX = "NX";
    private const string CURRENT_VERSION = $"{PREFIX}1";
    private const int MIN_PART_LENGTH = 16;
    private const int MAX_PART_LENGTH = 32;

    public string HostId { get; }
    public string Secret { get; }

    public InviteCode(string hostId, string secret)
    {
        if (!IsValidPart(hostId))
        {
            throw new ArgumentException("Host id must be 16 to 32 letters or digits", nameof(hostId));
        }
        if (!IsValidPart(secret))
        {
            throw new ArgumentException("Secret must be 16 to 32 letters or digits", nameof(secret));
        }
        HostId = hostId;
        Secret = secret;
    }

    public static string GenerateSecret()
    {
        byte[] bytes = new byte[MAX_PART_LENGTH / 2];
        using RandomNumberGenerator random = RandomNumberGenerator.Create();
        random.GetBytes(bytes);
        return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    }

    public static bool IsValidSecret(string? secret) => IsValidPart(secret);

    public static bool IsValidHostId(string? hostId) => IsValidPart(hostId);

    public static bool TryParse(string? text, [NotNullWhen(true)] out InviteCode? code)
    {
        code = null;
        if (!TrySplit(text, out string[] parts) || !parts[0].Equals(CURRENT_VERSION, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        code = new InviteCode(parts[1], parts[2]);
        return true;
    }

    /// <summary>
    ///     Returns true if the text is an invite code of a version that this build doesn't know.
    /// </summary>
    public static bool IsUnsupportedVersion(string? text) => TrySplit(text, out _) && !TryParse(text, out _);

    public override string ToString() => $"{CURRENT_VERSION}-{HostId}-{Secret}";

    private static bool TrySplit(string? text, out string[] parts)
    {
        parts = text?.Trim().Split('-') ?? [];
        return parts.Length == 3 &&
               parts[0].Length > PREFIX.Length &&
               parts[0].StartsWith(PREFIX, StringComparison.OrdinalIgnoreCase) &&
               parts[0].Skip(PREFIX.Length).All(c => c is >= '0' and <= '9') &&
               IsValidPart(parts[1]) &&
               IsValidPart(parts[2]);
    }

    private static bool IsValidPart(string? part) =>
        part is { Length: >= MIN_PART_LENGTH and <= MAX_PART_LENGTH } &&
        part.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9');
}
