using PayBridge.Domain.Payments;

namespace PayBridge.UnitTests.Domain;

public class PaymentStateMachineTests
{
    [Theory]
    [InlineData(PaymentStatus.Pending, PaymentStatus.Processing, true)]
    [InlineData(PaymentStatus.Pending, PaymentStatus.Cancelled, true)]
    [InlineData(PaymentStatus.Pending, PaymentStatus.Completed, true)] // webhook overtaking processing
    [InlineData(PaymentStatus.Processing, PaymentStatus.Completed, true)]
    [InlineData(PaymentStatus.Processing, PaymentStatus.Failed, true)]
    [InlineData(PaymentStatus.Processing, PaymentStatus.Cancelled, false)]
    [InlineData(PaymentStatus.Processing, PaymentStatus.Pending, false)]
    [InlineData(PaymentStatus.Completed, PaymentStatus.Failed, false)]
    [InlineData(PaymentStatus.Failed, PaymentStatus.Completed, false)]
    [InlineData(PaymentStatus.Cancelled, PaymentStatus.Processing, false)]
    public void CanTransitionMatchesBusinessRules(PaymentStatus from, PaymentStatus to, bool expected) =>
        Assert.Equal(expected, PaymentStateMachine.CanTransition(from, to));

    [Theory]
    [InlineData(PaymentStatus.Completed, true)]
    [InlineData(PaymentStatus.Failed, true)]
    [InlineData(PaymentStatus.Cancelled, true)]
    [InlineData(PaymentStatus.Pending, false)]
    [InlineData(PaymentStatus.Processing, false)]
    public void IsTerminal(PaymentStatus status, bool expected) =>
        Assert.Equal(expected, PaymentStateMachine.IsTerminal(status));

    [Fact]
    public void TerminalStatesHaveNoOutgoingTransitions()
    {
        foreach (var status in Enum.GetValues<PaymentStatus>().Where(PaymentStateMachine.IsTerminal))
            Assert.Empty(PaymentStateMachine.NextStatuses(status));
    }
}
