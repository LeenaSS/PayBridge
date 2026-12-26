namespace PayBridge.Domain.Payments;

/// <summary>Immutable audit log row for every payment status change.</summary>
public class PaymentHistoryEntry
{
    private PaymentHistoryEntry() { } // EF Core

    public PaymentHistoryEntry(Guid paymentId, PaymentStatus? fromStatus, PaymentStatus toStatus, string reason,
        string source, string? traceId, DateTimeOffset occurredAt)
    {
        PaymentId = paymentId;
        FromStatus = fromStatus;
        ToStatus = toStatus;
        Reason = reason.Length > 256 ? reason[..256] : reason;
        Source = source;
        TraceId = traceId;
        OccurredAt = occurredAt;
    }

    public long Id { get; private set; }
    public Guid PaymentId { get; private set; }
    public PaymentStatus? FromStatus { get; private set; }
    public PaymentStatus ToStatus { get; private set; }
    public string Reason { get; private set; } = default!;

    /// <summary>Service that performed the change (payment-api, processing-service, webhook-receiver...).</summary>
    public string Source { get; private set; } = default!;

    public string? TraceId { get; private set; }
    public DateTimeOffset OccurredAt { get; private set; }
}
