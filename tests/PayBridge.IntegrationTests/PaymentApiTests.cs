using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using PayBridge.Domain.Events;
using PayBridge.Domain.Payments;
using PayBridge.IntegrationTests.Infrastructure;
using PayBridge.PaymentApi.Application.Common;
using PayBridge.PaymentApi.Application.Payments;

namespace PayBridge.IntegrationTests;

[Collection(IntegrationCollection.Name)]
public sealed class PaymentApiTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly InfrastructureFixture _infra;
    private WebApplicationFactory<PayBridge.PaymentApi.Program> _factory = default!;
    private HttpClient _client = default!;

    public PaymentApiTests(InfrastructureFixture infra) => _infra = infra;

    public Task InitializeAsync()
    {
        // Infrastructure settings come from environment variables set by the fixture.
        _factory = new WebApplicationFactory<PayBridge.PaymentApi.Program>()
            .WithWebHostBuilder(b => b.UseEnvironment("Testing"));
        _client = _factory.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    private static CreatePaymentRequest NewRequest(decimal amount = 25.00m, string currency = "USD", string merchant = "merchant_demo") => new()
    {
        MerchantId = merchant, Amount = amount, Currency = currency, CustomerReference = "cust_api_test",
        PaymentMethodToken = "tok_visa"
    };

    private async Task<HttpResponseMessage> PostAsync(CreatePaymentRequest request, string? key)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "/api/payments") { Content = JsonContent.Create(request) };
        if (key is not null) message.Headers.Add("Idempotency-Key", key);
        return await _client.SendAsync(message);
    }

    private static string NewKey() => $"test-{Guid.NewGuid():N}";

    [Fact]
    public async Task CreatePersistsPaymentHistoryAndOutboxEventAtomicallyAsync()
    {
        var response = await PostAsync(NewRequest(), NewKey());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var payment = (await response.Content.ReadFromJsonAsync<PaymentResponse>(Json))!;
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal("tok_****isa", payment.PaymentMethod);

        await using var db = _infra.CreateDbContext();
        var stored = await db.Payments.SingleAsync(p => p.Id == payment.Id);
        Assert.StartsWith("00-", stored.TraceParent); // W3C trace context captured for later trace links
        Assert.Equal(1, await db.PaymentHistory.CountAsync(h => h.PaymentId == payment.Id));
        var outbox = await db.OutboxEvents.SingleAsync(o => o.AggregateId == payment.Id);
        Assert.Equal(PaymentRoutingKeys.Initiated, outbox.RoutingKey);
    }

    [Fact]
    public async Task SameKeyAndBodyReplaysOriginalPaymentAsync()
    {
        var key = NewKey();
        var first = await PostAsync(NewRequest(), key);
        var second = await PostAsync(NewRequest(), key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        var a = await first.Content.ReadFromJsonAsync<PaymentResponse>(Json);
        var b = await second.Content.ReadFromJsonAsync<PaymentResponse>(Json);
        Assert.Equal(a!.Id, b!.Id);
    }

    [Fact]
    public async Task SameKeyWithDifferentBodyIsRejectedWith422Async()
    {
        var key = NewKey();
        await PostAsync(NewRequest(amount: 10m), key);

        var response = await PostAsync(NewRequest(amount: 11m), key);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task ConcurrentDuplicateRequestsCreateExactlyOnePaymentAsync()
    {
        var key = NewKey();
        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => PostAsync(NewRequest(amount: 77.77m), key)));

        Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.OK, HttpStatusCode.Conflict }));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        await using var db = _infra.CreateDbContext();
        Assert.Equal(1, await db.Payments.CountAsync(p => p.IdempotencyKey == key));
    }

    [Fact]
    public async Task MissingIdempotencyKeyIsRejectedAsync()
    {
        var response = await PostAsync(NewRequest(), key: null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CurrencyNotEnabledForMerchantIsRejectedAsync()
    {
        var response = await PostAsync(NewRequest(currency: "USD", merchant: "merchant_books"), NewKey()); // books: EUR only
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("currency", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ListSupportsFilteringAndPaginationAsync()
    {
        var marker = Random.Shared.Next(1000, 9000) + 0.37m;
        for (var i = 0; i < 3; i++) await PostAsync(NewRequest(amount: marker), NewKey());

        var page = await _client.GetFromJsonAsync<PagedResult<PaymentResponse>>(
            $"/api/payments?merchantId=merchant_demo&minAmount={marker}&maxAmount={marker}&pageSize=2&page=1&sortBy=createdAt&sortDirection=asc", Json);

        Assert.Equal(3, page!.TotalCount);
        Assert.Equal(2, page.Items.Count);
        Assert.True(page.HasNextPage);
        Assert.All(page.Items, p => Assert.Equal(marker, p.Amount));
    }

    [Fact]
    public async Task CancelPendingPaymentRecordsHistoryAsync()
    {
        var created = await (await PostAsync(NewRequest(), NewKey())).Content.ReadFromJsonAsync<PaymentResponse>(Json);

        var cancel = await _client.DeleteAsync($"/api/payments/{created!.Id}");
        var cancelled = await cancel.Content.ReadFromJsonAsync<PaymentResponse>(Json);
        var history = await _client.GetFromJsonAsync<List<PaymentHistoryResponse>>($"/api/payments/{created.Id}/history", Json);

        Assert.Equal(PaymentStatus.Cancelled, cancelled!.Status);
        Assert.Equal([PaymentStatus.Pending, PaymentStatus.Cancelled], history!.Select(h => h.ToStatus));
    }

    [Fact]
    public async Task UnknownPaymentReturns404ProblemDetailsWithTraceIdAsync()
    {
        var response = await _client.GetAsync($"/api/payments/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("traceId", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OutboxPublishesPaymentInitiatedToRabbitMQWithTraceContextAsync()
    {
        await using var probe = await RabbitMqProbe.CreateAsync(_infra.Configuration);
        await probe.SubscribeAsync(PaymentRoutingKeys.Initiated);

        var created = await (await PostAsync(NewRequest(amount: 12.34m), NewKey())).Content.ReadFromJsonAsync<PaymentResponse>(Json);

        ReceivedMessage? message = null;
        Assert.True(await Eventually.UntilAsync(() =>
        {
            message = probe.Messages.FirstOrDefault(m => m.Body.Contains(created!.Id.ToString()));
            return Task.FromResult(message is not null);
        }), "PaymentInitiated was not published");

        Assert.StartsWith("00-", message!.Header("traceparent"));
        await using var db = _infra.CreateDbContext();
        Assert.NotNull((await db.OutboxEvents.SingleAsync(o => o.AggregateId == created!.Id)).ProcessedAt);
    }

    [Fact]
    public async Task MerchantConfigurationRoundTripsThroughCacheAsync()
    {
        var id = $"m_{Guid.NewGuid():N}"[..20];
        var create = await _client.PostAsJsonAsync("/api/merchants", new
        {
            merchantId = id, name = "Cache Test", isActive = true, maxTransactionAmount = 100, supportedCurrencies = new[] { "usd" },
            feePercent = 1.5, fixedFee = 0.1
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var cached = await _client.GetStringAsync($"/api/merchants/{id}"); // populates Redis
        var update = await _client.PutAsJsonAsync($"/api/merchants/{id}", new
        {
            merchantId = id, name = "Cache Test", isActive = false, maxTransactionAmount = 100, supportedCurrencies = new[] { "USD" },
            feePercent = 1.5, fixedFee = 0.1
        });
        var afterUpdate = await _client.GetStringAsync($"/api/merchants/{id}");

        Assert.Contains("\"isActive\":true", cached);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Contains("\"isActive\":false", afterUpdate); // cache was invalidated on write
    }

    [Fact]
    public async Task ReadinessReportsPostgresRedisAndRabbitmqAsync()
    {
        var body = await _client.GetStringAsync("/health/ready");
        Assert.Contains("\"status\":\"Healthy\"", body);
        Assert.Contains("postgresql", body);
        Assert.Contains("redis", body);
        Assert.Contains("rabbitmq", body);
    }
}
