using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.Domain.Payments;
using PayBridge.Infrastructure.Messaging;
using PayBridge.Infrastructure.Payments;
using PayBridge.Infrastructure.Persistence;
using PayBridge.ProcessingService.Clients;

namespace PayBridge.ProcessingService.Application;

public enum ProcessingOutcome
{
    /// <summary>Payment already terminal (duplicate / late message).</summary>
    Skipped,
    /// <summary>Already submitted to the provider; waiting for the webhook.</summary>
    AlreadySubmitted,
    FraudRejected,
    Declined,
    /// <summary>Accepted by the provider; final status arrives by webhook.</summary>
    Submitted
}

public interface IPaymentProcessor
{
    Task<ProcessingOutcome> ProcessPaymentAsync(Guid paymentId, CancellationToken ct);

    /// <summary>Called when a message is dead-lettered: fail the payment unless the provider already has it.</summary>
    Task FailPaymentPermanentlyAsync(Guid paymentId, string reason, CancellationToken ct);
}

/// <summary>
/// Processing workflow: Pending -> Processing -> fraud check (gRPC) -> provider charge (HTTP) ->
/// wait for webhook. Every step is resumable, so redelivered messages are safe (idempotent consumer).
/// </summary>
public sealed class PaymentProcessor(
    PayBridgeDbContext db,
    IPaymentLifecycle lifecycle,
    IFraudCheckService fraud,
    IPaymentProviderClient provider,
    TimeProvider clock,
    ILogger<PaymentProcessor> logger) : IPaymentProcessor
{
    public const string Source = "processing-service";

    public async Task<ProcessingOutcome> ProcessPaymentAsync(Guid paymentId, CancellationToken ct)
    {
        var activity = Activity.Current;
        activity?.SetTag("payment.id", paymentId.ToString());
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["PaymentId"] = paymentId });
        var started = Stopwatch.GetTimestamp();

        var payment = await db.Payments.FirstOrDefaultAsync(p => p.Id == paymentId, ct)
                      ?? throw new NonRetryableMessageException($"Payment {paymentId} does not exist");

        if (PaymentStateMachine.IsTerminal(payment.Status))
        {
            logger.LogInformation("Payment {PaymentId} already {Status}; skipping", paymentId, payment.Status);
            return Record(ProcessingOutcome.Skipped, started);
        }

        if (payment.Status == PaymentStatus.Processing && payment.ProviderReference is not null)
        {
            logger.LogInformation("Payment {PaymentId} already submitted as {ProviderReference}; awaiting webhook",
                paymentId, payment.ProviderReference);
            return Record(ProcessingOutcome.AlreadySubmitted, started);
        }

        if (payment.Status == PaymentStatus.Pending)
        {
            lifecycle.TransitionPayment(payment, PaymentStatus.Processing, "Processing started", Source);
            await db.SaveChangesAsync(ct);
        }

        // 1) Fraud check over gRPC.
        FraudAssessment assessment;
        using (var fraudSpan = PayBridgeTelemetry.ActivitySource.StartActivity("fraud check"))
        {
            assessment = await fraud.AssessFraudRiskAsync(new FraudCheckInput(payment.Id, payment.MerchantId, payment.Amount,
                payment.Currency, payment.CustomerReference, payment.PaymentMethodToken), ct);
            fraudSpan?.SetTag("fraud.risk_score", assessment.RiskScore);
            fraudSpan?.SetTag("fraud.approved", assessment.IsApproved);
        }

        payment.RecordFraudAssessment(assessment.RiskScore, clock.GetUtcNow());
        if (!assessment.IsApproved)
        {
            var reason = $"Fraud check rejected (score {assessment.RiskScore}: {string.Join(",", assessment.Reasons)})";
            lifecycle.TransitionPayment(payment, PaymentStatus.Failed, reason, Source);
            await db.SaveChangesAsync(ct);
            PayBridgeTelemetry.RecordPaymentOutcome("Failed", "fraud_rejected", Source);
            logger.LogWarning("Payment {PaymentId} rejected by fraud check with score {RiskScore}", paymentId, assessment.RiskScore);
            return Record(ProcessingOutcome.FraudRejected, started);
        }

        if (assessment.IsReviewRequired)
            logger.LogWarning("Payment {PaymentId} approved with manual review flag (score {RiskScore})", paymentId, assessment.RiskScore);
        await db.SaveChangesAsync(ct);

        // 2) Charge at the provider over HTTP (idempotent on payment id).
        var charge = await provider.ChargePaymentAsync(
            new ChargeCommand(payment.Id, payment.Amount, payment.Currency, payment.PaymentMethodToken), ct);

        if (!charge.IsAccepted)
        {
            if (charge.ProviderReference is not null) payment.AttachProviderReference(charge.ProviderReference, clock.GetUtcNow());
            lifecycle.TransitionPayment(payment, PaymentStatus.Failed, $"Declined by provider: {charge.DeclineReason}", Source);
            await db.SaveChangesAsync(ct);
            PayBridgeTelemetry.RecordPaymentOutcome("Failed", "provider_declined", Source);
            logger.LogWarning("Payment {PaymentId} declined by provider: {Reason}", paymentId, charge.DeclineReason);
            return Record(ProcessingOutcome.Declined, started);
        }

        payment.AttachProviderReference(charge.ProviderReference!, clock.GetUtcNow());
        await db.SaveChangesAsync(ct);
        activity?.SetTag("provider.reference", charge.ProviderReference);
        logger.LogInformation("Payment {PaymentId} submitted to provider as {ProviderReference}", paymentId, charge.ProviderReference);
        return Record(ProcessingOutcome.Submitted, started);
    }

    public async Task FailPaymentPermanentlyAsync(Guid paymentId, string reason, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var payment = await db.Payments.FirstOrDefaultAsync(p => p.Id == paymentId, ct);
        if (payment is null || PaymentStateMachine.IsTerminal(payment.Status)) return;
        if (payment.ProviderReference is not null)
        {
            logger.LogWarning("Payment {PaymentId} dead-lettered after provider submission; leaving it for the webhook", paymentId);
            return;
        }

        lifecycle.TransitionPayment(payment, PaymentStatus.Failed, $"Processing failed permanently: {reason}", Source);
        await db.SaveChangesAsync(ct);
        PayBridgeTelemetry.RecordPaymentOutcome("Failed", "processing_error", Source);
        logger.LogError("Payment {PaymentId} marked Failed after exhausting retries: {Reason}", paymentId, reason);
    }

    private static ProcessingOutcome Record(ProcessingOutcome outcome, long started)
    {
        PayBridgeTelemetry.PaymentProcessingDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds,
            new TagList { { "outcome", outcome.ToString() } });
        Activity.Current?.SetTag("processing.outcome", outcome.ToString());
        return outcome;
    }
}
