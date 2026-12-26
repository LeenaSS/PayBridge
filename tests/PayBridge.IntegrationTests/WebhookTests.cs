using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PayBridge.BuildingBlocks.Security;
using PayBridge.Domain.Events;
using PayBridge.Domain.Payments;
using PayBridge.IntegrationTests.Infrastructure;
using PayBridge.WebhookReceiver.Application;

namespace PayBridge.IntegrationTests;

[Collection(IntegrationCollection.Name)]
public sealed class WebhookTests(InfrastructureFixture infra)
{
    private ServiceProvider Build() => infra.CreateServices(s =>
    {
        s.AddSingleton<IWebhookDeduplicator, RedisWebhookDeduplicator>();
        s.AddScoped<IWebhookProcessor, WebhookProcessor>();
    });

    private static ProviderWebhook Webhook(Guid paymentId, string providerReference, string status = "succeeded", decimal amount = 42.00m) => new()
    {
        EventId = $"evt_{Guid.NewGuid():N}",
        EventType = status == "succeeded" ? "charge.succeeded" : "charge.failed",
        ProviderReference = providerReference,
        MerchantReference = paymentId.ToString(),
        Status = status,
        FailureReason = status == "failed" ? "insufficient_funds" : null,
        Amount = amount,
        Currency = "USD",
        OccurredAt = DateTimeOffset.UtcNow
    };

    private static async Task<WebhookOutcome> ProcessWebhookAsync(IServiceProvider services, ProviderWebhook webhook)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IWebhookProcessor>()
            .ProcessWebhookAsync(webhook, JsonSerializer.Serialize(webhook), CancellationToken.None);
    }

    private static string Ref() => $"ch_{Guid.NewGuid():N}"[..24];

    [Fact]
    public async Task SuccessWebhookCompletesPaymentAndEmitsPaymentCompletedAsync()
    {
        var services = Build();
        var reference = Ref();
        var id = await infra.SeedPaymentAsync(services, status: PaymentStatus.Processing, providerReference: reference);

        Assert.Equal(WebhookOutcome.Applied, await ProcessWebhookAsync(services, Webhook(id, reference)));

        await using var db = infra.CreateDbContext();
        var payment = await db.Payments.SingleAsync(p => p.Id == id);
        Assert.Equal(PaymentStatus.Completed, payment.Status);
        Assert.NotNull(payment.CompletedAt);
        Assert.True(await db.OutboxEvents.AnyAsync(o => o.AggregateId == id && o.RoutingKey == PaymentRoutingKeys.Completed));
    }

    [Fact]
    public async Task DuplicateWebhookIsAppliedOnceAsync()
    {
        var services = Build();
        var reference = Ref();
        var id = await infra.SeedPaymentAsync(services, status: PaymentStatus.Processing, providerReference: reference);
        var webhook = Webhook(id, reference);

        var first = await ProcessWebhookAsync(services, webhook);
        var second = await ProcessWebhookAsync(services, webhook);

        Assert.Equal(WebhookOutcome.Applied, first);
        Assert.Equal(WebhookOutcome.Duplicate, second);
        await using var db = infra.CreateDbContext();
        Assert.Equal(1, await db.PaymentHistory.CountAsync(h => h.PaymentId == id && h.ToStatus == PaymentStatus.Completed));
        Assert.Equal(1, await db.OutboxEvents.CountAsync(o => o.AggregateId == id && o.RoutingKey == PaymentRoutingKeys.Completed));
        Assert.Equal(1, await db.ProcessedWebhooks.CountAsync(w => w.EventId == webhook.EventId));
    }

    [Fact]
    public async Task ConcurrentDuplicateDeliveriesApplyExactlyOnceAsync()
    {
        var services = Build();
        var reference = Ref();
        var id = await infra.SeedPaymentAsync(services, status: PaymentStatus.Processing, providerReference: reference);
        var webhook = Webhook(id, reference);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            try { return await ProcessWebhookAsync(services, webhook); }
            catch (DbUpdateConcurrencyException) { return WebhookOutcome.Duplicate; } // provider would retry -> duplicate
        }));

        Assert.Single(outcomes, o => o == WebhookOutcome.Applied);
        await using var db = infra.CreateDbContext();
        Assert.Equal(1, await db.OutboxEvents.CountAsync(o => o.AggregateId == id && o.RoutingKey == PaymentRoutingKeys.Completed));
    }

    [Fact]
    public async Task LateConflictingWebhookAfterTerminalStateIsIgnoredAsync()
    {
        var services = Build();
        var reference = Ref();
        var id = await infra.SeedPaymentAsync(services, status: PaymentStatus.Processing, providerReference: reference);
        await ProcessWebhookAsync(services, Webhook(id, reference, "succeeded"));

        var outcome = await ProcessWebhookAsync(services, Webhook(id, reference, "failed"));

        Assert.Equal(WebhookOutcome.IgnoredTerminal, outcome);
        await using var db = infra.CreateDbContext();
        Assert.Equal(PaymentStatus.Completed, (await db.Payments.SingleAsync(p => p.Id == id)).Status);
    }

    [Fact]
    public async Task AmountMismatchIsRecordedButNotAppliedAsync()
    {
        var services = Build();
        var reference = Ref();
        var id = await infra.SeedPaymentAsync(services, status: PaymentStatus.Processing, providerReference: reference);

        Assert.Equal(WebhookOutcome.Mismatch, await ProcessWebhookAsync(services, Webhook(id, reference, amount: 999m)));
        await using var db = infra.CreateDbContext();
        Assert.Equal(PaymentStatus.Processing, (await db.Payments.SingleAsync(p => p.Id == id)).Status);
    }

    [Fact]
    public async Task UnknownPaymentIsReportedAsync()
    {
        var services = Build();
        Assert.Equal(WebhookOutcome.PaymentNotFound, await ProcessWebhookAsync(services, Webhook(Guid.NewGuid(), Ref())));
    }

    [Fact]
    public async Task HttpEndpointRequiresValidSignatureAsync()
    {
        var services = Build();
        var reference = Ref();
        var id = await infra.SeedPaymentAsync(services, status: PaymentStatus.Processing, providerReference: reference);
        var body = JsonSerializer.Serialize(Webhook(id, reference), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        await using var factory = new WebApplicationFactory<PayBridge.WebhookReceiver.Program>()
            .WithWebHostBuilder(b => b.UseEnvironment("Testing"));
        var client = factory.CreateClient();

        HttpRequestMessage Request(string? signature)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/provider")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            if (signature is not null) request.Headers.Add(WebhookSignature.HeaderName, signature);
            return request;
        }

        var unsigned = await client.SendAsync(Request(null));
        var forged = await client.SendAsync(Request(WebhookSignature.Create("wrong-secret", body, DateTimeOffset.UtcNow)));
        var valid = await client.SendAsync(Request(WebhookSignature.Create("whsec_test", body, DateTimeOffset.UtcNow)));
        var replay = await client.SendAsync(Request(WebhookSignature.Create("whsec_test", body, DateTimeOffset.UtcNow)));

        Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        Assert.Contains("Applied", await valid.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Contains("Duplicate", await replay.Content.ReadAsStringAsync());
    }
}
