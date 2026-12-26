using System.Diagnostics;
using Grpc.Core;
using Microsoft.Extensions.Http.Resilience;
using PayBridge.BuildingBlocks.Observability;
using Polly;
using Polly.CircuitBreaker;
using CircuitState = PayBridge.BuildingBlocks.Observability.CircuitState;
using Polly.Retry;
using Polly.Timeout;

namespace PayBridge.ProcessingService.Resilience;

public sealed class ResilienceSettings
{
    public int MaxRetryAttempts { get; set; } = 3;
    public int RetryBaseDelayMs { get; set; } = 200;
    public int AttemptTimeoutMs { get; set; } = 3_000;
    public int TotalTimeoutMs { get; set; } = 15_000;
    public double FailureRatio { get; set; } = 0.5;
    public int MinimumThroughput { get; set; } = 5;
    public int SamplingDurationSeconds { get; set; } = 30;
    public int BreakDurationSeconds { get; set; } = 20;
}

/// <summary>
/// Polly v8 pipelines. Order (outer -> inner): total timeout, retry (exponential + jitter),
/// circuit breaker, per-attempt timeout. Every retry and breaker transition is exported as a metric
/// and as a span event so it is visible in Jaeger next to the failing call.
/// </summary>
public static class ResiliencePolicies
{
    public const string FraudPipeline = "fraud-service";
    public const string ProviderPipeline = "payment-provider";

    public static void ConfigureProvider(ResiliencePipelineBuilder<HttpResponseMessage> builder, ResilienceSettings settings,
        ILogger logger, TimeProvider? timeProvider = null)
    {
        if (timeProvider is not null) builder.TimeProvider = timeProvider;
        CircuitBreakerStateRegistry.Set(ProviderPipeline, CircuitState.Closed);

        builder
            .AddTimeout(TimeSpan.FromMilliseconds(settings.TotalTimeoutMs))
            .AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = settings.MaxRetryAttempts,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = TimeSpan.FromMilliseconds(settings.RetryBaseDelayMs),
                OnRetry = args =>
                {
                    var reason = args.Outcome.Exception?.GetType().Name ?? $"HTTP {(int?)args.Outcome.Result?.StatusCode}";
                    OnRetry(ProviderPipeline, args.AttemptNumber, args.RetryDelay, reason, logger);
                    return default;
                }
            })
            .AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
            {
                FailureRatio = settings.FailureRatio,
                MinimumThroughput = settings.MinimumThroughput,
                SamplingDuration = TimeSpan.FromSeconds(settings.SamplingDurationSeconds),
                BreakDuration = TimeSpan.FromSeconds(settings.BreakDurationSeconds),
                OnOpened = _ => OnCircuitStateChangedAsync(ProviderPipeline, CircuitState.Open, logger),
                OnClosed = _ => OnCircuitStateChangedAsync(ProviderPipeline, CircuitState.Closed, logger),
                OnHalfOpened = _ => OnCircuitStateChangedAsync(ProviderPipeline, CircuitState.HalfOpen, logger)
            })
            .AddTimeout(TimeSpan.FromMilliseconds(settings.AttemptTimeoutMs));
    }

    public static void ConfigureFraud(ResiliencePipelineBuilder builder, ResilienceSettings settings, ILogger logger,
        TimeProvider? timeProvider = null)
    {
        if (timeProvider is not null) builder.TimeProvider = timeProvider;
        CircuitBreakerStateRegistry.Set(FraudPipeline, CircuitState.Closed);

        var transient = new PredicateBuilder()
            .Handle<RpcException>(IsTransient)
            .Handle<TimeoutRejectedException>();

        builder
            .AddTimeout(TimeSpan.FromMilliseconds(settings.TotalTimeoutMs))
            .AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = transient,
                MaxRetryAttempts = settings.MaxRetryAttempts,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = TimeSpan.FromMilliseconds(settings.RetryBaseDelayMs),
                OnRetry = args =>
                {
                    var reason = args.Outcome.Exception is RpcException rpc ? $"gRPC {rpc.StatusCode}" : args.Outcome.Exception?.GetType().Name ?? "unknown";
                    OnRetry(FraudPipeline, args.AttemptNumber, args.RetryDelay, reason, logger);
                    return default;
                }
            })
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                ShouldHandle = transient,
                FailureRatio = settings.FailureRatio,
                MinimumThroughput = settings.MinimumThroughput,
                SamplingDuration = TimeSpan.FromSeconds(settings.SamplingDurationSeconds),
                BreakDuration = TimeSpan.FromSeconds(settings.BreakDurationSeconds),
                OnOpened = _ => OnCircuitStateChangedAsync(FraudPipeline, CircuitState.Open, logger),
                OnClosed = _ => OnCircuitStateChangedAsync(FraudPipeline, CircuitState.Closed, logger),
                OnHalfOpened = _ => OnCircuitStateChangedAsync(FraudPipeline, CircuitState.HalfOpen, logger)
            })
            .AddTimeout(TimeSpan.FromMilliseconds(settings.AttemptTimeoutMs));
    }

    public static bool IsTransient(RpcException ex) => ex.StatusCode is
        StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.ResourceExhausted or StatusCode.Aborted;

    private static void OnRetry(string dependency, int attempt, TimeSpan delay, string reason, ILogger logger)
    {
        PayBridgeTelemetry.RetryAttempts.Add(1, new TagList { { "dependency", dependency } });
        Activity.Current?.AddEvent(new ActivityEvent("retry", tags: new ActivityTagsCollection
        {
            ["dependency"] = dependency,
            ["retry.attempt"] = attempt + 1,
            ["retry.delay_ms"] = delay.TotalMilliseconds,
            ["retry.reason"] = reason
        }));
        logger.LogWarning("Retrying {Dependency} (attempt {Attempt}) in {DelayMs:F0} ms after {Reason}",
            dependency, attempt + 1, delay.TotalMilliseconds, reason);
    }

    private static ValueTask OnCircuitStateChangedAsync(string dependency, CircuitState state, ILogger logger)
    {
        CircuitBreakerStateRegistry.Set(dependency, state);
        Activity.Current?.AddEvent(new ActivityEvent("circuit_breaker." + state.ToString().ToLowerInvariant(),
            tags: new ActivityTagsCollection { ["dependency"] = dependency }));
        if (state == CircuitState.Open)
            logger.LogError("Circuit breaker for {Dependency} OPENED - calls will fail fast", dependency);
        else
            logger.LogWarning("Circuit breaker for {Dependency} is now {State}", dependency, state);
        return default;
    }
}
