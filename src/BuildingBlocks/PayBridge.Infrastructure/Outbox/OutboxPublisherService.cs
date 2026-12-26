using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.Domain.Outbox;
using PayBridge.Infrastructure.Messaging;
using PayBridge.Infrastructure.Persistence;

namespace PayBridge.Infrastructure.Outbox;

public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";
    public int PollingIntervalMs { get; set; } = 500;
    public int BatchSize { get; set; } = 50;
    public int MaxAttempts { get; set; } = 20;
}

/// <summary>
/// Relays committed outbox rows to RabbitMQ. Rows are claimed with <c>FOR UPDATE SKIP LOCKED</c>,
/// so several service instances (or several services sharing the table) can publish concurrently
/// without double-claiming. Delivery is at-least-once; consumers are idempotent.
/// </summary>
public sealed class OutboxPublisherService(
    IServiceScopeFactory scopeFactory,
    IMessagePublisher publisher,
    IOptions<OutboxOptions> options,
    TimeProvider clock,
    ILogger<OutboxPublisherService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var outboxOptions = options.Value;
        while (!stoppingToken.IsCancellationRequested)
        {
            var published = 0;
            try
            {
                published = await PublishPendingOutboxEventsAsync(outboxOptions, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Outbox publishing cycle failed");
            }

            // A full batch means there is probably more work: loop immediately.
            if (published < outboxOptions.BatchSize)
                await Task.Delay(outboxOptions.PollingIntervalMs, stoppingToken).ContinueWith(_ => { });
        }
    }

    public async Task<int> PublishPendingOutboxEventsAsync(OutboxOptions outboxOptions, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PayBridgeDbContext>();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var batch = await db.OutboxEvents
            .FromSql($"""
                      SELECT * FROM outbox_events
                      WHERE processed_at IS NULL AND attempts < {outboxOptions.MaxAttempts}
                      ORDER BY occurred_at
                      LIMIT {outboxOptions.BatchSize}
                      FOR UPDATE SKIP LOCKED
                      """)
            .ToListAsync(ct);

        var published = 0;
        foreach (var outboxEvent in batch)
        {
            if (await TryPublishOutboxEventAsync(outboxEvent, ct)) published++;
        }

        if (batch.Count > 0) await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var pending = await db.OutboxEvents.CountAsync(e => e.ProcessedAt == null, ct);
        PayBridgeTelemetry.SetOutboxPending(pending);
        return published;
    }

    private async Task<bool> TryPublishOutboxEventAsync(OutboxEvent outboxEvent, CancellationToken ct)
    {
        // Continue the trace of the request that wrote the event.
        var parent = TraceContext.ParseTraceParent(outboxEvent.TraceParent, outboxEvent.TraceState);
        using var activity = PayBridgeTelemetry.ActivitySource.StartActivity(
            $"{outboxEvent.RoutingKey} publish", ActivityKind.Producer, parent);
        activity?.SetTag("messaging.system", "rabbitmq");
        activity?.SetTag("messaging.operation.type", "publish");
        activity?.SetTag("messaging.destination.name", RabbitMqTopology.EventsExchange);
        activity?.SetTag("messaging.rabbitmq.destination.routing_key", outboxEvent.RoutingKey);
        activity?.SetTag("messaging.message.id", outboxEvent.Id.ToString());
        activity?.SetTag("payment.id", outboxEvent.AggregateId.ToString());

        try
        {
            await publisher.PublishMessageAsync(new OutgoingMessage(
                RabbitMqTopology.EventsExchange, outboxEvent.RoutingKey, outboxEvent.Id, outboxEvent.EventType,
                Encoding.UTF8.GetBytes(outboxEvent.Payload)), ct);

            outboxEvent.ProcessedAt = clock.GetUtcNow();
            outboxEvent.LastError = null;
            logger.LogDebug("Published outbox event {EventId} ({EventType}) for payment {PaymentId}",
                outboxEvent.Id, outboxEvent.EventType, outboxEvent.AggregateId);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outboxEvent.Attempts++;
            outboxEvent.LastError = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            PayBridgeTelemetry.RetryAttempts.Add(1, new TagList { { "dependency", "outbox-publish" } });
            logger.LogWarning(ex, "Failed to publish outbox event {EventId} (attempt {Attempt})", outboxEvent.Id, outboxEvent.Attempts);
            return false;
        }
    }
}
