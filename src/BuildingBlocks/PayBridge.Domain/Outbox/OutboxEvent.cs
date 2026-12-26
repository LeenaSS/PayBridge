namespace PayBridge.Domain.Outbox;

/// <summary>
/// Transactional outbox row. Written in the same DB transaction as the business change and
/// published to RabbitMQ afterwards by the outbox publisher.
/// </summary>
public class OutboxEvent
{
    public Guid Id { get; set; }
    public Guid AggregateId { get; set; }
    public string EventType { get; set; } = default!;
    public string RoutingKey { get; set; } = default!;
    public string Payload { get; set; } = default!;

    /// <summary>W3C trace context captured when the event was written, so publishing continues the same trace.</summary>
    public string? TraceParent { get; set; }
    public string? TraceState { get; set; }

    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
}
