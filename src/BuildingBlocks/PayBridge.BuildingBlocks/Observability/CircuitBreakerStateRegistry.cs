using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace PayBridge.BuildingBlocks.Observability;

public enum CircuitState
{
    Closed = 0,
    Open = 1,
    HalfOpen = 2,
    Isolated = 3
}

/// <summary>Tracks the last known state of every circuit breaker so it can be exported as a gauge.</summary>
public static class CircuitBreakerStateRegistry
{
    private static readonly ConcurrentDictionary<string, CircuitState> States = new();

    public static void Set(string circuit, CircuitState state) => States[circuit] = state;

    public static CircuitState Get(string circuit) =>
        States.TryGetValue(circuit, out var state) ? state : CircuitState.Closed;

    internal static IEnumerable<Measurement<int>> Observe() =>
        States.Select(kv => new Measurement<int>((int)kv.Value, new KeyValuePair<string, object?>("circuit", kv.Key)));
}
