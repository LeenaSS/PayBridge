using Microsoft.EntityFrameworkCore;
using PayBridge.Domain.Merchants;
using PayBridge.Infrastructure.Caching;
using PayBridge.Infrastructure.Persistence;
using PayBridge.PaymentApi.Application.Common;

namespace PayBridge.PaymentApi.Application.Merchants;

public interface IMerchantService
{
    Task<IReadOnlyList<MerchantResponse>> GetMerchantsAsync(CancellationToken ct);
    Task<MerchantResponse> GetMerchantByIdAsync(string merchantId, CancellationToken ct);
    Task<MerchantResponse> CreateMerchantAsync(MerchantRequest request, CancellationToken ct);
    Task<MerchantResponse> UpdateMerchantAsync(string merchantId, MerchantRequest request, CancellationToken ct);
}

public sealed class MerchantService(
    PayBridgeDbContext db,
    IMerchantConfigurationProvider cache,
    TimeProvider clock) : IMerchantService
{
    public async Task<IReadOnlyList<MerchantResponse>> GetMerchantsAsync(CancellationToken ct) =>
        (await db.MerchantConfigurations.AsNoTracking().OrderBy(m => m.MerchantId).ToListAsync(ct))
        .Select(MerchantMapper.ToResponse).ToList();

    public async Task<MerchantResponse> GetMerchantByIdAsync(string merchantId, CancellationToken ct)
    {
        // Read through the Redis cache (cache-aside) - same path the payment flow uses.
        var merchant = await cache.GetMerchantConfigurationAsync(merchantId, ct) ?? throw new NotFoundException("Merchant", merchantId);
        return MerchantMapper.ToResponse(merchant);
    }

    public async Task<MerchantResponse> CreateMerchantAsync(MerchantRequest request, CancellationToken ct)
    {
        if (await db.MerchantConfigurations.AnyAsync(m => m.MerchantId == request.MerchantId, ct))
            throw new ConflictException($"Merchant '{request.MerchantId}' already exists.");

        var now = clock.GetUtcNow();
        var merchant = new MerchantConfiguration { MerchantId = request.MerchantId, CreatedAt = now };
        ApplyMerchantRequest(merchant, request, now);
        db.MerchantConfigurations.Add(merchant);
        await db.SaveChangesAsync(ct);
        return MerchantMapper.ToResponse(merchant);
    }

    public async Task<MerchantResponse> UpdateMerchantAsync(string merchantId, MerchantRequest request, CancellationToken ct)
    {
        var merchant = await db.MerchantConfigurations.FirstOrDefaultAsync(m => m.MerchantId == merchantId, ct)
                       ?? throw new NotFoundException("Merchant", merchantId);
        ApplyMerchantRequest(merchant, request, clock.GetUtcNow());
        await db.SaveChangesAsync(ct);
        await cache.InvalidateMerchantConfigurationAsync(merchantId, ct); // write-then-invalidate keeps the cache coherent
        return MerchantMapper.ToResponse(merchant);
    }

    private static void ApplyMerchantRequest(MerchantConfiguration merchant, MerchantRequest request, DateTimeOffset now)
    {
        merchant.Name = request.Name;
        merchant.IsActive = request.IsActive;
        merchant.MaxTransactionAmount = request.MaxTransactionAmount;
        merchant.SupportedCurrencies = request.SupportedCurrencies.Select(c => c.Trim().ToUpperInvariant()).Distinct().ToArray();
        merchant.FeePercent = request.FeePercent;
        merchant.FixedFee = request.FixedFee;
        merchant.UpdatedAt = now;
    }
}
