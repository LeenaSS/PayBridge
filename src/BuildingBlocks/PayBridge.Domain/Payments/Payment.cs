using PayBridge.Domain.Common;

namespace PayBridge.Domain.Payments;

/// <summary>
/// Payment aggregate root. All status changes go through <see cref="TransitionTo"/> so the
/// state machine and the audit trail can never be bypassed.
/// </summary>
public class Payment
{
    private Payment() { } // EF Core

    public Guid Id { get; private set; }
    public string MerchantId { get; private set; } = default!;
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = default!;

    /// <summary>Opaque merchant-side customer reference. Raw PII (e-mail, name, PAN) is never stored.</summary>
    public string CustomerReference { get; private set; } = default!;

    /// <summary>Tokenised payment method issued by the provider (no card data).</summary>
    public string PaymentMethodToken { get; private set; } = default!;

    public string IdempotencyKey { get; private set; } = default!;

    /// <summary>SHA-256 of the canonical create request; detects idempotency key reuse with a different body.</summary>
    public string RequestFingerprint { get; private set; } = default!;

    public PaymentStatus Status { get; private set; }
    public string? ProviderReference { get; private set; }
    public string? FailureReason { get; private set; }
    public int? FraudRiskScore { get; private set; }

    /// <summary>W3C traceparent of the request that created the payment; used for trace links.</summary>
    public string? TraceParent { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>Optimistic concurrency token (mapped to PostgreSQL xmin).</summary>
    public uint Version { get; private set; }

    public static Payment Create(
        string merchantId,
        decimal amount,
        string currency,
        string customerReference,
        string paymentMethodToken,
        string idempotencyKey,
        string requestFingerprint,
        string? traceParent,
        DateTimeOffset now)
    {
        if (amount <= 0) throw new DomainException("Amount must be greater than zero.");
        if (string.IsNullOrWhiteSpace(merchantId)) throw new DomainException("MerchantId is required.");
        if (string.IsNullOrWhiteSpace(idempotencyKey)) throw new DomainException("Idempotency key is required.");

        return new Payment
        {
            Id = Guid.CreateVersion7(now),
            MerchantId = merchantId,
            Amount = decimal.Round(amount, 2, MidpointRounding.AwayFromZero),
            Currency = currency.ToUpperInvariant(),
            CustomerReference = customerReference,
            PaymentMethodToken = paymentMethodToken,
            IdempotencyKey = idempotencyKey,
            RequestFingerprint = requestFingerprint,
            TraceParent = traceParent,
            Status = PaymentStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    /// <summary>
    /// Moves the payment to <paramref name="next"/> and returns the audit entry to persist.
    /// Returns <c>null</c> when the payment is already in the requested status (idempotent no-op).
    /// </summary>
    public PaymentHistoryEntry? TransitionTo(PaymentStatus next, string reason, string source, string? traceId, DateTimeOffset now)
    {
        if (Status == next) return null;
        if (!PaymentStateMachine.CanTransition(Status, next))
            throw new InvalidPaymentTransitionException(Id, Status, next);

        var entry = new PaymentHistoryEntry(Id, Status, next, reason, source, traceId, now);
        Status = next;
        UpdatedAt = now;

        if (next == PaymentStatus.Failed) FailureReason = Truncate(reason, 256);
        if (PaymentStateMachine.IsTerminal(next)) CompletedAt = now;
        return entry;
    }

    public void RecordFraudAssessment(int riskScore, DateTimeOffset now)
    {
        FraudRiskScore = Math.Clamp(riskScore, 0, 100);
        UpdatedAt = now;
    }

    public void AttachProviderReference(string providerReference, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(providerReference)) throw new DomainException("Provider reference is required.");
        if (ProviderReference is not null && ProviderReference != providerReference)
            throw new DomainException($"Payment {Id} already has provider reference {ProviderReference}.");
        ProviderReference = providerReference;
        UpdatedAt = now;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
