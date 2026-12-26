using System.Diagnostics;
using Serilog.Core;
using Serilog.Events;

namespace PayBridge.BuildingBlocks.Observability;

/// <summary>Adds TraceId / SpanId of the current Activity so logs can be joined with Jaeger traces.</summary>
public sealed class ActivityEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        var activity = Activity.Current;
        if (activity is null) return;
        logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("TraceId", activity.TraceId.ToHexString()));
        logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("SpanId", activity.SpanId.ToHexString()));

        // Surface the payment id carried as a span tag/baggage even when no log scope was opened.
        if (activity.GetTagItem("payment.id") is { } paymentId)
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("PaymentId", paymentId.ToString()));
    }
}

/// <summary>
/// Defence in depth against PII leaks: masks well-known sensitive property names even if a
/// developer accidentally logs them.
/// </summary>
public sealed class SensitiveDataMaskingEnricher : ILogEventEnricher
{
    public const string Mask = "***REDACTED***";

    private static readonly HashSet<string> SensitiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Email", "CustomerEmail", "CardNumber", "Pan", "Cvv", "Cvc", "ExpiryDate", "Password", "Secret",
        "Authorization", "PaymentMethodToken", "Token", "Iban", "AccountNumber", "PhoneNumber", "Signature"
    };

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var name in logEvent.Properties.Keys.ToList())
        {
            if (SensitiveNames.Contains(name))
                logEvent.AddOrUpdateProperty(new LogEventProperty(name, new ScalarValue(Mask)));
            else if (logEvent.Properties[name] is StructureValue structure)
                logEvent.AddOrUpdateProperty(new LogEventProperty(name, MaskStructure(structure)));
        }
    }

    private static StructureValue MaskStructure(StructureValue structure) =>
        new(structure.Properties.Select(p => SensitiveNames.Contains(p.Name)
            ? new LogEventProperty(p.Name, new ScalarValue(Mask))
            : p.Value is StructureValue nested ? new LogEventProperty(p.Name, MaskStructure(nested)) : p), structure.TypeTag);
}
