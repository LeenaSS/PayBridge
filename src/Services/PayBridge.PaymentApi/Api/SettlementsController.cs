using Microsoft.AspNetCore.Mvc;
using PayBridge.PaymentApi.Application.Common;
using PayBridge.PaymentApi.Application.Settlements;

namespace PayBridge.PaymentApi.Api;

[ApiController]
[Route("api/settlements")]
[Produces("application/json")]
public sealed class SettlementsController(ISettlementQueryService settlements) : ControllerBase
{
    /// <summary>Settlement records written by the settlement consumer.</summary>
    [HttpGet]
    public Task<PagedResult<SettlementResponse>> GetSettlementsAsync(
        [FromQuery] string? merchantId, [FromQuery] DateOnly? settlementDate,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
        settlements.GetSettlementsAsync(merchantId, settlementDate, page, pageSize, ct);

    /// <summary>Per-day, per-currency settlement totals for a merchant.</summary>
    [HttpGet("summary/{merchantId}")]
    public Task<IReadOnlyList<SettlementSummaryResponse>> GetSettlementSummariesAsync(string merchantId, CancellationToken ct) =>
        settlements.GetSettlementSummariesAsync(merchantId, ct);
}
