namespace PayBridge.Domain.Merchants;

public class MerchantConfiguration
{
    public string MerchantId { get; set; } = default!;
    public string Name { get; set; } = default!;
    public bool IsActive { get; set; } = true;
    public decimal MaxTransactionAmount { get; set; }
    public string[] SupportedCurrencies { get; set; } = [];

    /// <summary>Percentage fee charged on settlement, e.g. 2.9 means 2.9%.</summary>
    public decimal FeePercent { get; set; }

    /// <summary>Fixed fee per transaction, in transaction currency.</summary>
    public decimal FixedFee { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public bool SupportsCurrency(string currency) =>
        SupportedCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase);
}
