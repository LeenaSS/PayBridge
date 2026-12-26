using PayBridge.PaymentApi.Application.Payments;

namespace PayBridge.UnitTests.PaymentApi;

public class RequestFingerprintTests
{
    private static CreatePaymentRequest Request(Action<CreatePaymentRequest>? change = null)
    {
        var request = new CreatePaymentRequest
        {
            MerchantId = "merchant_demo", Amount = 10m, Currency = "usd", CustomerReference = "cust_1",
            PaymentMethodToken = "tok_visa"
        };
        change?.Invoke(request);
        return request;
    }

    [Fact]
    public void EquivalentRequestsProduceTheSameFingerprint()
    {
        var a = RequestFingerprint.Compute(Request());
        var b = RequestFingerprint.Compute(Request(r => { r.Amount = 10.00m; r.Currency = "USD"; }));
        Assert.Equal(a, b);
        Assert.Equal(64, a.Length);
    }

    [Fact]
    public void DifferentAmountChangesTheFingerprint() =>
        Assert.NotEqual(RequestFingerprint.Compute(Request()), RequestFingerprint.Compute(Request(r => r.Amount = 10.01m)));

    [Theory]
    [InlineData("tok_visa", "tok_****isa")]
    [InlineData("tok_insufficient_funds", "tok_****nds")]
    [InlineData("tok_ab", "tok_****")]
    public void TokensAreMaskedInResponses(string token, string expected) =>
        Assert.Equal(expected, PaymentMapper.MaskToken(token));
}
