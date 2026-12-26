using System.Diagnostics;
using PayBridge.Domain.Events;
using PayBridge.Domain.Payments;
using PayBridge.Infrastructure.Outbox;
using PayBridge.Infrastructure.Persistence;

namespace PayBridge.Infrastructure.Payments;

/// <summary>
/// Applies payment state changes together with their audit entry and outbox event. Nothing is saved
/// here: the caller commits everything in one transaction, which is what makes the outbox reliable.
/// </summary>
public interface IPaymentLifecycle
{
    void InitiatePayment(Payment payment, string source);

    /// <returns>False when the payment already had the requested status (idempotent no-op).</returns>
    bool TransitionPayment(Payment payment, PaymentStatus target, string reason, string source);
}

public sealed class PaymentLifecycle(PayBridgeDbContext db, IOutboxWriter outbox, TimeProvider clock) : IPaymentLifecycle
{
    public void InitiatePayment(Payment payment, string source)
    {
        db.Payments.Add(payment);
        db.PaymentHistory.Add(new PaymentHistoryEntry(payment.Id, null, PaymentStatus.Pending, "Payment created",
            source, CurrentTraceId(), payment.CreatedAt));

        outbox.EnqueueOutboxEvent(new PaymentInitiatedEvent
        {
            PaymentId = payment.Id,
            MerchantId = payment.MerchantId,
            Amount = payment.Amount,
            Currency = payment.Currency,
            OccurredAt = payment.CreatedAt
        }, PaymentRoutingKeys.Initiated, payment.Id);
    }

    public bool TransitionPayment(Payment payment, PaymentStatus target, string reason, string source)
    {
        var now = clock.GetUtcNow();
        var entry = payment.TransitionTo(target, reason, source, CurrentTraceId(), now);
        if (entry is null) return false;

        db.PaymentHistory.Add(entry);

        switch (target)
        {
            case PaymentStatus.Completed:
                outbox.EnqueueOutboxEvent(new PaymentCompletedEvent
                {
                    PaymentId = payment.Id,
                    MerchantId = payment.MerchantId,
                    Amount = payment.Amount,
                    Currency = payment.Currency,
                    ProviderReference = payment.ProviderReference,
                    CompletedAt = now,
                    OccurredAt = now
                }, PaymentRoutingKeys.Completed, payment.Id);
                break;
            case PaymentStatus.Failed:
                outbox.EnqueueOutboxEvent(new PaymentFailedEvent
                {
                    PaymentId = payment.Id,
                    MerchantId = payment.MerchantId,
                    Amount = payment.Amount,
                    Currency = payment.Currency,
                    Reason = reason,
                    OccurredAt = now
                }, PaymentRoutingKeys.Failed, payment.Id);
                break;
            case PaymentStatus.Cancelled:
                outbox.EnqueueOutboxEvent(new PaymentCancelledEvent
                {
                    PaymentId = payment.Id,
                    MerchantId = payment.MerchantId,
                    OccurredAt = now
                }, PaymentRoutingKeys.Cancelled, payment.Id);
                break;
        }

        Activity.Current?.AddEvent(new ActivityEvent("payment.status_changed", tags: new ActivityTagsCollection
        {
            ["payment.status.from"] = entry.FromStatus?.ToString(),
            ["payment.status.to"] = target.ToString()
        }));
        return true;
    }

    private static string? CurrentTraceId() => Activity.Current?.TraceId.ToHexString();
}
