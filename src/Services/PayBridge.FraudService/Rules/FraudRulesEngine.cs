using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace PayBridge.FraudService.Rules;

public sealed class FraudOptions
{
    public const string SectionName = "Fraud";

    public int RejectThreshold { get; set; } = 80;
    public int ReviewThreshold { get; set; } = 60;
    public decimal HighAmountThreshold { get; set; } = 5_000m;
    public decimal VeryHighAmountThreshold { get; set; } = 9_000m;

    public int VelocityWindowSeconds { get; set; } = 60;
    public int VelocityMaxPayments { get; set; } = 5;

    /// <summary>Chaos: probability (0-1) of returning UNAVAILABLE to exercise client retries / circuit breaker.</summary>
    public double FailureRate { get; set; }
    public int MinLatencyMs { get; set; } = 10;
    public int MaxLatencyMs { get; set; } = 60;
}

public enum Decision
{
    Approve,
    Review,
    Reject
}

public sealed record FraudInput(string PaymentId, string MerchantId, decimal Amount, string Currency,
    string CustomerReference, string PaymentMethodToken);

public sealed record FraudResult(Decision Decision, int RiskScore, IReadOnlyList<string> Reasons);

/// <summary>Deterministic, explainable scoring rules plus a per-customer velocity check.</summary>
public sealed class FraudRulesEngine(IOptions<FraudOptions> options, TimeProvider clock)
{
    public const string ModelVersion = "rules-v1.2";
    private readonly ConcurrentDictionary<string, ConcurrentQueue<DateTimeOffset>> _velocity = new();

    public FraudResult Evaluate(FraudInput input)
    {
        var fraudOptions = options.Value;
        var score = 5;
        var reasons = new List<string>();

        if (input.Amount >= fraudOptions.VeryHighAmountThreshold) { score += 50; reasons.Add("very_high_amount"); }
        else if (input.Amount >= fraudOptions.HighAmountThreshold) { score += 30; reasons.Add("high_amount"); }

        // Deterministic test triggers.
        if (input.PaymentMethodToken.StartsWith("tok_fraud", StringComparison.OrdinalIgnoreCase))
        {
            score += 90;
            reasons.Add("blocklisted_payment_method");
        }
        if (input.CustomerReference.StartsWith("cust_fraud", StringComparison.OrdinalIgnoreCase))
        {
            score += 80;
            reasons.Add("blocklisted_customer");
        }

        var recent = RecordAndCount(input.CustomerReference, TimeSpan.FromSeconds(fraudOptions.VelocityWindowSeconds));
        if (recent > fraudOptions.VelocityMaxPayments)
        {
            score += 25;
            reasons.Add("velocity_exceeded");
        }

        // Round amounts are a weak fraud signal (card testing often uses round numbers).
        if (input.Amount >= 100 && input.Amount % 100 == 0)
        {
            score += 5;
            reasons.Add("round_amount");
        }

        score = Math.Clamp(score, 0, 100);
        var decision = score >= fraudOptions.RejectThreshold ? Decision.Reject
            : score >= fraudOptions.ReviewThreshold ? Decision.Review
            : Decision.Approve;
        if (reasons.Count == 0) reasons.Add("no_risk_signals");
        return new FraudResult(decision, score, reasons);
    }

    private int RecordAndCount(string customer, TimeSpan window)
    {
        var now = clock.GetUtcNow();
        var queue = _velocity.GetOrAdd(customer, _ => new ConcurrentQueue<DateTimeOffset>());
        queue.Enqueue(now);
        while (queue.TryPeek(out var oldest) && now - oldest > window) queue.TryDequeue(out _);
        return queue.Count;
    }
}
