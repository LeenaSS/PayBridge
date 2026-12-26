using Microsoft.Extensions.Options;
using PayBridge.Domain.Events;
using PayBridge.Infrastructure.Features;
using PayBridge.Infrastructure.Messaging;
using PayBridge.ProcessingService.Application;
using PayBridge.ProcessingService.Clients;

namespace PayBridge.ProcessingService.Consumers;

/// <summary>Consumes PaymentInitiated events and runs the processing workflow.</summary>
public sealed class PaymentInitiatedConsumer(
    RabbitMqConnectionProvider connections,
    IOptions<RabbitMqOptions> options,
    IServiceScopeFactory scopeFactory,
    IFeatureFlagService features,
    ILogger<PaymentInitiatedConsumer> logger)
    : RabbitMqConsumerService<PaymentInitiatedEvent>(connections, options, logger)
{
    public const string Queue = "processing.payment-initiated";

    protected override string QueueName => Queue;
    protected override IReadOnlyCollection<string> RoutingKeys => [PaymentRoutingKeys.Initiated];

    /// <summary>Runtime kill-switch: when disabled the consumer detaches and payments wait in the queue.</summary>
    protected override Task<bool> IsEnabledAsync(CancellationToken ct) => features.IsPaymentProcessingEnabledAsync(ct);

    protected override async Task HandleMessageAsync(PaymentInitiatedEvent message, MessageContext context, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IPaymentProcessor>();
        try
        {
            var outcome = await processor.ProcessPaymentAsync(message.PaymentId, ct);
            Logger.LogInformation("Processed payment {PaymentId}: {Outcome}", message.PaymentId, outcome);
        }
        catch (ProviderRejectedException ex)
        {
            throw new NonRetryableMessageException(ex.Message, ex);
        }
    }

    protected override async Task OnDeadLetterAsync(PaymentInitiatedEvent? message, MessageContext context, Exception error, CancellationToken ct)
    {
        if (message is null) return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IPaymentProcessor>();
        await processor.FailPaymentPermanentlyAsync(message.PaymentId, error.InnerException?.Message ?? error.Message, ct);
    }
}
