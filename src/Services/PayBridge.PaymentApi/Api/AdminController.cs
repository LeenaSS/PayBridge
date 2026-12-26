using Microsoft.AspNetCore.Mvc;
using PayBridge.Infrastructure.Features;

namespace PayBridge.PaymentApi.Api;

public sealed record ProcessingToggle(bool Enabled);

/// <summary>Operational controls. In production this would sit behind admin authentication.</summary>
[ApiController]
[Route("api/admin")]
[Produces("application/json")]
public sealed class AdminController(IFeatureFlagService features, ILogger<AdminController> logger) : ControllerBase
{
    /// <summary>Is the processing service currently consuming payments?</summary>
    [HttpGet("features/payment-processing")]
    public async Task<ProcessingToggle> GetPaymentProcessingStatusAsync(CancellationToken ct) =>
        new(await features.IsPaymentProcessingEnabledAsync(ct));

    /// <summary>
    /// Enable/disable payment processing at runtime (no restart). When disabled, the API keeps accepting
    /// payments, which wait as Pending in RabbitMQ until processing is re-enabled.
    /// </summary>
    [HttpPut("features/payment-processing")]
    public async Task<ProcessingToggle> SetPaymentProcessingStatusAsync([FromBody] ProcessingToggle toggle, CancellationToken ct)
    {
        await features.SetPaymentProcessingEnabledAsync(toggle.Enabled, ct);
        logger.LogWarning("Payment processing toggled to {Enabled} via admin API", toggle.Enabled);
        return toggle;
    }
}
