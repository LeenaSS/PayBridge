using System.Diagnostics;
using System.Text.Json;
using PayBridge.Domain.Events;
using PayBridge.Domain.Outbox;
using PayBridge.Infrastructure.Persistence;

namespace PayBridge.Infrastructure.Outbox;

public interface IOutboxWriter
{
    /// <summary>Adds the event to the current DbContext; it is persisted by the caller's SaveChanges/transaction.</summary>
    OutboxEvent EnqueueOutboxEvent<TEvent>(TEvent integrationEvent, string routingKey, Guid aggregateId) where TEvent : IntegrationEvent;
}

public sealed class OutboxWriter(PayBridgeDbContext db) : IOutboxWriter
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public OutboxEvent EnqueueOutboxEvent<TEvent>(TEvent integrationEvent, string routingKey, Guid aggregateId) where TEvent : IntegrationEvent
    {
        var activity = Activity.Current;
        var row = new OutboxEvent
        {
            Id = integrationEvent.EventId,
            AggregateId = aggregateId,
            EventType = typeof(TEvent).Name,
            RoutingKey = routingKey,
            Payload = JsonSerializer.Serialize(integrationEvent, JsonOptions),
            // Activity.Id is the W3C traceparent; persisting it lets the publisher continue this trace later.
            TraceParent = activity?.Id,
            TraceState = activity?.TraceStateString,
            OccurredAt = integrationEvent.OccurredAt
        };
        db.OutboxEvents.Add(row);
        return row;
    }
}
