using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.BuildingBlocks.Security;
using PayBridge.Domain.Payments;
using PayBridge.Domain.Webhooks;
using PayBridge.Infrastructure.Payments;
using PayBridge.Infrastructure.Persistence;

namespace PayBridge.WebhookReceiver.Application;

/// <summary>Callback payload sent by the payment provider.</summary>
public sealed record ProviderWebhook
{
    [Required, StringLength(128)] public string EventId { get; init; } = default!;
    [Required, StringLength(64)] public string EventType { get; init; } = default!;
    [Required, StringLength(64)] public string ProviderReference { get; init; } = default!;

    /// <summary>Our payment id, echoed back by the provider.</summary>
    [Required] public string MerchantReference { get; init; } = default!;

    /// <summary>succeeded | failed</summary>
    [Required] public string Status { get; init; } = default!;
    public string? FailureReason { get; init; }
    public decimal Amount { get; init; }
    [Required] public string Currency { get; init; } = default!;
    public DateTimeOffset OccurredAt { get; init; }
}

public enum WebhookOutcome
{
    Applied,
    Duplicate,
    IgnoredTerminal,
    PaymentNotFound,
    Mismatch,
    Invalid
}

public interface IWebhookProcessor
{
    Task<WebhookOutcome> ProcessWebhookAsync(ProviderWebhook webhook, string rawBody, CancellationToken ct);
}

public sealed class WebhookProcessor(
    PayBridgeDbContext db,
    IPaymentLifecycle lifecycle,
    IWebhookDeduplicator deduplicator,
    TimeProvider clock,
    ILogger<WebhookProcessor> logger) : IWebhookProcessor
{
    public const string Source = "webhook-receiver";

    public async Task<WebhookOutcome> ProcessWebhookAsync(ProviderWebhook webhook, string rawBody, CancellationToken ct)
    {
        var request = Activity.Current;
        request?.SetTag("webhook.event_id", webhook.EventId);
        request?.SetTag("provider.reference", webhook.ProviderReference);

        if (!Guid.TryParse(webhook.MerchantReference, out var paymentId) || webhook.Status is not ("succeeded" or "failed"))
            return Count(WebhookOutcome.Invalid);

        request?.SetTag("payment.id", paymentId.ToString());
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["PaymentId"] = paymentId, ["EventId"] = webhook.EventId });

        // 1) Cheap duplicate check (Redis), before touching the database.
        if (await deduplicator.IsWebhookProcessedAsync(webhook.EventId, ct))
        {
            logger.LogInformation("Duplicate webhook {EventId} ignored (cache)", webhook.EventId);
            return Count(WebhookOutcome.Duplicate);
        }

        var payment = await db.Payments.FirstOrDefaultAsync(p => p.Id == paymentId, ct);
        if (payment is null)
        {
            logger.LogWarning("Webhook {EventId} references unknown payment {PaymentId}", webhook.EventId, paymentId);
            return Count(WebhookOutcome.PaymentNotFound);
        }

        // 2) The provider starts a new trace for each callback. Link this span to the trace that created
        //    the payment so Jaeger can navigate between "create payment" and "provider callback".
        var origin = TraceContext.ParseTraceParent(payment.TraceParent);
        var links = origin == default
            ? null
            : new[] { new ActivityLink(origin, new ActivityTagsCollection { ["link.type"] = "payment.origin" }) };
        using var activity = PayBridgeTelemetry.ActivitySource.StartActivity(
            "webhook process", ActivityKind.Internal, request?.Context ?? default, links: links);
        activity?.SetTag("payment.id", paymentId.ToString());
        activity?.SetTag("payment.origin_trace_id", origin == default ? null : origin.TraceId.ToHexString());
        activity?.SetTag("webhook.status", webhook.Status);

        // 3) Decide the outcome.
        var target = webhook.Status == "succeeded" ? PaymentStatus.Completed : PaymentStatus.Failed;
        var outcome = WebhookOutcome.Applied;
        if (webhook.Amount != payment.Amount || !string.Equals(webhook.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase)
            || (payment.ProviderReference is not null && payment.ProviderReference != webhook.ProviderReference))
        {
            outcome = WebhookOutcome.Mismatch;
            logger.LogError("Webhook {EventId} does not match payment {PaymentId} (amount/currency/reference); manual reconciliation required",
                webhook.EventId, paymentId);
        }
        else if (PaymentStateMachine.IsTerminal(payment.Status))
        {
            outcome = WebhookOutcome.IgnoredTerminal;
            if (payment.Status != target)
                logger.LogError("Webhook {EventId} reports {WebhookStatus} but payment {PaymentId} is already {Status}; reconciliation required",
                    webhook.EventId, webhook.Status, paymentId, payment.Status);
            else
                logger.LogInformation("Payment {PaymentId} already {Status}; webhook {EventId} has no effect", paymentId, payment.Status, webhook.EventId);
        }
        else
        {
            if (payment.ProviderReference is null) payment.AttachProviderReference(webhook.ProviderReference, clock.GetUtcNow());
            var reason = target == PaymentStatus.Completed
                ? "Provider confirmed charge"
                : $"Provider reported failure: {webhook.FailureReason ?? "unknown"}";
            lifecycle.TransitionPayment(payment, target, reason, Source);
        }

        // 4) Inbox row + payment update + outbox event committed atomically (single SaveChanges).
        db.ProcessedWebhooks.Add(new ProcessedWebhook
        {
            EventId = webhook.EventId,
            PaymentId = paymentId,
            ProviderReference = webhook.ProviderReference,
            EventType = webhook.EventType,
            PayloadHash = WebhookSignature.Sha256Hex(rawBody),
            Outcome = outcome.ToString(),
            ReceivedAt = clock.GetUtcNow()
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Another delivery of the same event won the race: nothing was applied by this one.
            logger.LogInformation("Duplicate webhook {EventId} ignored (database)", webhook.EventId);
            await deduplicator.MarkWebhookProcessedAsync(webhook.EventId, ct);
            return Count(WebhookOutcome.Duplicate);
        }

        await deduplicator.MarkWebhookProcessedAsync(webhook.EventId, ct);

        if (outcome == WebhookOutcome.Applied)
        {
            PayBridgeTelemetry.RecordPaymentOutcome(target.ToString(), target == PaymentStatus.Completed ? "provider_confirmed" : webhook.FailureReason ?? "provider_failed", Source);
            PayBridgeTelemetry.PaymentLifecycleDuration.Record((clock.GetUtcNow() - payment.CreatedAt).TotalSeconds,
                new TagList { { "status", target.ToString() } });
            logger.LogInformation("Payment {PaymentId} is now {Status} via webhook {EventId}", paymentId, target, webhook.EventId);
        }

        activity?.SetTag("webhook.outcome", outcome.ToString());
        return Count(outcome);
    }

    private static WebhookOutcome Count(WebhookOutcome outcome)
    {
        PayBridgeTelemetry.WebhooksReceived.Add(1, new TagList { { "outcome", outcome.ToString() } });
        Activity.Current?.SetTag("webhook.outcome", outcome.ToString());
        return outcome;
    }
}
