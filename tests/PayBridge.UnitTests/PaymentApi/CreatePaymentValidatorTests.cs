using PayBridge.Domain.Merchants;
using PayBridge.PaymentApi.Application.Payments;

namespace PayBridge.UnitTests.PaymentApi;

public class CreatePaymentValidatorTests
{
    private static readonly MerchantConfiguration Merchant = new()
    {
        MerchantId = "merchant_demo", Name = "Demo", IsActive = true, MaxTransactionAmount = 1000m,
        SupportedCurrencies = ["USD", "EUR"], FeePercent = 2.9m, FixedFee = 0.3m
    };

    private static CreatePaymentRequest Valid(Action<CreatePaymentRequest>? change = null)
    {
        var request = new CreatePaymentRequest
        {
            MerchantId = "merchant_demo", Amount = 25.50m, Currency = "USD", CustomerReference = "cust_42",
            PaymentMethodToken = "tok_visa"
        };
        change?.Invoke(request);
        return request;
    }

    [Fact]
    public void ValidRequestHasNoErrors() =>
        Assert.Empty(CreatePaymentValidator.Validate(Valid(), Merchant));

    [Fact]
    public void UnknownMerchantIsRejected() =>
        Assert.Contains("merchantId", CreatePaymentValidator.Validate(Valid(), null).Keys);

    [Fact]
    public void InactiveMerchantIsRejected()
    {
        var inactive = new MerchantConfiguration
        {
            MerchantId = "x", Name = "x", IsActive = false, MaxTransactionAmount = 1000, SupportedCurrencies = ["USD"]
        };
        Assert.Contains("merchantId", CreatePaymentValidator.Validate(Valid(), inactive).Keys);
    }

    [Theory]
    [InlineData(1000.01)]
    [InlineData(10.123)]
    [InlineData(0)]
    public void InvalidAmountsAreRejected(decimal amount) =>
        Assert.Contains("amount", CreatePaymentValidator.Validate(Valid(r => r.Amount = amount), Merchant).Keys);

    [Theory]
    [InlineData("GBP")] // not enabled for merchant
    [InlineData("US")]
    [InlineData("usdd")]
    public void InvalidCurrenciesAreRejected(string currency) =>
        Assert.Contains("currency", CreatePaymentValidator.Validate(Valid(r => r.Currency = currency), Merchant).Keys);

    [Theory]
    [InlineData("4111111111111111")]
    [InlineData("visa")]
    public void RawCardDataIsRejected(string token) =>
        Assert.Contains("paymentMethodToken", CreatePaymentValidator.Validate(Valid(r => r.PaymentMethodToken = token), Merchant).Keys);

    [Theory]
    [InlineData("jane@example.com")]
    [InlineData("4111111111111111")]
    public void PiiInCustomerReferenceIsRejected(string reference) =>
        Assert.Contains("customerReference", CreatePaymentValidator.Validate(Valid(r => r.CustomerReference = reference), Merchant).Keys);

    [Theory]
    [InlineData(null, false)]
    [InlineData("short", false)]
    [InlineData("has spaces in it", false)]
    [InlineData("order-1042-attempt-1", true)]
    [InlineData("3f2c1f9e-5a8b-4b8e-9f1d-0c6d0a4b9d21", true)]
    public void IdempotencyKeyFormat(string? key, bool valid) =>
        Assert.Equal(valid, CreatePaymentValidator.ValidateIdempotencyKey(key) is null);
}
