using PayBridge.Domain.Payments;

namespace PayBridge.Domain.Common;

public class DomainException(string message) : Exception(message);

public sealed class InvalidPaymentTransitionException(Guid paymentId, PaymentStatus from, PaymentStatus to)
    : DomainException($"Payment {paymentId} cannot transition from {from} to {to}.")
{
    public Guid PaymentId { get; } = paymentId;
    public PaymentStatus From { get; } = from;
    public PaymentStatus To { get; } = to;
}
