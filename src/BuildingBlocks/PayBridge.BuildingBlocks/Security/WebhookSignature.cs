using System.Security.Cryptography;
using System.Text;

namespace PayBridge.BuildingBlocks.Security;

/// <summary>
/// HMAC-SHA256 webhook signatures. Header format: <c>t={unixSeconds},v1={hex}</c> where the signed
/// payload is <c>{t}.{body}</c>; including the timestamp prevents replay of old deliveries.
/// </summary>
public static class WebhookSignature
{
    public const string HeaderName = "X-Provider-Signature";

    public static string Create(string secret, string body, DateTimeOffset timestamp)
    {
        var t = timestamp.ToUnixTimeSeconds();
        return $"t={t},v1={ComputeHex(secret, $"{t}.{body}")}";
    }

    public static bool Verify(string secret, string body, string? header, DateTimeOffset now, TimeSpan tolerance)
    {
        if (string.IsNullOrWhiteSpace(header)) return false;

        long? timestamp = null;
        string? signature = null;
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2) continue;
            if (kv[0] == "t" && long.TryParse(kv[1], out var t)) timestamp = t;
            else if (kv[0] == "v1") signature = kv[1];
        }

        if (timestamp is null || signature is null) return false;
        var age = now - DateTimeOffset.FromUnixTimeSeconds(timestamp.Value);
        if (age.Duration() > tolerance) return false;

        var expected = ComputeHex(secret, $"{timestamp}.{body}");
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(signature.ToLowerInvariant()));
    }

    public static string Sha256Hex(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string ComputeHex(string secret, string payload) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload)));
}
