using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.Domain.Events;
using PayBridge.Domain.Settlements;
using PayBridge.Infrastructure.Caching;
using PayBridge.Infrastructure.Messaging;
using PayBridge.Infrastructure.Persistence;

namespace PayBridge.SettlementService.Application;

public enum SettlementOutcome
{
    Created,
    AlreadySettled
}

public interface ISettlementWriter
{
    Task<SettlementOutcome> RecordSettlementAsync(PaymentCompletedEvent completedEvent, CancellationToken ct);
}

/// <summary>Turns a completed payment into a settlement record (fees per merchant config, T+1 date).</summary>
public sealed class SettlementWriter(
    PayBridgeDbContext db,
    IMerchantConfigurationProvider merchants,
    TimeProvider clock,
    ILogger<SettlementWriter> logger) : ISettlementWriter
{
    private static readonly System.Diagnostics.Metrics.Counter<double> SettledVolume =
        PayBridgeTelemetry.Meter.CreateCounter<double>("paybridge.settlements.gross_amount", "{currency_unit}", "Gross amount scheduled for settlement.");

    public async Task<SettlementOutcome> RecordSettlementAsync(PaymentCompletedEvent completedEvent, CancellationToken ct)
    {
        Activity.Current?.SetTag("payment.id", completedEvent.PaymentId.ToString());
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["PaymentId"] = completedEvent.PaymentId });

        // Idempotent consumer: the unique index on payment_id is the real guard, this read avoids the exception path.
        if (await db.SettlementRecords.AnyAsync(s => s.PaymentId == completedEvent.PaymentId, ct))
        {
            logger.LogInformation("Settlement for payment {PaymentId} already exists; skipping duplicate event {EventId}", completedEvent.PaymentId, completedEvent.EventId);
            return SettlementOutcome.AlreadySettled;
        }

        var merchant = await merchants.GetMerchantConfigurationAsync(completedEvent.MerchantId, ct)
                       ?? throw new NonRetryableMessageException($"Unknown merchant {completedEvent.MerchantId}");

        var amounts = SettlementCalculator.Calculate(completedEvent.Amount, merchant);
        var record = new SettlementRecord
        {
            Id = Guid.CreateVersion7(),
            PaymentId = completedEvent.PaymentId,
            MerchantId = completedEvent.MerchantId,
            Currency = completedEvent.Currency,
            GrossAmount = amounts.Gross,
            FeeAmount = amounts.Fee,
            NetAmount = amounts.Net,
            Status = SettlementStatus.Scheduled,
            SettlementDate = SettlementCalculator.NextSettlementDate(completedEvent.CompletedAt),
            SourceEventId = completedEvent.EventId,
            CreatedAt = clock.GetUtcNow()
        };
        db.SettlementRecords.Add(record);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            logger.LogInformation("Concurrent duplicate settlement for payment {PaymentId} ignored", completedEvent.PaymentId);
            return SettlementOutcome.AlreadySettled;
        }

        PayBridgeTelemetry.SettlementsCreated.Add(1, new TagList { { "currency", record.Currency } });
        SettledVolume.Add((double)record.GrossAmount, new TagList { { "currency", record.Currency } });
        logger.LogInformation("Settlement {SettlementId} scheduled for {SettlementDate}: gross {Gross} fee {Fee} net {Net} {Currency}",
            record.Id, record.SettlementDate, record.GrossAmount, record.FeeAmount, record.NetAmount, record.Currency);
        return SettlementOutcome.Created;
    }
}
