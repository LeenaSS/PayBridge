using System.ComponentModel.DataAnnotations;

namespace PayBridge.PaymentApi.Application.Merchants;

public sealed class MerchantRequest
{
    /// <example>merchant_new</example>
    [Required, StringLength(64, MinimumLength = 3), RegularExpression("^[a-z0-9_]+$")]
    public string MerchantId { get; set; } = default!;

    [Required, StringLength(200)]
    public string Name { get; set; } = default!;

    public bool IsActive { get; set; } = true;

    [Range(typeof(decimal), "0.01", "1000000")]
    public decimal MaxTransactionAmount { get; set; }

    [Required, MinLength(1)]
    public string[] SupportedCurrencies { get; set; } = [];

    [Range(typeof(decimal), "0", "100")]
    public decimal FeePercent { get; set; }

    [Range(typeof(decimal), "0", "1000")]
    public decimal FixedFee { get; set; }
}

public sealed class MerchantResponse
{
    public string MerchantId { get; set; } = default!;
    public string Name { get; set; } = default!;
    public bool IsActive { get; set; }
    public decimal MaxTransactionAmount { get; set; }
    public string[] SupportedCurrencies { get; set; } = [];
    public decimal FeePercent { get; set; }
    public decimal FixedFee { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
