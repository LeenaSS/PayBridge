using System.Net;
using System.Net.Http.Json;

namespace PayBridge.ProcessingService.Clients;

public sealed record ChargeCommand(Guid PaymentId, decimal Amount, string Currency, string PaymentMethodToken);

public sealed record ChargeResult(bool IsAccepted, string? ProviderReference, string? DeclineReason)
{
    public static ChargeResult Accept(string reference) => new(true, reference, null);
    public static ChargeResult Decline(string? reference, string reason) => new(false, reference, reason);
}

/// <summary>Provider answered with a 5xx after all retries: transient, the message will be retried later.</summary>
public sealed class ProviderUnavailableException(string message) : Exception(message);

/// <summary>Provider rejected the request as invalid (4xx other than 402): retrying cannot help.</summary>
public sealed class ProviderRejectedException(string message) : Exception(message);

public interface IPaymentProviderClient
{
    Task<ChargeResult> ChargePaymentAsync(ChargeCommand command, CancellationToken ct);
}

/// <summary>
/// Typed HttpClient for the external provider. Resilience (timeouts, retries, circuit breaker) is applied
/// by the "payment-provider" handler; retrying a POST is safe because the provider is idempotent on
/// the Idempotency-Key header (our payment id).
/// </summary>
public sealed class HttpPaymentProviderClient(HttpClient http, ILogger<HttpPaymentProviderClient> logger) : IPaymentProviderClient
{
    private sealed record ProviderChargeResponse(string ProviderReference, string Status, string? FailureReason);

    public async Task<ChargeResult> ChargePaymentAsync(ChargeCommand command, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/charges")
        {
            Content = JsonContent.Create(new
            {
                merchantReference = command.PaymentId.ToString(),
                amount = command.Amount,
                currency = command.Currency,
                paymentMethodToken = command.PaymentMethodToken
            })
        };
        request.Headers.Add("Idempotency-Key", command.PaymentId.ToString());

        using var response = await http.SendAsync(request, ct);

        if (response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK)
        {
            var body = await response.Content.ReadFromJsonAsync<ProviderChargeResponse>(ct)
                       ?? throw new ProviderRejectedException("Empty provider response");
            return ChargeResult.Accept(body.ProviderReference);
        }

        if (response.StatusCode == HttpStatusCode.PaymentRequired)
        {
            var body = await response.Content.ReadFromJsonAsync<ProviderChargeResponse>(ct);
            return ChargeResult.Decline(body?.ProviderReference, body?.FailureReason ?? "declined");
        }

        var status = (int)response.StatusCode;
        logger.LogWarning("Provider returned {StatusCode} for payment {PaymentId}", status, command.PaymentId);
        if (status >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
            throw new ProviderUnavailableException($"Provider unavailable (HTTP {status})");
        throw new ProviderRejectedException($"Provider rejected the charge (HTTP {status})");
    }
}
