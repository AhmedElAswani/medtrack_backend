using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace MediTrack.Api.Services;

public static class RepresentativeInvitationTokens
{
    public const string Provider = "MediTrack";
    public const string Name = "RepresentativeInvitation";

    public static string Create(string userId) =>
        $"{userId}.{WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32))}";

    public static string Store(string token, DateTime expiresAtUtc) =>
        $"{Hash(token)}|{new DateTimeOffset(expiresAtUtc).ToUnixTimeSeconds()}";

    public static bool TryGetUserId(string? token, out string userId)
    {
        userId = string.Empty;
        if (string.IsNullOrWhiteSpace(token) || token.Length > 512)
        {
            return false;
        }

        var separator = token.LastIndexOf('.');
        if (separator <= 0 || separator == token.Length - 1)
        {
            return false;
        }

        try
        {
            var secret = WebEncoders.Base64UrlDecode(token[(separator + 1)..]);
            if (secret.Length != 32)
            {
                return false;
            }
        }
        catch (FormatException)
        {
            return false;
        }

        userId = token[..separator];
        return true;
    }

    public static bool Matches(
        string token,
        string? storedValue,
        DateTime nowUtc,
        out DateTime expiresAtUtc)
    {
        expiresAtUtc = default;
        if (storedValue is null)
        {
            return false;
        }

        var separator = storedValue.IndexOf('|');
        if (separator != 64
            || !long.TryParse(storedValue[(separator + 1)..], out var expiresAt))
        {
            return false;
        }

        var storedHash = storedValue[..separator];
        var actualHash = Hash(token);
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(storedHash),
                Encoding.ASCII.GetBytes(actualHash)))
        {
            return false;
        }

        expiresAtUtc = DateTimeOffset.FromUnixTimeSeconds(expiresAt).UtcDateTime;
        return expiresAtUtc > nowUtc;
    }

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
