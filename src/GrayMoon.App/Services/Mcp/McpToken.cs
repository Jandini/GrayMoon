using System.Security.Cryptography;
using System.Text;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// The bearer token of an MCP grant: 256 random bits, base64url, with a fixed prefix so it is recognisable in a
/// leaked file. Only <see cref="Hash"/> of it is stored; it is shown once and compared in constant time.
/// </summary>
public static class McpToken
{
    public const string Prefix = "gmcp_";

    public static string Create()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Prefix + Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Lower-case hex SHA-256 of the token's UTF-8 bytes.</summary>
    public static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Constant-time comparison of two hashes produced by <see cref="Hash"/>.</summary>
    public static bool HashesEqual(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));

    /// <summary>The token of an <c>Authorization: Bearer ...</c> header value; null when the header is not a bearer token.</summary>
    public static string? FromAuthorizationHeader(string? header)
    {
        if (string.IsNullOrEmpty(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        var token = header["Bearer ".Length..].Trim();
        // A token is short; a long header is not one of ours and is not hashed.
        return token.Length is > 0 and <= 128 ? token : null;
    }
}
