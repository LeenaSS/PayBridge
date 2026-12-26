using Microsoft.EntityFrameworkCore;
using PayBridge.Domain.Merchants;

namespace PayBridge.Infrastructure.Persistence;

/// <summary>Idempotent reference data used by the demo and the integration tests.</summary>
public static class DataSeeder
{
    public static IReadOnlyList<MerchantConfiguration> DemoMerchants(DateTimeOffset now) =>
    [
        new()
        {
            MerchantId = "merchant_demo", Name = "Demo Coffee Roasters", IsActive = true,
            MaxTransactionAmount = 10_000m, SupportedCurrencies = ["USD", "EUR", "GBP"],
            FeePercent = 2.9m, FixedFee = 0.30m, CreatedAt = now, UpdatedAt = now
        },
        new()
        {
            MerchantId = "merchant_books", Name = "Paper Trail Books", IsActive = true,
            MaxTransactionAmount = 2_500m, SupportedCurrencies = ["EUR"],
            FeePercent = 1.4m, FixedFee = 0.25m, CreatedAt = now, UpdatedAt = now
        },
        new()
        {
            MerchantId = "merchant_suspended", Name = "Suspended Gadgets Ltd", IsActive = false,
            MaxTransactionAmount = 1_000m, SupportedCurrencies = ["USD"],
            FeePercent = 3.5m, FixedFee = 0.50m, CreatedAt = now, UpdatedAt = now
        }
    ];

    public static async Task SeedAsync(PayBridgeDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var merchant in DemoMerchants(now))
        {
            if (!await db.MerchantConfigurations.AnyAsync(m => m.MerchantId == merchant.MerchantId, ct))
                db.MerchantConfigurations.Add(merchant);
        }
        await db.SaveChangesAsync(ct);
    }
}
