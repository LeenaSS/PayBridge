using PayBridge.Domain.Merchants;

namespace PayBridge.Domain.Settlements;

public readonly record struct SettlementAmounts(decimal Gross, decimal Fee, decimal Net);

public static class SettlementCalculator
{
    /// <summary>Fee = gross * percent + fixed, rounded half away from zero, never larger than gross.</summary>
    public static SettlementAmounts Calculate(decimal gross, MerchantConfiguration merchant)
    {
        if (gross <= 0) throw new ArgumentOutOfRangeException(nameof(gross), "Gross amount must be positive.");

        var fee = decimal.Round(gross * merchant.FeePercent / 100m + merchant.FixedFee, 2, MidpointRounding.AwayFromZero);
        fee = Math.Min(fee, gross);
        return new SettlementAmounts(gross, fee, gross - fee);
    }

    /// <summary>T+1 business day settlement (weekends skipped).</summary>
    public static DateOnly NextSettlementDate(DateTimeOffset completedAt)
    {
        var date = DateOnly.FromDateTime(completedAt.UtcDateTime).AddDays(1);
        while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            date = date.AddDays(1);
        return date;
    }
}
