using System.ComponentModel.DataAnnotations;
using PayBridge.Domain.Payments;

namespace PayBridge.PaymentApi.Application.Payments;

/// <summary>Request to create a payment. Card data is never accepted: clients send a provider token.</summary>
public sealed class CreatePaymentRequest
{
    /// <example>merchant_demo</example>
    [Required, StringLength(64)]
    public string MerchantId { get; set; } = default!;

    /// <summary>Amount in major units with at most two decimals.</summary>
    /// <example>49.99</example>
    [Range(typeof(decimal), "0.01", "1000000")]
    public decimal Amount { get; set; }

    /// <summary>ISO-4217 currency code.</summary>
    /// <example>USD</example>
    [Required, StringLength(3, MinimumLength = 3)]
    public string Currency { get; set; } = default!;

    /// <summary>Opaque merchant customer id. Do not send e-mail addresses or names.</summary>
    /// <example>cust_8f2a91</example>
    [Required, StringLength(128)]
    public string CustomerReference { get; set; } = default!;

    /// <summary>Provider payment-method token. Test tokens: tok_visa, tok_decline, tok_insufficient_funds, tok_flaky, tok_error, tok_timeout, tok_fraud.</summary>
    /// <example>tok_visa</example>
    [Required, StringLength(128)]
    public string PaymentMethodToken { get; set; } = default!;
}

public sealed class PaymentResponse
{
    public Guid Id { get; set; }
    public string MerchantId { get; set; } = default!;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = default!;
    public PaymentStatus Status { get; set; }
    public string CustomerReference { get; set; } = default!;
    public string PaymentMethod { get; set; } = default!;
    public string? ProviderReference { get; set; }
    public string? FailureReason { get; set; }
    public int? FraudRiskScore { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class PaymentHistoryResponse
{
    public long Id { get; set; }
    public PaymentStatus? FromStatus { get; set; }
    public PaymentStatus ToStatus { get; set; }
    public string Reason { get; set; } = default!;
    public string Source { get; set; } = default!;
    public string? TraceId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

public sealed class PaymentQuery
{
    public string? MerchantId { get; set; }
    public PaymentStatus? Status { get; set; }
    public string? CustomerReference { get; set; }
    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? To { get; set; }
    public decimal? MinAmount { get; set; }
    public decimal? MaxAmount { get; set; }

    /// <summary>createdAt (default), amount or updatedAt.</summary>
    public string SortBy { get; set; } = "createdAt";

    /// <summary>asc or desc (default).</summary>
    public string SortDirection { get; set; } = "desc";

    [Range(1, int.MaxValue)]
    public int Page { get; set; } = 1;

    [Range(1, 100)]
    public int PageSize { get; set; } = 20;
}

public sealed class CreatePaymentResult
{
    public PaymentResponse Payment { get; set; } = default!;
    public bool IsReplayed { get; set; }
}
