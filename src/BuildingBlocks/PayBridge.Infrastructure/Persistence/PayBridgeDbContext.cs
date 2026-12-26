using Microsoft.EntityFrameworkCore;
using PayBridge.Domain.Merchants;
using PayBridge.Domain.Outbox;
using PayBridge.Domain.Payments;
using PayBridge.Domain.Settlements;
using PayBridge.Domain.Webhooks;

namespace PayBridge.Infrastructure.Persistence;

public class PayBridgeDbContext(DbContextOptions<PayBridgeDbContext> options) : DbContext(options)
{
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<PaymentHistoryEntry> PaymentHistory => Set<PaymentHistoryEntry>();
    public DbSet<MerchantConfiguration> MerchantConfigurations => Set<MerchantConfiguration>();
    public DbSet<SettlementRecord> SettlementRecords => Set<SettlementRecord>();
    public DbSet<OutboxEvent> OutboxEvents => Set<OutboxEvent>();
    public DbSet<ProcessedWebhook> ProcessedWebhooks => Set<ProcessedWebhook>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PayBridgeDbContext).Assembly);
}
