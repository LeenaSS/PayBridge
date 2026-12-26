using Microsoft.AspNetCore.Mvc;
using PayBridge.PaymentApi.Application.Common;
using PayBridge.PaymentApi.Application.Payments;

namespace PayBridge.PaymentApi.Api;

[ApiController]
[Route("api/payments")]
[Produces("application/json")]
public sealed class PaymentsController(IPaymentService payments) : ControllerBase
{
    /// <summary>Create a payment (idempotent).</summary>
    /// <remarks>
    /// Send a unique <c>Idempotency-Key</c> per logical payment. Retrying with the same key and body returns the
    /// original payment (200 + <c>Idempotent-Replayed: true</c>); the same key with a different body returns 422.
    /// Processing continues asynchronously: poll <c>GET /api/payments/{id}</c> or follow the trace in Jaeger.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<PaymentResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<PaymentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreatePaymentAsync(
        [FromBody] CreatePaymentRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken ct)
    {
        var result = await payments.CreatePaymentAsync(request, idempotencyKey, ct);
        if (result.IsReplayed)
        {
            Response.Headers["Idempotent-Replayed"] = "true";
            return Ok(result.Payment);
        }
        return CreatedAtAction(nameof(GetPaymentByIdAsync), new { id = result.Payment.Id }, result.Payment);
    }

    /// <summary>Get a payment by id.</summary>
    [HttpGet("{id:guid}")]
    [ActionName(nameof(GetPaymentByIdAsync))]
    [ProducesResponseType<PaymentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<PaymentResponse> GetPaymentByIdAsync(Guid id, CancellationToken ct) => payments.GetPaymentByIdAsync(id, ct);

    /// <summary>Search payments with filtering, sorting and pagination.</summary>
    [HttpGet]
    [ProducesResponseType<PagedResult<PaymentResponse>>(StatusCodes.Status200OK)]
    public Task<PagedResult<PaymentResponse>> GetPaymentsAsync([FromQuery] PaymentQuery query, CancellationToken ct) =>
        payments.GetPaymentsAsync(query, ct);

    /// <summary>Cancel a payment (soft delete). Only Pending payments can be cancelled; financial records are never hard-deleted.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType<PaymentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<PaymentResponse> CancelPaymentAsync(Guid id, CancellationToken ct) => payments.CancelPaymentAsync(id, ct);

    /// <summary>Audit trail of every status change, including the trace id that caused it.</summary>
    [HttpGet("{id:guid}/history")]
    [ProducesResponseType<IReadOnlyList<PaymentHistoryResponse>>(StatusCodes.Status200OK)]
    public Task<IReadOnlyList<PaymentHistoryResponse>> GetPaymentHistoryAsync(Guid id, CancellationToken ct) =>
        payments.GetPaymentHistoryAsync(id, ct);
}
