using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PayBridge.Domain.Events;
using PayBridge.Domain.Payments;
using PayBridge.Infrastructure.Persistence;
using PayBridge.IntegrationTests.Infrastructure;
using PayBridge.ProcessingService.Application;
using PayBridge.ProcessingService.Clients;

namespace PayBridge.IntegrationTests;

/// <summary>Processing workflow against a real database with stubbed fraud/provider dependencies.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class PaymentProcessingTests(InfrastructureFixture infra)
{
    private sealed class StubFraud : IFraudCheckService
    {
        public FraudAssessment Result { get; set; } = new(true, false, 10, ["no_risk_signals"]);
        public int Calls;

        public Task<FraudAssessment> AssessFraudRiskAsync(FraudCheckInput input, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Result);
        }
    }

    private sealed class StubProvider : IPaymentProviderClient
    {
        public Func<ChargeCommand, ChargeResult> Behaviour { get; set; } = c => ChargeResult.Accept($"ch_{c.PaymentId:N}"[..20]);
        public int Calls;

        public Task<ChargeResult> ChargePaymentAsync(ChargeCommand command, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Behaviour(command));
        }
    }

    private (ServiceProvider Services, StubFraud Fraud, StubProvider Provider) Build()
    {
        var fraud = new StubFraud();
        var provider = new StubProvider();
        var services = infra.CreateServices(s =>
        {
            s.AddSingleton<IFraudCheckService>(fraud);
            s.AddSingleton<IPaymentProviderClient>(provider);
            s.AddScoped<IPaymentProcessor, PaymentProcessor>();
        });
        return (services, fraud, provider);
    }

    private static async Task<ProcessingOutcome> ProcessPaymentAsync(IServiceProvider services, Guid id)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPaymentProcessor>().ProcessPaymentAsync(id, CancellationToken.None);
    }

    [Fact]
    public async Task ApprovedPaymentIsSubmittedToProviderAndAwaitsWebhookAsync()
    {
        var (services, fraud, provider) = Build();
        var id = await infra.SeedPaymentAsync(services);

        var outcome = await ProcessPaymentAsync(services, id);

        Assert.Equal(ProcessingOutcome.Submitted, outcome);
        await using var db = infra.CreateDbContext();
        var payment = await db.Payments.SingleAsync(p => p.Id == id);
        Assert.Equal(PaymentStatus.Processing, payment.Status);
        Assert.NotNull(payment.ProviderReference);
        Assert.Equal(10, payment.FraudRiskScore);
        Assert.Equal(1, fraud.Calls);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task RedeliveredMessageAfterSubmissionDoesNotChargeTwiceAsync()
    {
        var (services, _, provider) = Build();
        var id = await infra.SeedPaymentAsync(services);

        await ProcessPaymentAsync(services, id);
        var second = await ProcessPaymentAsync(services, id);

        Assert.Equal(ProcessingOutcome.AlreadySubmitted, second);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task FraudRejectionFailsPaymentAndEmitsPaymentFailedAsync()
    {
        var (services, fraud, provider) = Build();
        fraud.Result = new FraudAssessment(false, false, 95, ["blocklisted_payment_method"]);
        var id = await infra.SeedPaymentAsync(services, token: "tok_fraud");

        var outcome = await ProcessPaymentAsync(services, id);

        Assert.Equal(ProcessingOutcome.FraudRejected, outcome);
        Assert.Equal(0, provider.Calls);
        await using var db = infra.CreateDbContext();
        var payment = await db.Payments.SingleAsync(p => p.Id == id);
        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Contains("Fraud", payment.FailureReason);
        Assert.True(await db.OutboxEvents.AnyAsync(o => o.AggregateId == id && o.RoutingKey == PaymentRoutingKeys.Failed));
        Assert.Equal([PaymentStatus.Pending, PaymentStatus.Processing, PaymentStatus.Failed],
            await db.PaymentHistory.Where(h => h.PaymentId == id).OrderBy(h => h.Id).Select(h => h.ToStatus).ToListAsync());
    }

    [Fact]
    public async Task ProviderDeclineFailsPaymentAsync()
    {
        var (services, _, provider) = Build();
        provider.Behaviour = _ => ChargeResult.Decline("ch_declined_1", "card_declined");
        var id = await infra.SeedPaymentAsync(services, token: "tok_decline");

        Assert.Equal(ProcessingOutcome.Declined, await ProcessPaymentAsync(services, id));

        await using var db = infra.CreateDbContext();
        var payment = await db.Payments.SingleAsync(p => p.Id == id);
        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Contains("card_declined", payment.FailureReason);
    }

    [Fact]
    public async Task ProviderOutageIsRetryableAndProcessingResumesLaterAsync()
    {
        var (services, _, provider) = Build();
        provider.Behaviour = _ => throw new ProviderUnavailableException("HTTP 503");
        var id = await infra.SeedPaymentAsync(services);

        await Assert.ThrowsAsync<ProviderUnavailableException>(() => ProcessPaymentAsync(services, id));
        await using (var db = infra.CreateDbContext())
        {
            var stuck = await db.Payments.SingleAsync(p => p.Id == id);
            Assert.Equal(PaymentStatus.Processing, stuck.Status);
            Assert.Null(stuck.ProviderReference);
        }

        provider.Behaviour = c => ChargeResult.Accept("ch_recovered_01");
        Assert.Equal(ProcessingOutcome.Submitted, await ProcessPaymentAsync(services, id));
    }

    [Fact]
    public async Task TerminalPaymentsAreSkippedAsync()
    {
        var (services, fraud, _) = Build();
        var id = await infra.SeedPaymentAsync(services, status: PaymentStatus.Completed, providerReference: $"ch_{Guid.NewGuid():N}"[..20]);

        Assert.Equal(ProcessingOutcome.Skipped, await ProcessPaymentAsync(services, id));
        Assert.Equal(0, fraud.Calls);
    }

    [Fact]
    public async Task DeadLetteredPaymentWithoutProviderReferenceIsFailedAsync()
    {
        var (services, _, _) = Build();
        var id = await infra.SeedPaymentAsync(services, status: PaymentStatus.Processing);

        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IPaymentProcessor>().FailPaymentPermanentlyAsync(id, "circuit open", CancellationToken.None);

        await using var db = infra.CreateDbContext();
        var payment = await db.Payments.SingleAsync(p => p.Id == id);
        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Contains("circuit open", payment.FailureReason);
    }

    [Fact]
    public async Task DeadLetteredPaymentAlreadyAtProviderIsLeftForWebhookAsync()
    {
        var (services, _, _) = Build();
        var id = await infra.SeedPaymentAsync(services, status: PaymentStatus.Processing, providerReference: $"ch_{Guid.NewGuid():N}"[..20]);

        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IPaymentProcessor>().FailPaymentPermanentlyAsync(id, "timeout", CancellationToken.None);

        await using var db = infra.CreateDbContext();
        Assert.Equal(PaymentStatus.Processing, (await db.Payments.SingleAsync(p => p.Id == id)).Status);
    }
}
