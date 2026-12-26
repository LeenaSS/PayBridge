namespace PayBridge.Domain.Settlements;

public enum SettlementStatus
{
    Scheduled,
    Settled
}

public class SettlementRecord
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

    /// <summary>Id of the integration event that produced this record (consumer idempotency / audit).</summary>
    public Guid SourceEventId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
