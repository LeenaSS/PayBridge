namespace PayBridge.Domain.Webhooks;

/// <summary>Inbox table: one row per provider webhook event id; the primary key makes duplicates impossible.</summary>
public class ProcessedWebhook
{
    public string EventId { get; set; } = default!;
    public Guid PaymentId { get; set; }
    public string ProviderReference { get; set; } = default!;
    public string EventType { get; set; } = default!;
    public string PayloadHash { get; set; } = default!;
    public string Outcome { get; set; } = default!;
    public DateTimeOffset ReceivedAt { get; set; }
}
