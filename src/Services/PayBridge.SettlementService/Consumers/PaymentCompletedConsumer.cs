using Microsoft.Extensions.Options;
using PayBridge.Domain.Events;
using PayBridge.Infrastructure.Messaging;
using PayBridge.SettlementService.Application;

namespace PayBridge.SettlementService.Consumers;

/// <summary>.NET BackgroundService consuming PaymentCompleted events and persisting settlement records.</summary>
public sealed class PaymentCompletedConsumer(
    RabbitMqConnectionProvider connections,
    IOptions<RabbitMqOptions> options,
    IServiceScopeFactory scopeFactory,
    ILogger<PaymentCompletedConsumer> logger)
    : RabbitMqConsumerService<PaymentCompletedEvent>(connections, options, logger)
{
    public const string Queue = "settlement.payment-completed";

    protected override string QueueName => Queue;
    protected override IReadOnlyCollection<string> RoutingKeys => [PaymentRoutingKeys.Completed];

    protected override async Task HandleMessageAsync(PaymentCompletedEvent message, MessageContext context, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<ISettlementWriter>();
        await writer.RecordSettlementAsync(message, ct);
    }
}
