using Microsoft.AspNetCore.Mvc;
using PayBridge.PaymentApi.Application.Merchants;

namespace PayBridge.PaymentApi.Api;

[ApiController]
[Route("api/merchants")]
[Produces("application/json")]
public sealed class MerchantsController(IMerchantService merchants) : ControllerBase
{
    /// <summary>List merchant configurations.</summary>
    [HttpGet]
    public Task<IReadOnlyList<MerchantResponse>> GetMerchantsAsync(CancellationToken ct) => merchants.GetMerchantsAsync(ct);

    /// <summary>Get a merchant configuration (served from the Redis cache when warm).</summary>
    [HttpGet("{merchantId}")]
    [ActionName(nameof(GetMerchantByIdAsync))]
    public Task<MerchantResponse> GetMerchantByIdAsync(string merchantId, CancellationToken ct) => merchants.GetMerchantByIdAsync(merchantId, ct);

    /// <summary>Create a merchant configuration.</summary>
    [HttpPost]
    [ProducesResponseType<MerchantResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateMerchantAsync([FromBody] MerchantRequest request, CancellationToken ct)
    {
        var created = await merchants.CreateMerchantAsync(request, ct);
        return CreatedAtAction(nameof(GetMerchantByIdAsync), new { merchantId = created.MerchantId }, created);
    }

    /// <summary>Update a merchant configuration and invalidate its cache entry.</summary>
    [HttpPut("{merchantId}")]
    public Task<MerchantResponse> UpdateMerchantAsync(string merchantId, [FromBody] MerchantRequest request, CancellationToken ct) =>
        merchants.UpdateMerchantAsync(merchantId, request, ct);
}
