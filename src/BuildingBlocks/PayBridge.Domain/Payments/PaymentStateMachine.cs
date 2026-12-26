namespace PayBridge.Domain.Payments;

/// <summary>
/// Single source of truth for allowed payment status transitions.
/// </summary>
public static class PaymentStateMachine
{
    private static readonly IReadOnlyDictionary<PaymentStatus, PaymentStatus[]> Allowed =
        new Dictionary<PaymentStatus, PaymentStatus[]>
        {
            // Pending -> Completed/Failed is allowed because a provider webhook can overtake
            // the processing service's own status update.
            [PaymentStatus.Pending] = [PaymentStatus.Processing, PaymentStatus.Completed, PaymentStatus.Failed, PaymentStatus.Cancelled],
            [PaymentStatus.Processing] = [PaymentStatus.Completed, PaymentStatus.Failed],
            [PaymentStatus.Completed] = [],
            [PaymentStatus.Failed] = [],
            [PaymentStatus.Cancelled] = []
        };

    public static bool CanTransition(PaymentStatus from, PaymentStatus to) =>
        Allowed.TryGetValue(from, out var targets) && targets.Contains(to);

    public static bool IsTerminal(PaymentStatus status) =>
        status is PaymentStatus.Completed or PaymentStatus.Failed or PaymentStatus.Cancelled;

    public static IReadOnlyCollection<PaymentStatus> NextStatuses(PaymentStatus from) =>
        Allowed.TryGetValue(from, out var targets) ? targets : [];
}
