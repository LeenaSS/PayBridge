using System.Text.RegularExpressions;
using PayBridge.Domain.Merchants;

namespace PayBridge.PaymentApi.Application.Payments;

/// <summary>Business validation that needs merchant configuration (shape validation is done by data annotations).</summary>
public static partial class CreatePaymentValidator
{
    [GeneratedRegex("^[A-Z]{3}$")]
    private static partial Regex CurrencyRegex();

    [GeneratedRegex("^tok_[A-Za-z0-9_]{2,120}$")]
    private static partial Regex TokenRegex();

    [GeneratedRegex("^[A-Za-z0-9_\\-:.]{8,128}$")]
    private static partial Regex IdempotencyKeyRegex();

    [GeneratedRegex("@|\\d{12,19}")]
    private static partial Regex LooksLikePiiRegex();

    public static Dictionary<string, string[]> Validate(CreatePaymentRequest request, MerchantConfiguration? merchant)
    {
        var errors = new Dictionary<string, List<string>>();
        void Add(string field, string message)
        {
            if (!errors.TryGetValue(field, out var list)) errors[field] = list = [];
            list.Add(message);
        }

        if (merchant is null) Add("merchantId", "Unknown merchant.");
        else if (!merchant.IsActive) Add("merchantId", "Merchant is not active.");

        if (request.Amount <= 0) Add("amount", "Amount must be greater than zero.");
        if (decimal.Round(request.Amount, 2) != request.Amount) Add("amount", "Amount must have at most two decimal places.");
        if (merchant is not null && request.Amount > merchant.MaxTransactionAmount)
            Add("amount", $"Amount exceeds the merchant limit of {merchant.MaxTransactionAmount}.");

        var currency = request.Currency?.ToUpperInvariant() ?? "";
        if (!CurrencyRegex().IsMatch(currency)) Add("currency", "Currency must be a 3-letter ISO-4217 code.");
        else if (merchant is not null && !merchant.SupportsCurrency(currency))
            Add("currency", $"Currency {currency} is not enabled for this merchant.");

        if (!TokenRegex().IsMatch(request.PaymentMethodToken ?? ""))
            Add("paymentMethodToken", "Payment method must be a provider token (tok_...). Raw card data is not accepted.");

        // Data minimisation: reject anything that looks like an e-mail or PAN in free-text identifiers.
        if (LooksLikePiiRegex().IsMatch(request.CustomerReference ?? ""))
            Add("customerReference", "Customer reference must be an opaque id, not an e-mail address or card number.");

        return errors.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
    }

    public static string? ValidateIdempotencyKey(string? key) =>
        string.IsNullOrWhiteSpace(key) ? "The Idempotency-Key header is required."
        : !IdempotencyKeyRegex().IsMatch(key) ? "Idempotency-Key must be 8-128 characters of [A-Za-z0-9_-:.]."
        : null;
}
