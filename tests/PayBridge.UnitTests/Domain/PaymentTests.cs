using PayBridge.Domain.Common;
using PayBridge.Domain.Payments;

namespace PayBridge.UnitTests.Domain;

public class PaymentTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private static Payment NewPayment(decimal amount = 49.99m) =>
        Payment.Create("merchant_demo", amount, "usd", "cust_1", "tok_visa", "idem-key-0001", "fp", "00-trace", Now);

    [Fact]
    public void CreateNormalisesAndStartsPending()
    {
        var payment = NewPayment(10.005m);

        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal("USD", payment.Currency);
        Assert.Equal(10.01m, payment.Amount); // rounded half away from zero
        Assert.NotEqual(Guid.Empty, payment.Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void CreateRejectsNonPositiveAmounts(decimal amount) =>
        Assert.Throws<DomainException>(() => NewPayment(amount));

    [Fact]
    public void TransitionToReturnsHistoryEntryAndUpdatesStatus()
    {
        var payment = NewPayment();

        var entry = payment.TransitionTo(PaymentStatus.Processing, "start", "test", "trace", Now.AddSeconds(1));

        Assert.NotNull(entry);
        Assert.Equal(PaymentStatus.Pending, entry!.FromStatus);
        Assert.Equal(PaymentStatus.Processing, entry.ToStatus);
        Assert.Equal(PaymentStatus.Processing, payment.Status);
        Assert.Null(payment.CompletedAt);
    }

    [Fact]
    public void TransitionToSameStatusIsIdempotentNoop()
    {
        var payment = NewPayment();
        payment.TransitionTo(PaymentStatus.Processing, "start", "test", null, Now);

        Assert.Null(payment.TransitionTo(PaymentStatus.Processing, "again", "test", null, Now));
    }

    [Fact]
    public void TransitionToFailedSetsReasonAndCompletionTime()
    {
        var payment = NewPayment();
        payment.TransitionTo(PaymentStatus.Processing, "start", "test", null, Now);
        payment.TransitionTo(PaymentStatus.Failed, "card_declined", "test", null, Now.AddSeconds(5));

        Assert.Equal("card_declined", payment.FailureReason);
        Assert.Equal(Now.AddSeconds(5), payment.CompletedAt);
    }

    [Fact]
    public void TerminalPaymentCannotBeReopened()
    {
        var payment = NewPayment();
        payment.TransitionTo(PaymentStatus.Completed, "ok", "test", null, Now);

        var ex = Assert.Throws<InvalidPaymentTransitionException>(() =>
            payment.TransitionTo(PaymentStatus.Processing, "retry", "test", null, Now));
        Assert.Equal(PaymentStatus.Completed, ex.From);
    }

    [Fact]
    public void ProviderReferenceCannotBeOverwritten()
    {
        var payment = NewPayment();
        payment.AttachProviderReference("ch_1", Now);
        payment.AttachProviderReference("ch_1", Now); // same value is fine (idempotent)

        Assert.Throws<DomainException>(() => payment.AttachProviderReference("ch_2", Now));
    }

    [Fact]
    public void FraudScoreIsClamped()
    {
        var payment = NewPayment();
        payment.RecordFraudAssessment(150, Now);
        Assert.Equal(100, payment.FraudRiskScore);
    }
}
