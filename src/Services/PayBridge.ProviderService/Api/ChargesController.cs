using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using PayBridge.ProviderService.Simulation;
using PayBridge.ProviderService.Webhooks;

namespace PayBridge.ProviderService.Api;

public sealed record ChargeRequest
{
    /// <summary>Our payment id; echoed back in webhooks as merchantReference.</summary>
    [Required] public string MerchantReference { get; init; } = default!;
    [Range(typeof(decimal), "0.01", "1000000")] public decimal Amount { get; init; }
    [Required, StringLength(3, MinimumLength = 3)] public string Currency { get; init; } = default!;
    [Required] public string PaymentMethodToken { get; init; } = default!;
}

public sealed record ChargeResponse(string ProviderReference, string Status, string? FailureReason, DateTimeOffset CreatedAt);

/// <summary>Mock external payment provider (PSP).</summary>
[ApiController]
[Route("api/charges")]
[Produces("application/json")]
public sealed class ChargesController(
    ChargeStore store,
    WebhookQueue webhooks,
    IOptions<ProviderOptions> options,
    ILogger<ChargesController> logger) : ControllerBase
{
    /// <summary>Create a charge. Idempotent per <c>Idempotency-Key</c>. Result is delivered later by webhook.</summary>
    [HttpPost]
    [ProducesResponseType<ChargeResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ChargeResponse>(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> CreateChargeAsync(
        [FromBody] ChargeRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return BadRequest(new { error = "Idempotency-Key header is required" });

        Activity.Current?.SetTag("payment.id", request.MerchantReference);
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["PaymentId"] = request.MerchantReference });

        // Replays return the original result without side effects.
        if (store.TryGetByKey(idempotencyKey, out var existing))
        {
            logger.LogInformation("Idempotent replay of charge {ProviderReference}", existing.ProviderReference);
            return Accepted(ToResponse(existing));
        }

        var providerOptions = options.Value;
        var outcome = ChargeSimulator.Decide(request.PaymentMethodToken, providerOptions.DuplicateWebhookRate, Random.Shared.NextDouble());
        Activity.Current?.SetTag("provider.simulated_behaviour", outcome.Behaviour.ToString());

        if (Random.Shared.NextDouble() < providerOptions.FailureRate)
            return Unavailable("random chaos failure");

        switch (outcome.Behaviour)
        {
            case ChargeBehaviour.AlwaysError:
                return Unavailable("simulated outage (tok_error)");
            case ChargeBehaviour.Flaky when store.IncrementAttempts(idempotencyKey) <= providerOptions.FlakyFailuresBeforeSuccess:
                return Unavailable("simulated transient failure (tok_flaky)");
            case ChargeBehaviour.Slow:
                logger.LogWarning("Simulating slow provider for {Delay} ms", providerOptions.TimeoutTokenDelayMs);
                await Task.Delay(providerOptions.TimeoutTokenDelayMs, ct);
                break;
        }

        var status = outcome.Behaviour switch
        {
            ChargeBehaviour.Decline => "declined",
            ChargeBehaviour.AcceptAndFail => "failed",
            _ => "succeeded"
        };

        var (charge, isCreated) = store.GetOrAdd(new Charge(
            ProviderReference: $"ch_{Guid.NewGuid():N}"[..27],
            IdempotencyKey: idempotencyKey,
            MerchantReference: request.MerchantReference,
            Amount: request.Amount,
            Currency: request.Currency.ToUpperInvariant(),
            Status: status,
            FailureReason: outcome.FailureReason,
            CreatedAt: DateTimeOffset.UtcNow));

        if (charge.Status == "declined")
        {
            logger.LogInformation("Charge {ProviderReference} declined: {Reason}", charge.ProviderReference, charge.FailureReason);
            return StatusCode(StatusCodes.Status402PaymentRequired, ToResponse(charge));
        }

        if (isCreated)
        {
            // Final status arrives asynchronously via webhook, linked to this request's span.
            await webhooks.EnqueueWebhookAsync(new WebhookJob(charge, outcome.HasDuplicateWebhook, Activity.Current?.Context ?? default), ct);
            logger.LogInformation("Charge {ProviderReference} accepted; webhook will report {Status}", charge.ProviderReference, charge.Status);
        }

        return Accepted(ToResponse(charge) with { Status = "pending" });
    }

    /// <summary>Look up a charge by provider reference.</summary>
    [HttpGet("{providerReference}")]
    public IActionResult GetChargeByReference(string providerReference) =>
        store.TryGetByReference(providerReference, out var charge) ? Ok(ToResponse(charge)) : NotFound();

    private ObjectResult Unavailable(string reason)
    {
        logger.LogWarning("Returning 503: {Reason}", reason);
        return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = reason });
    }

    private static ChargeResponse ToResponse(Charge charge) => new(charge.ProviderReference, charge.Status, charge.FailureReason, charge.CreatedAt);
}
