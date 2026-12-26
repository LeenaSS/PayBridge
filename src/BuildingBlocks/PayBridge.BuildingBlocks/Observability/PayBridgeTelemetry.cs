using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace PayBridge.BuildingBlocks.Observability;

/// <summary>
/// Shared ActivitySource and custom metric instruments. Metric names follow OpenTelemetry
/// semantic naming; the Collector's Prometheus exporter turns <c>paybridge.payments.requests</c>
/// into <c>paybridge_payments_requests_total</c>.
/// </summary>
public static class PayBridgeTelemetry
{
    public const string SourceName = "PayBridge";
    public const string MeterName = "PayBridge";

    public static readonly ActivitySource ActivitySource = new(SourceName, "1.0.0");
    public static readonly Meter Meter = new(MeterName, "1.0.0");

    // Payments
    public static readonly Counter<long> PaymentRequests =
        Meter.CreateCounter<long>("paybridge.payments.requests", "{request}", "Payment creation requests received by the API.");
    public static readonly Counter<long> PaymentsSucceeded =
        Meter.CreateCounter<long>("paybridge.payments.succeeded", "{payment}", "Payments that reached Completed.");
    public static readonly Counter<long> PaymentsFailed =
        Meter.CreateCounter<long>("paybridge.payments.failed", "{payment}", "Payments that reached Failed.");
    public static readonly Histogram<double> PaymentProcessingDuration =
        Meter.CreateHistogram<double>("paybridge.payment.processing.duration", "s", "Time spent in the processing workflow (fraud + provider).");
    public static readonly Histogram<double> PaymentLifecycleDuration =
        Meter.CreateHistogram<double>("paybridge.payment.lifecycle.duration", "s", "Time from payment creation to a terminal status.");
    public static readonly Counter<long> IdempotentReplays =
        Meter.CreateCounter<long>("paybridge.idempotency.replays", "{request}", "Create requests answered from the idempotency store.");

    // Resilience
    public static readonly Counter<long> RetryAttempts =
        Meter.CreateCounter<long>("paybridge.retry.attempts", "{attempt}", "Retry attempts by dependency.");

    // Messaging
    public static readonly Counter<long> MessagesPublished =
        Meter.CreateCounter<long>("paybridge.messages.published", "{message}", "Messages published to RabbitMQ.");
    public static readonly Counter<long> MessagesConsumed =
        Meter.CreateCounter<long>("paybridge.messages.consumed", "{message}", "Messages consumed, tagged by outcome.");
    public static readonly Counter<long> MessagesDeadLettered =
        Meter.CreateCounter<long>("paybridge.messages.dead_lettered", "{message}", "Messages moved to a dead letter queue.");
    public static readonly Histogram<double> MessageProcessingDuration =
        Meter.CreateHistogram<double>("paybridge.message.processing.duration", "s", "Consumer handler duration.");

    // Webhooks / fraud / settlement
    public static readonly Counter<long> WebhooksReceived =
        Meter.CreateCounter<long>("paybridge.webhooks.received", "{webhook}", "Provider webhooks received, tagged by outcome.");
    public static readonly Counter<long> FraudDecisions =
        Meter.CreateCounter<long>("paybridge.fraud.decisions", "{decision}", "Fraud decisions by result.");
    public static readonly Counter<long> SettlementsCreated =
        Meter.CreateCounter<long>("paybridge.settlements.created", "{settlement}", "Settlement records persisted.");

    private static long _outboxPending;

    static PayBridgeTelemetry()
    {
        Meter.CreateObservableGauge("paybridge.circuit_breaker.state", CircuitBreakerStateRegistry.Observe,
            description: "Circuit breaker state per dependency: 0=closed, 1=open, 2=half-open, 3=isolated.");
        Meter.CreateObservableGauge("paybridge.outbox.pending", () => Interlocked.Read(ref _outboxPending), "{event}",
            "Outbox events not yet published.");
    }

    public static void SetOutboxPending(long count) => Interlocked.Exchange(ref _outboxPending, count);

    public static void RecordPaymentOutcome(string status, string reason, string source)
    {
        var tags = new TagList { { "reason", reason }, { "source", source } };
        if (status == "Completed") PaymentsSucceeded.Add(1, tags);
        else if (status == "Failed") PaymentsFailed.Add(1, tags);
    }
}
