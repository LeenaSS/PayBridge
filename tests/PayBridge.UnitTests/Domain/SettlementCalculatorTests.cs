using PayBridge.Domain.Merchants;
using PayBridge.Domain.Settlements;

namespace PayBridge.UnitTests.Domain;

public class SettlementCalculatorTests
{
    private static MerchantConfiguration Merchant(decimal percent, decimal fixedFee) =>
        new() { MerchantId = "m", Name = "m", FeePercent = percent, FixedFee = fixedFee, MaxTransactionAmount = 10_000 };

    [Theory]
    [InlineData(100.00, 2.9, 0.30, 3.20, 96.80)]
    [InlineData(49.99, 2.9, 0.30, 1.75, 48.24)]  // 1.44971 + 0.30 = 1.74971 -> 1.75
    [InlineData(10.00, 0, 0, 0, 10.00)]
    public void CalculatesFeeAndNet(decimal gross, decimal percent, decimal fixedFee, decimal expectedFee, decimal expectedNet)
    {
        var result = SettlementCalculator.Calculate(gross, Merchant(percent, fixedFee));

        Assert.Equal(expectedFee, result.Fee);
        Assert.Equal(expectedNet, result.Net);
        Assert.Equal(gross, result.Fee + result.Net);
    }

    [Fact]
    public void FeeNeverExceedsGross()
    {
        var result = SettlementCalculator.Calculate(0.10m, Merchant(2.9m, 0.30m));
        Assert.Equal(0.10m, result.Fee);
        Assert.Equal(0m, result.Net);
    }

    [Theory]
    [InlineData("2026-12-14", "2026-12-15")] // Monday -> Tuesday
    [InlineData("2026-12-18", "2026-12-21")] // Friday -> Monday
    [InlineData("2026-12-19", "2026-12-21")] // Saturday -> Monday
    [InlineData("2026-12-20", "2026-12-21")] // Sunday -> Monday
    public void SettlesOnNextBusinessDay(string completed, string expected)
    {
        var completedAt = DateTimeOffset.Parse(completed + "T15:00:00Z");
        Assert.Equal(DateOnly.Parse(expected), SettlementCalculator.NextSettlementDate(completedAt));
    }
}
