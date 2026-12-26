using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.BuildingBlocks.Security;
using PayBridge.ProviderService.Simulation;

namespace PayBridge.ProviderService.Webhooks;

public sealed record WebhookJob(Charge Charge, bool HasDuplicate, ActivityContext OriginContext);

/// <summary>Payload the provider POSTs to the merchant's webhook endpoint.</summary>
public sealed record ProviderWebhookPayload(
    string EventId,
    string EventType,
    string ProviderReference,
    string MerchantReference,
    string Status,
    string? FailureReason,
    decimal Amount,
    string Currency,
    DateTimeOffset OccurredAt);

public sealed class WebhookQueue
{
    private readonly Channel<WebhookJob> _channel = Channel.CreateUnbounded<WebhookJob>();
    public ValueTask EnqueueWebhookAsync(WebhookJob job, CancellationToken ct) => _channel.Writer.WriteAsync(job, ct);
    public IAsyncEnumerable<WebhookJob> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

/// <summary>
/// Delivers payment result callbacks asynchronously, like a real PSP: after a delay, signed with HMAC,
/// retried on failure, and occasionally duplicated. Each delivery starts a NEW trace (the provider does
/// not know our trace) with a span link back to the charge request.
/// </summary>
public sealed class WebhookDispatcher(
    WebhookQueue queue,
    IHttpClientFactory httpClientFactory,
    IOptions<ProviderOptions> options,
    ILogger<WebhookDispatcher> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in queue.ReadAllAsync(stoppingToken))
        {
            // Fire each delivery independently so one slow receiver does not block the queue.
            _ = Task.Run(() => DeliverWebhookAsync(job, stoppingToken), stoppingToken);
        }
    }

    private async Task DeliverWebhookAsync(WebhookJob job, CancellationToken ct)
    {
        Activity.Current = null; // the webhook is a separate trace, correlated by a link
        var providerOptions = options.Value;
        try
        {
            await Task.Delay(Random.Shared.Next(providerOptions.WebhookDelayMinMs, Math.Max(providerOptions.WebhookDelayMinMs + 1, providerOptions.WebhookDelayMaxMs)), ct);

            var charge = job.Charge;
            var payload = new ProviderWebhookPayload(
                EventId: $"evt_{Guid.NewGuid():N}",
                EventType: charge.Status == "succeeded" ? "charge.succeeded" : "charge.failed",
                ProviderReference: charge.ProviderReference,
                MerchantReference: charge.MerchantReference,
                Status: charge.Status,
                FailureReason: charge.FailureReason,
                Amount: charge.Amount,
                Currency: charge.Currency,
                OccurredAt: DateTimeOffset.UtcNow);
            var body = JsonSerializer.Serialize(payload, Json);

            var deliveries = job.HasDuplicate ? 2 : 1;
            for (var i = 0; i < deliveries; i++)
                await SendWebhookWithRetriesAsync(payload, body, job.OriginContext, isDuplicate: i > 0, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError(ex, "Webhook delivery crashed for {ProviderReference}", job.Charge.ProviderReference);
        }
    }

    private async Task SendWebhookWithRetriesAsync(ProviderWebhookPayload payload, string body, ActivityContext origin, bool isDuplicate, CancellationToken ct)
    {
        var links = origin == default ? null : new[] { new ActivityLink(origin, new ActivityTagsCollection { ["link.type"] = "charge.request" }) };
        using var activity = PayBridgeTelemetry.ActivitySource.StartActivity(
            "provider webhook deliver", ActivityKind.Producer, parentContext: default, links: links);
        activity?.SetTag("payment.id", payload.MerchantReference);
        activity?.SetTag("provider.reference", payload.ProviderReference);
        activity?.SetTag("webhook.event_id", payload.EventId);
        activity?.SetTag("webhook.duplicate_delivery", isDuplicate);

        var providerOptions = options.Value;
        var client = httpClientFactory.CreateClient("webhooks");
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, providerOptions.WebhookUrl)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                request.Headers.Add(WebhookSignature.HeaderName, WebhookSignature.Create(providerOptions.WebhookSecret, body, DateTimeOffset.UtcNow));
                request.Headers.Add("X-Provider-Delivery-Attempt", attempt.ToString());

                using var response = await client.SendAsync(request, ct);
                if (response.IsSuccessStatusCode)
                {
                    logger.LogInformation("Webhook {EventId} ({Status}) delivered for payment {PaymentId} (duplicate={Duplicate})",
                        payload.EventId, payload.Status, payload.MerchantReference, isDuplicate);
                    return;
                }

                logger.LogWarning("Webhook {EventId} rejected with {StatusCode} (attempt {Attempt})",
                    payload.EventId, (int)response.StatusCode, attempt);
                if ((int)response.StatusCode is >= 400 and < 500 and not 404 and not 409 and not 429) return; // permanent
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Webhook {EventId} delivery failed (attempt {Attempt})", payload.EventId, attempt);
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
        }

        activity?.SetStatus(ActivityStatusCode.Error, "webhook delivery exhausted retries");
        logger.LogError("Giving up delivering webhook {EventId}", payload.EventId);
    }
}
