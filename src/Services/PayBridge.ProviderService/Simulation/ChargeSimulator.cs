namespace PayBridge.ProviderService.Simulation;

public sealed class ProviderOptions
{
    public const string SectionName = "Provider";

    public string WebhookUrl { get; set; } = "http://localhost:5003/api/webhooks/provider";
    public string WebhookSecret { get; set; } = "whsec_dev_only_change_me";
    public int WebhookDelayMinMs { get; set; } = 500;
    public int WebhookDelayMaxMs { get; set; } = 2000;

    /// <summary>Probability that a webhook is delivered twice (real providers do this; receivers must dedupe).</summary>
    public double DuplicateWebhookRate { get; set; } = 0.2;

    /// <summary>Probability of a random 503 on charge requests (chaos).</summary>
    public double FailureRate { get; set; }

    public int TimeoutTokenDelayMs { get; set; } = 10_000;
    public int FlakyFailuresBeforeSuccess { get; set; } = 2;
}

public enum ChargeBehaviour
{
    /// <summary>Accepted now, success webhook later.</summary>
    AcceptAndSucceed,
    /// <summary>Accepted now, failure webhook later (e.g. insufficient funds detected asynchronously).</summary>
    AcceptAndFail,
    /// <summary>Synchronous decline (HTTP 402).</summary>
    Decline,
    /// <summary>HTTP 503 every time – drives the circuit breaker open.</summary>
    AlwaysError,
    /// <summary>HTTP 503 for the first N attempts per idempotency key, then accepted – exercises retries.</summary>
    Flaky,
    /// <summary>Responds slower than the client's timeout.</summary>
    Slow
}

public sealed record SimulatedOutcome(ChargeBehaviour Behaviour, string? FailureReason, bool HasDuplicateWebhook);

/// <summary>Pure decision logic for the mock provider, driven by well-known test tokens.</summary>
public static class ChargeSimulator
{
    public static SimulatedOutcome Decide(string token, double duplicateRate, double randomDraw)
    {
        var duplicate = token.Equals("tok_duplicate_webhook", StringComparison.OrdinalIgnoreCase) || randomDraw < duplicateRate;
        return token.ToLowerInvariant() switch
        {
            "tok_decline" or "tok_declined" => new(ChargeBehaviour.Decline, "card_declined", false),
            "tok_insufficient_funds" => new(ChargeBehaviour.AcceptAndFail, "insufficient_funds", duplicate),
            "tok_error" => new(ChargeBehaviour.AlwaysError, "provider_unavailable", false),
            "tok_flaky" => new(ChargeBehaviour.Flaky, null, duplicate),
            "tok_timeout" => new(ChargeBehaviour.Slow, null, duplicate),
            _ => new(ChargeBehaviour.AcceptAndSucceed, null, duplicate)
        };
    }
}
