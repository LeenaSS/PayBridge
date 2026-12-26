using PayBridge.Domain.Settlements;

namespace PayBridge.PaymentApi.Application.Settlements;

public sealed class SettlementResponse
{
    public Guid Id { get; set; }
    public Guid PaymentId { get; set; }
    public string MerchantId { get; set; } = default!;
    public string Currency { get; set; } = default!;
    public decimal GrossAmount { get; set; }
    public decimal FeeAmount { get; set; }
    public decimal NetAmount { get; set; }
    public SettlementStatus Status { get; set; }
    public DateOnly SettlementDate { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class SettlementSummaryResponse
{
    public string MerchantId { get; set; } = default!;
    public string Currency { get; set; } = default!;
    public DateOnly SettlementDate { get; set; }
    public int Count { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal FeeAmount { get; set; }
    public decimal NetAmount { get; set; }
}
