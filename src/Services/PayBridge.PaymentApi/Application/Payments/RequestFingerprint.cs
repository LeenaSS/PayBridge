using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PayBridge.PaymentApi.Application.Payments;

/// <summary>Stable SHA-256 over the semantically relevant, normalised request fields.</summary>
public static class RequestFingerprint
{
    public static string Compute(CreatePaymentRequest request)
    {
        var canonical = string.Join('|',
            request.MerchantId.Trim(),
            request.Amount.ToString("0.00", CultureInfo.InvariantCulture),
            request.Currency.Trim().ToUpperInvariant(),
            request.CustomerReference.Trim(),
            request.PaymentMethodToken.Trim());
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}
