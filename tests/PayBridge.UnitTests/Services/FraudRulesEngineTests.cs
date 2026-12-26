using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using PayBridge.FraudService.Rules;

namespace PayBridge.UnitTests.Services;

public class FraudRulesEngineTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
    private FraudRulesEngine Engine(FraudOptions? options = null) => new(Options.Create(options ?? new FraudOptions()), _clock);

    private static FraudInput Input(decimal amount = 42.50m, string token = "tok_visa", string customer = "cust_1") =>
        new(Guid.NewGuid().ToString(), "merchant_demo", amount, "USD", customer, token);

    [Fact]
    public void LowRiskPaymentIsApproved()
    {
        var result = Engine().Evaluate(Input());
        Assert.Equal(Decision.Approve, result.Decision);
        Assert.InRange(result.RiskScore, 0, 59);
    }

    [Fact]
    public void BlocklistedTokenIsRejected()
    {
        var result = Engine().Evaluate(Input(token: "tok_fraud"));
        Assert.Equal(Decision.Reject, result.Decision);
        Assert.Contains("blocklisted_payment_method", result.Reasons);
    }

    [Fact]
    public void VeryHighAmountRaisesTheScoreWithoutRejecting()
    {
        var result = Engine().Evaluate(Input(amount: 9_450m));
        Assert.Equal(Decision.Approve, result.Decision);
        Assert.Equal(55, result.RiskScore); // 5 + 50
        Assert.Contains("very_high_amount", result.Reasons);
    }

    [Fact]
    public void HighAmountAloneGoesToReviewBandWhenThresholdsLowered()
    {
        var result = Engine(new FraudOptions { ReviewThreshold = 30 }).Evaluate(Input(amount: 6_000m));
        Assert.Equal(Decision.Review, result.Decision);
    }

    [Fact]
    public void VelocityRuleTriggersAfterBurstAndResetsAfterWindow()
    {
        var engine = Engine(new FraudOptions { VelocityMaxPayments = 3, VelocityWindowSeconds = 60 });
        for (var i = 0; i < 3; i++) Assert.DoesNotContain("velocity_exceeded", engine.Evaluate(Input(customer: "cust_burst")).Reasons);

        Assert.Contains("velocity_exceeded", engine.Evaluate(Input(customer: "cust_burst")).Reasons);

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.DoesNotContain("velocity_exceeded", engine.Evaluate(Input(customer: "cust_burst")).Reasons);
    }

    [Fact]
    public void ScoreIsCappedAt100()
    {
        var result = Engine().Evaluate(Input(amount: 9_900m, token: "tok_fraud", customer: "cust_fraud_1"));
        Assert.Equal(100, result.RiskScore);
    }
}
