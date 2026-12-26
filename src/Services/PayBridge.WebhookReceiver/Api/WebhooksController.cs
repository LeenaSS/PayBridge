using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using PayBridge.BuildingBlocks.Security;
using PayBridge.WebhookReceiver.Application;

namespace PayBridge.WebhookReceiver.Api;

public sealed class WebhookOptions
{
    public const string SectionName = "Webhook";
    public string Secret { get; set; } = "whsec_dev_only_change_me";
    public bool RequireSignature { get; set; } = true;
    public int SignatureToleranceSeconds { get; set; } = 300;
}

[ApiController]
[Route("api/webhooks")]
[Produces("application/json")]
public sealed class WebhooksController(
    IWebhookProcessor processor,
    IOptions<WebhookOptions> options,
    TimeProvider clock,
    ILogger<WebhooksController> logger) : ControllerBase
{
    /// <summary>Receive a payment status callback from the provider.</summary>
    /// <remarks>
    /// Requires header <c>X-Provider-Signature: t={unix},v1={hex hmac-sha256("{t}.{body}")}</c>.
    /// Duplicate deliveries (same eventId) are acknowledged with 200 and have no effect.
    /// </remarks>
    [HttpPost("provider")]
    [Consumes("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ReceiveWebhookAsync([FromBody] ProviderWebhook webhook, CancellationToken ct)
    {
        // The body was buffered by middleware so the exact signed bytes can be re-read after model binding.
        Request.Body.Position = 0;
        using var reader = new StreamReader(Request.Body, Encoding.UTF8, leaveOpen: true);
        var rawBody = await reader.ReadToEndAsync(ct);

        var webhookOptions = options.Value;
        if (webhookOptions.RequireSignature && !WebhookSignature.Verify(webhookOptions.Secret, rawBody, Request.Headers[WebhookSignature.HeaderName],
                clock.GetUtcNow(), TimeSpan.FromSeconds(webhookOptions.SignatureToleranceSeconds)))
        {
            logger.LogWarning("Rejected webhook {EventId}: invalid or missing signature", webhook.EventId);
            return Unauthorized(new { error = "invalid signature" });
        }

        var outcome = await processor.ProcessWebhookAsync(webhook, rawBody, ct);
        return outcome switch
        {
            WebhookOutcome.PaymentNotFound => NotFound(new { outcome = outcome.ToString() }),
            WebhookOutcome.Invalid => BadRequest(new { outcome = outcome.ToString() }),
            _ => Ok(new { outcome = outcome.ToString(), eventId = webhook.EventId })
        };
    }
}
