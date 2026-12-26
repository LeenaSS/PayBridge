namespace PayBridge.Domain.Events;

/// <summary>Routing keys on the <c>paybridge.events</c> topic exchange.</summary>
public static class PaymentRoutingKeys
{
    public const string Initiated = "payment.initiated";
    public const string Completed = "payment.completed";
    public const string Failed = "payment.failed";
    public const string Cancelled = "payment.cancelled";
}

public abstract record IntegrationEvent
{
    public Guid EventId { get; init; } = Guid.NewGuid();
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record PaymentInitiatedEvent : IntegrationEvent
{
    public required Guid PaymentId { get; init; }
    public required string MerchantId { get; init; }
    public required decimal Amount { get; init; }
    public required string Currency { get; init; }
}

public sealed record PaymentCompletedEvent : IntegrationEvent
{
    public required Guid PaymentId { get; init; }
    public required string MerchantId { get; init; }
    public required decimal Amount { get; init; }
    public required string Currency { get; init; }
    public string? ProviderReference { get; init; }
    public required DateTimeOffset CompletedAt { get; init; }
}

public sealed record PaymentFailedEvent : IntegrationEvent
{
    public required Guid PaymentId { get; init; }
    public required string MerchantId { get; init; }
    public required decimal Amount { get; init; }
    public required string Currency { get; init; }
    public required string Reason { get; init; }
}

public sealed record PaymentCancelledEvent : IntegrationEvent
{
    public required Guid PaymentId { get; init; }
    public required string MerchantId { get; init; }
}
