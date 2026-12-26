using Microsoft.EntityFrameworkCore;
using PayBridge.Infrastructure.Persistence;
using PayBridge.PaymentApi.Application.Common;

namespace PayBridge.PaymentApi.Application.Settlements;

public interface ISettlementQueryService
{
    Task<PagedResult<SettlementResponse>> GetSettlementsAsync(string? merchantId, DateOnly? date, int page, int pageSize, CancellationToken ct);
    Task<IReadOnlyList<SettlementSummaryResponse>> GetSettlementSummariesAsync(string merchantId, CancellationToken ct);
}

public sealed class SettlementQueryService(PayBridgeDbContext db) : ISettlementQueryService
{
    public async Task<PagedResult<SettlementResponse>> GetSettlementsAsync(string? merchantId, DateOnly? date, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = db.SettlementRecords.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(merchantId)) query = query.Where(s => s.MerchantId == merchantId);
        if (date is not null) query = query.Where(s => s.SettlementDate == date);

        var total = await query.LongCountAsync(ct);
        var items = await query.OrderByDescending(s => s.CreatedAt)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(s => new SettlementResponse
            {
                Id = s.Id,
                PaymentId = s.PaymentId,
                MerchantId = s.MerchantId,
                Currency = s.Currency,
                GrossAmount = s.GrossAmount,
                FeeAmount = s.FeeAmount,
                NetAmount = s.NetAmount,
                Status = s.Status,
                SettlementDate = s.SettlementDate,
                CreatedAt = s.CreatedAt
            })
            .ToListAsync(ct);
        return PagedResults.Create<SettlementResponse>(items, page, pageSize, total);
    }

    public async Task<IReadOnlyList<SettlementSummaryResponse>> GetSettlementSummariesAsync(string merchantId, CancellationToken ct) =>
        await db.SettlementRecords.AsNoTracking()
            .Where(s => s.MerchantId == merchantId)
            .GroupBy(s => new { s.MerchantId, s.Currency, s.SettlementDate })
            .OrderByDescending(g => g.Key.SettlementDate)
            .Select(g => new SettlementSummaryResponse
            {
                MerchantId = g.Key.MerchantId,
                Currency = g.Key.Currency,
                SettlementDate = g.Key.SettlementDate,
                Count = g.Count(),
                GrossAmount = g.Sum(s => s.GrossAmount),
                FeeAmount = g.Sum(s => s.FeeAmount),
                NetAmount = g.Sum(s => s.NetAmount)
            })
            .ToListAsync(ct);
}
