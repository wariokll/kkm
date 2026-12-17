using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

internal sealed record FixtureAdminGrant(byte[] TokenHash, DateTimeOffset ExpiresAt)
{
    internal static FixtureAdminGrant? Read(string cashierToken)
    {
        var token = Environment.GetEnvironmentVariable("EXACT_LOT_FIXTURE_MARKDOWN_ADMIN_TOKEN");
        var expires = Environment.GetEnvironmentVariable("EXACT_LOT_FIXTURE_MARKDOWN_ADMIN_EXPIRES_UTC");
        if (token is null && expires is null) return null;
        var now = DateTimeOffset.UtcNow;
        if (token is null || token == cashierToken || !Regex.IsMatch(token, "\\A[0-9a-f]{64}\\z") ||
            !DateTimeOffset.TryParseExact(expires, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var end) || end <= now || end > now.AddMinutes(10))
            throw new InvalidOperationException("Set a distinct fixture administrator token with a future UTC expiry no more than ten minutes away.");
        return new(Hash(token), end);
    }

    internal bool Accepts(string header) =>
        DateTimeOffset.UtcNow < ExpiresAt && header.StartsWith("Bearer ", StringComparison.Ordinal) &&
        CryptographicOperations.FixedTimeEquals(Hash(header[7..]), TokenHash);

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.ASCII.GetBytes(token));
}
