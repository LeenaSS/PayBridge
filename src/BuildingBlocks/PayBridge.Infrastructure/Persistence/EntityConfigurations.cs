using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PayBridge.Domain.Merchants;
using PayBridge.Domain.Outbox;
using PayBridge.Domain.Payments;
using PayBridge.Domain.Settlements;
using PayBridge.Domain.Webhooks;

namespace PayBridge.Infrastructure.Persistence;

// Column names are snake_case (EFCore.NamingConventions), so raw SQL in check constraints uses snake_case.

internal sealed class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.ToTable("payments", t =>
        {
            t.HasCheckConstraint("ck_payments_amount_positive", "amount > 0");
            t.HasCheckConstraint("ck_payments_currency_format", "currency ~ '^[A-Z]{3}$'");
            t.HasCheckConstraint("ck_payments_risk_score_range", "fraud_risk_score IS NULL OR fraud_risk_score BETWEEN 0 AND 100");
        });
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Property(p => p.MerchantId).HasMaxLength(64).IsRequired();
        builder.Property(p => p.Amount).HasPrecision(18, 2);
        builder.Property(p => p.Currency).HasMaxLength(3).IsFixedLength().IsRequired();
        builder.Property(p => p.CustomerReference).HasMaxLength(128).IsRequired();
        builder.Property(p => p.PaymentMethodToken).HasMaxLength(128).IsRequired();
        builder.Property(p => p.IdempotencyKey).HasMaxLength(128).IsRequired();
        builder.Property(p => p.RequestFingerprint).HasMaxLength(64).IsRequired();
        builder.Property(p => p.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(p => p.ProviderReference).HasMaxLength(64);
        builder.Property(p => p.FailureReason).HasMaxLength(256);
        builder.Property(p => p.TraceParent).HasMaxLength(64);
        builder.Property(p => p.Version).IsRowVersion(); // PostgreSQL xmin system column

        // Idempotency: a merchant can never create two payments with the same key.
        builder.HasIndex(p => new { p.MerchantId, p.IdempotencyKey }).IsUnique();
        builder.HasIndex(p => p.ProviderReference).IsUnique().HasFilter("provider_reference IS NOT NULL");
        builder.HasIndex(p => new { p.Status, p.CreatedAt });
        builder.HasIndex(p => new { p.MerchantId, p.CreatedAt });

        builder.HasOne<MerchantConfiguration>().WithMany().HasForeignKey(p => p.MerchantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PaymentHistoryConfiguration : IEntityTypeConfiguration<PaymentHistoryEntry>
{
    public void Configure(EntityTypeBuilder<PaymentHistoryEntry> builder)
    {
        builder.ToTable("payment_history");
        builder.HasKey(h => h.Id);
        builder.Property(h => h.Id).UseIdentityAlwaysColumn();
        builder.Property(h => h.FromStatus).HasConversion<string>().HasMaxLength(32);
        builder.Property(h => h.ToStatus).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(h => h.Reason).HasMaxLength(256).IsRequired();
        builder.Property(h => h.Source).HasMaxLength(64).IsRequired();
        builder.Property(h => h.TraceId).HasMaxLength(32);
        builder.HasIndex(h => new { h.PaymentId, h.OccurredAt });
        builder.HasOne<Payment>().WithMany().HasForeignKey(h => h.PaymentId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class MerchantConfigurationConfiguration : IEntityTypeConfiguration<MerchantConfiguration>
{
    public void Configure(EntityTypeBuilder<MerchantConfiguration> builder)
    {
        builder.ToTable("merchant_configurations", t =>
        {
            t.HasCheckConstraint("ck_merchant_fee_percent_range", "fee_percent >= 0 AND fee_percent <= 100");
            t.HasCheckConstraint("ck_merchant_fixed_fee_non_negative", "fixed_fee >= 0");
            t.HasCheckConstraint("ck_merchant_max_amount_positive", "max_transaction_amount > 0");
        });
        builder.HasKey(m => m.MerchantId);
        builder.Property(m => m.MerchantId).HasMaxLength(64);
        builder.Property(m => m.Name).HasMaxLength(200).IsRequired();
        builder.Property(m => m.MaxTransactionAmount).HasPrecision(18, 2);
        builder.Property(m => m.FeePercent).HasPrecision(5, 2);
        builder.Property(m => m.FixedFee).HasPrecision(18, 2);
        builder.Property(m => m.SupportedCurrencies).HasColumnType("text[]");
    }
}

internal sealed class SettlementRecordConfiguration : IEntityTypeConfiguration<SettlementRecord>
{
    public void Configure(EntityTypeBuilder<SettlementRecord> builder)
    {
        builder.ToTable("settlement_records", t =>
        {
            t.HasCheckConstraint("ck_settlement_amounts", "gross_amount > 0 AND fee_amount >= 0 AND net_amount = gross_amount - fee_amount");
        });
        builder.HasKey(s => s.Id);
        builder.Property(s => s.MerchantId).HasMaxLength(64).IsRequired();
        builder.Property(s => s.Currency).HasMaxLength(3).IsFixedLength().IsRequired();
        builder.Property(s => s.GrossAmount).HasPrecision(18, 2);
        builder.Property(s => s.FeeAmount).HasPrecision(18, 2);
        builder.Property(s => s.NetAmount).HasPrecision(18, 2);
        builder.Property(s => s.Status).HasConversion<string>().HasMaxLength(32);

        // One settlement per payment: makes the RabbitMQ consumer idempotent at the database level.
        builder.HasIndex(s => s.PaymentId).IsUnique();
        builder.HasIndex(s => new { s.MerchantId, s.SettlementDate });
        builder.HasOne<Payment>().WithMany().HasForeignKey(s => s.PaymentId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class OutboxEventConfiguration : IEntityTypeConfiguration<OutboxEvent>
{
    public void Configure(EntityTypeBuilder<OutboxEvent> builder)
    {
        builder.ToTable("outbox_events");
        builder.HasKey(o => o.Id);
        builder.Property(o => o.EventType).HasMaxLength(128).IsRequired();
        builder.Property(o => o.RoutingKey).HasMaxLength(128).IsRequired();
        builder.Property(o => o.Payload).HasColumnType("jsonb").IsRequired();
        builder.Property(o => o.TraceParent).HasMaxLength(64);
        builder.Property(o => o.TraceState).HasMaxLength(256);
        builder.Property(o => o.LastError).HasMaxLength(1000);

        // Partial index keeps the publisher's polling query cheap regardless of table size.
        builder.HasIndex(o => o.OccurredAt).HasFilter("processed_at IS NULL").HasDatabaseName("ix_outbox_events_unprocessed");
        builder.HasIndex(o => o.AggregateId);
    }
}

internal sealed class ProcessedWebhookConfiguration : IEntityTypeConfiguration<ProcessedWebhook>
{
    public void Configure(EntityTypeBuilder<ProcessedWebhook> builder)
    {
        builder.ToTable("processed_webhooks");
        builder.HasKey(w => w.EventId);
        builder.Property(w => w.EventId).HasMaxLength(128);
        builder.Property(w => w.ProviderReference).HasMaxLength(64).IsRequired();
        builder.Property(w => w.EventType).HasMaxLength(64).IsRequired();
        builder.Property(w => w.PayloadHash).HasMaxLength(64).IsRequired();
        builder.Property(w => w.Outcome).HasMaxLength(32).IsRequired();
        builder.HasIndex(w => w.PaymentId);
    }
}
