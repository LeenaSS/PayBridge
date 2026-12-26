using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PayBridge.Domain.Events;
using PayBridge.Domain.Outbox;
using PayBridge.Domain.Payments;
using PayBridge.Infrastructure.Messaging;
using PayBridge.Infrastructure.Outbox;
using PayBridge.Infrastructure.Persistence;
using PayBridge.IntegrationTests.Infrastructure;
using PayBridge.SettlementService.Application;
using PayBridge.SettlementService.Consumers;

namespace PayBridge.IntegrationTests;

/// <summary>RabbitMQ consumer acknowledgement, retry, dead-lettering, settlement consumer and outbox relay.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class MessagingTests(InfrastructureFixture infra)
{
    public sealed record TestMessage(Guid Id, string Payload);

    /// <summary>Configurable consumer on an isolated queue.</summary>
    private sealed class TestConsumer(RabbitMqConnectionProvider connections, IOptions<RabbitMqOptions> options, string queue, Func<int, Task> handler)
        : RabbitMqConsumerService<TestMessage>(connections, options, NullLogger.Instance)
    {
        public int Attempts;
        public int DeadLettered;
        public string Queue => queue;
        protected override string QueueName => queue;
        protected override IReadOnlyCollection<string> RoutingKeys => [queue];

        protected override Task HandleMessageAsync(TestMessage message, MessageContext context, CancellationToken ct) =>
            handler(Interlocked.Increment(ref Attempts));

        protected override Task OnDeadLetterAsync(TestMessage? message, MessageContext context, Exception error, CancellationToken ct)
        {
            Interlocked.Increment(ref DeadLettered);
            return Task.CompletedTask;
        }
    }

    private async Task<(TestConsumer Consumer, ServiceProvider Services, CancellationTokenSource Cts)> StartConsumerAsync(Func<int, Task> handler)
    {
        var services = infra.CreateServices();
        var queue = $"test.{Guid.NewGuid():N}";
        var consumer = new TestConsumer(services.GetRequiredService<RabbitMqConnectionProvider>(),
            services.GetRequiredService<IOptions<RabbitMqOptions>>(), queue, handler);
        var cts = new CancellationTokenSource();
        await consumer.StartAsync(cts.Token);
        Assert.True(await Eventually.UntilAsync(() => Task.FromResult(consumer.IsConsuming)), "consumer did not start");
        return (consumer, services, cts);
    }

    private static async Task PublishMessageAsync(IServiceProvider services, string routingKey, object message) =>
        await services.GetRequiredService<IMessagePublisher>().PublishMessageAsync(new OutgoingMessage(
            RabbitMqTopology.EventsExchange, routingKey, Guid.NewGuid(), message.GetType().Name,
            JsonSerializer.SerializeToUtf8Bytes(message, new JsonSerializerOptions(JsonSerializerDefaults.Web))), CancellationToken.None);

    [Fact]
    public async Task SuccessfulMessageIsAcknowledgedOnceAsync()
    {
        var (consumer, services, cts) = await StartConsumerAsync(_ => Task.CompletedTask);
        await using var probe = await RabbitMqProbe.CreateAsync(infra.Configuration);
        var queue = consumer.Queue;

        await PublishMessageAsync(services, queue, new TestMessage(Guid.NewGuid(), "ok"));

        Assert.True(await Eventually.UntilAsync(() => Task.FromResult(consumer.Attempts == 1)));
        await Task.Delay(500);
        Assert.Equal(1, consumer.Attempts);
        Assert.Equal(0u, await probe.MessageCountAsync(queue));
        await consumer.StopAsync(CancellationToken.None);
        cts.Cancel();
    }

    [Fact]
    public async Task TransientFailureIsRetriedWithBackoffThenSucceedsAsync()
    {
        var (consumer, services, cts) = await StartConsumerAsync(attempt =>
            attempt == 1 ? throw new TimeoutException("transient") : Task.CompletedTask);
        var queue = consumer.Queue;

        await PublishMessageAsync(services, queue, new TestMessage(Guid.NewGuid(), "retry me"));

        Assert.True(await Eventually.UntilAsync(() => Task.FromResult(consumer.Attempts == 2)), "message was not redelivered via retry queue");
        await using var probe = await RabbitMqProbe.CreateAsync(infra.Configuration);
        Assert.Equal(0u, await probe.MessageCountAsync(RabbitMqTopology.DeadLetterQueue(queue)));
        Assert.Equal(0, consumer.DeadLettered);
        await consumer.StopAsync(CancellationToken.None);
        cts.Cancel();
    }

    [Fact]
    public async Task RepeatedlyFailingMessageEndsInDeadLetterQueueAsync()
    {
        var (consumer, services, cts) = await StartConsumerAsync(_ => throw new InvalidOperationException("always fails"));
        var queue = consumer.Queue;
        await using var probe = await RabbitMqProbe.CreateAsync(infra.Configuration);

        await PublishMessageAsync(services, queue, new TestMessage(Guid.NewGuid(), "poison"));

        Assert.True(await Eventually.UntilAsync(async () => await probe.MessageCountAsync(RabbitMqTopology.DeadLetterQueue(queue)) == 1),
            "message did not reach the DLQ");
        Assert.Equal(3, consumer.Attempts); // 1 delivery + MaxRetryAttempts (2) retries
        Assert.Equal(1, consumer.DeadLettered);
        await consumer.StopAsync(CancellationToken.None);
        cts.Cancel();
    }

    [Fact]
    public async Task MalformedMessageGoesStraightToDeadLetterQueueAsync()
    {
        var (consumer, _, cts) = await StartConsumerAsync(_ => Task.CompletedTask);
        var queue = consumer.Queue;
        await using var probe = await RabbitMqProbe.CreateAsync(infra.Configuration);

        await probe.PublishRawAsync(queue, "{ not json");

        Assert.True(await Eventually.UntilAsync(async () => await probe.MessageCountAsync(RabbitMqTopology.DeadLetterQueue(queue)) == 1));
        Assert.Equal(0, consumer.Attempts); // handler never invoked
        await consumer.StopAsync(CancellationToken.None);
        cts.Cancel();
    }

    [Fact]
    public async Task SettlementConsumerPersistsOneRecordPerPaymentEvenForDuplicatesAsync()
    {
        var services = infra.CreateServices(s => s.AddScoped<ISettlementWriter, SettlementWriter>());
        var paymentId = await infra.SeedPaymentAsync(services, amount: 100m, status: PaymentStatus.Completed,
            providerReference: $"ch_{Guid.NewGuid():N}"[..20]);
        var consumer = new PaymentCompletedConsumer(services.GetRequiredService<RabbitMqConnectionProvider>(),
            services.GetRequiredService<IOptions<RabbitMqOptions>>(), services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<ILogger<PaymentCompletedConsumer>>());
        using var cts = new CancellationTokenSource();
        await consumer.StartAsync(cts.Token);
        Assert.True(await Eventually.UntilAsync(() => Task.FromResult(consumer.IsConsuming)));

        var evt = new PaymentCompletedEvent
        {
            PaymentId = paymentId, MerchantId = "merchant_demo", Amount = 100m, Currency = "USD",
            ProviderReference = "ch_x", CompletedAt = new DateTimeOffset(2026, 12, 18, 16, 0, 0, TimeSpan.Zero)
        };
        await PublishMessageAsync(services, PaymentRoutingKeys.Completed, evt);
        await PublishMessageAsync(services, PaymentRoutingKeys.Completed, evt); // at-least-once duplicate

        await using var db = infra.CreateDbContext();
        Assert.True(await Eventually.UntilAsync(() => db.SettlementRecords.AnyAsync(s => s.PaymentId == paymentId)));
        await Task.Delay(1000);
        var records = await db.SettlementRecords.AsNoTracking().Where(s => s.PaymentId == paymentId).ToListAsync();
        var record = Assert.Single(records);
        Assert.Equal(3.20m, record.FeeAmount);           // 2.9% + 0.30
        Assert.Equal(96.80m, record.NetAmount);
        Assert.Equal(new DateOnly(2026, 12, 21), record.SettlementDate); // Friday -> Monday

        await consumer.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task OutboxRelayPublishesWithStoredTraceContextAndRecordsFailuresAsync()
    {
        var services = infra.CreateServices(s => s.Configure<OutboxOptions>(_ => { }));
        await using var probe = await RabbitMqProbe.CreateAsync(infra.Configuration);
        var routingKey = $"test.outbox.{Guid.NewGuid():N}";
        await probe.SubscribeAsync(routingKey);

        const string traceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        var eventId = Guid.NewGuid();
        await using (var db = infra.CreateDbContext())
        {
            db.OutboxEvents.Add(new OutboxEvent
            {
                Id = eventId, AggregateId = Guid.NewGuid(), EventType = "TestEvent", RoutingKey = routingKey,
                Payload = "{\"hello\":\"world\"}", TraceParent = traceParent, OccurredAt = DateTimeOffset.UtcNow.AddYears(-10)
            });
            await db.SaveChangesAsync();
        }

        var relay = new OutboxPublisherService(services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<IMessagePublisher>(), Options.Create(new OutboxOptions()), TimeProvider.System,
            NullLogger<OutboxPublisherService>.Instance);
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = s => s.Name == PayBridge.BuildingBlocks.Observability.PayBridgeTelemetry.SourceName,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        Assert.True(await Eventually.UntilAsync(async () =>
        {
            await relay.PublishPendingOutboxEventsAsync(new OutboxOptions(), CancellationToken.None);
            return probe.Messages.Any(m => m.RoutingKey == routingKey);
        }));

        var message = probe.Messages.Single(m => m.RoutingKey == routingKey);
        Assert.Contains("0af7651916cd43dd8448eb211c80319c", message.Header("traceparent")); // same trace continued
        await using var verify = infra.CreateDbContext();
        Assert.NotNull((await verify.OutboxEvents.SingleAsync(e => e.Id == eventId)).ProcessedAt);
    }

    [Fact]
    public async Task OutboxRelayKeepsEventAndCountsAttemptWhenBrokerPublishFailsAsync()
    {
        var services = infra.CreateServices();
        var eventId = Guid.NewGuid();
        await using (var db = infra.CreateDbContext())
        {
            db.OutboxEvents.Add(new OutboxEvent
            {
                Id = eventId, AggregateId = Guid.NewGuid(), EventType = "TestEvent", RoutingKey = "test.fail",
                Payload = "{}", OccurredAt = DateTimeOffset.UtcNow.AddYears(-20)
            });
            await db.SaveChangesAsync();
        }

        var relay = new OutboxPublisherService(services.GetRequiredService<IServiceScopeFactory>(), new FailingPublisher(),
            Options.Create(new OutboxOptions()), TimeProvider.System, NullLogger<OutboxPublisherService>.Instance);
        await relay.PublishPendingOutboxEventsAsync(new OutboxOptions { BatchSize = 500 }, CancellationToken.None);

        await using var verify = infra.CreateDbContext();
        var row = await verify.OutboxEvents.SingleAsync(e => e.Id == eventId);
        Assert.Null(row.ProcessedAt);
        Assert.Equal(1, row.Attempts);
        Assert.Contains("broker down", row.LastError);

        // Clean up so other relays in the shared database do not keep retrying it.
        await verify.OutboxEvents.Where(e => e.Id == eventId).ExecuteDeleteAsync();
    }

    private sealed class FailingPublisher : IMessagePublisher
    {
        public Task PublishMessageAsync(OutgoingMessage message, CancellationToken ct) => throw new InvalidOperationException("broker down");
    }

}
