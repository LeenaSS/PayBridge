using PayBridge.ProviderService.Simulation;

namespace PayBridge.UnitTests.Services;

public class ChargeSimulatorTests
{
    [Theory]
    [InlineData("tok_visa", ChargeBehaviour.AcceptAndSucceed)]
    [InlineData("tok_decline", ChargeBehaviour.Decline)]
    [InlineData("tok_insufficient_funds", ChargeBehaviour.AcceptAndFail)]
    [InlineData("tok_error", ChargeBehaviour.AlwaysError)]
    [InlineData("tok_flaky", ChargeBehaviour.Flaky)]
    [InlineData("tok_timeout", ChargeBehaviour.Slow)]
    [InlineData("TOK_DECLINE", ChargeBehaviour.Decline)]
    public void TokenDrivesBehaviour(string token, ChargeBehaviour expected) =>
        Assert.Equal(expected, ChargeSimulator.Decide(token, duplicateRate: 0, randomDraw: 0.5).Behaviour);

    [Fact]
    public void DuplicateWebhookTokenAlwaysDuplicates() =>
        Assert.True(ChargeSimulator.Decide("tok_duplicate_webhook", 0, 0.99).HasDuplicateWebhook);

    [Fact]
    public void DuplicateRateIsAppliedFromRandomDraw()
    {
        Assert.True(ChargeSimulator.Decide("tok_visa", 0.2, 0.1).HasDuplicateWebhook);
        Assert.False(ChargeSimulator.Decide("tok_visa", 0.2, 0.3).HasDuplicateWebhook);
    }

    [Fact]
    public void StoreIsIdempotentPerKey()
    {
        var store = new ChargeStore();
        var first = new Charge("ch_1", "key", "pay", 10, "USD", "succeeded", null, DateTimeOffset.UtcNow);
        var second = first with { ProviderReference = "ch_2" };

        Assert.True(store.GetOrAdd(first).IsCreated);
        var (stored, isCreated) = store.GetOrAdd(second);
        Assert.False(isCreated);
        Assert.Equal("ch_1", stored.ProviderReference);
    }
}
