using PayBridge.Domain.Payments;

namespace PayBridge.PaymentApi.Application.Payments;

/// <summary>Converts domain entities into the API's response DTOs.</summary>
public static class PaymentMapper
{
    public static PaymentResponse ToResponse(Payment payment) => new()
    {
        Id = payment.Id,
        MerchantId = payment.MerchantId,
        Amount = payment.Amount,
        Currency = payment.Currency,
        Status = payment.Status,
        CustomerReference = payment.CustomerReference,
        PaymentMethod = MaskToken(payment.PaymentMethodToken),
        ProviderReference = payment.ProviderReference,
        FailureReason = payment.FailureReason,
        FraudRiskScore = payment.FraudRiskScore,
        CreatedAt = payment.CreatedAt,
        UpdatedAt = payment.UpdatedAt,
        CompletedAt = payment.CompletedAt
    };

    public static PaymentHistoryResponse ToResponse(PaymentHistoryEntry entry) => new()
    {
        Id = entry.Id,
        FromStatus = entry.FromStatus,
        ToStatus = entry.ToStatus,
        Reason = entry.Reason,
        Source = entry.Source,
        TraceId = entry.TraceId,
        OccurredAt = entry.OccurredAt
    };

    /// <summary>Never echo full tokens back: tok_visa -> tok_****isa.</summary>
    public static string MaskToken(string token) =>
        token.Length <= 7 ? "tok_****" : $"{token[..4]}****{token[^3..]}";
}
