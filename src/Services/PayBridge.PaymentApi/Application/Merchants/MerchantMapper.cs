using PayBridge.Domain.Merchants;

namespace PayBridge.PaymentApi.Application.Merchants;

/// <summary>Converts merchant entities into the API's response DTOs.</summary>
public static class MerchantMapper
{
    public static MerchantResponse ToResponse(MerchantConfiguration merchant) => new()
    {
        MerchantId = merchant.MerchantId,
        Name = merchant.Name,
        IsActive = merchant.IsActive,
        MaxTransactionAmount = merchant.MaxTransactionAmount,
        SupportedCurrencies = merchant.SupportedCurrencies,
        FeePercent = merchant.FeePercent,
        FixedFee = merchant.FixedFee,
        CreatedAt = merchant.CreatedAt,
        UpdatedAt = merchant.UpdatedAt
    };
}
