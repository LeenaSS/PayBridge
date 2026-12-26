using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;

namespace PayBridge.BuildingBlocks.Observability;

/// <summary>W3C trace-context propagation helpers for non-HTTP transports (RabbitMQ headers, DB columns).</summary>
public static class TraceContext
{
    public static readonly TextMapPropagator Propagator =
        new CompositeTextMapPropagator([new TraceContextPropagator(), new BaggagePropagator()]);

    public static void Inject(Activity? activity, IDictionary<string, object?> headers)
    {
        var context = activity?.Context ?? default;
        if (context == default) return;
        Propagator.Inject(new PropagationContext(context, Baggage.Current), headers,
            static (carrier, key, value) => carrier[key] = value);
    }

    public static PropagationContext Extract(IDictionary<string, object?>? headers)
    {
        if (headers is null) return default;
        return Propagator.Extract(default, headers, static (carrier, key) =>
        {
            if (!carrier.TryGetValue(key, out var value) || value is null) return [];
            return value switch
            {
                byte[] bytes => [System.Text.Encoding.UTF8.GetString(bytes)],
                string s => [s],
                _ => [value.ToString()!]
            };
        });
    }

    /// <summary>Parses a stored W3C traceparent (e.g. from the payments table) into an <see cref="ActivityContext"/>.</summary>
    public static ActivityContext ParseTraceParent(string? traceParent, string? traceState = null) =>
        !string.IsNullOrWhiteSpace(traceParent) && ActivityContext.TryParse(traceParent, traceState, isRemote: true, out var ctx)
            ? ctx
            : default;
}
