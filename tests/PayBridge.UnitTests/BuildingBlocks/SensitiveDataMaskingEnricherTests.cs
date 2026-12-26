using PayBridge.BuildingBlocks.Observability;
using Serilog.Events;
using Serilog.Parsing;

namespace PayBridge.UnitTests.BuildingBlocks;

public class SensitiveDataMaskingEnricherTests
{
    private static LogEvent Event(params LogEventProperty[] properties) =>
        new(DateTimeOffset.UtcNow, LogEventLevel.Information, null,
            new MessageTemplateParser().Parse("test"), properties);

    [Fact]
    public void SensitiveScalarPropertiesAreMasked()
    {
        var evt = Event(
            new LogEventProperty("Email", new ScalarValue("jane@example.com")),
            new LogEventProperty("CardNumber", new ScalarValue("4111111111111111")),
            new LogEventProperty("PaymentId", new ScalarValue("abc")));

        new SensitiveDataMaskingEnricher().Enrich(evt, null!);

        Assert.Equal(SensitiveDataMaskingEnricher.Mask, ((ScalarValue)evt.Properties["Email"]).Value);
        Assert.Equal(SensitiveDataMaskingEnricher.Mask, ((ScalarValue)evt.Properties["CardNumber"]).Value);
        Assert.Equal("abc", ((ScalarValue)evt.Properties["PaymentId"]).Value);
    }

    [Fact]
    public void NestedStructuresAreMasked()
    {
        var customer = new StructureValue([
            new LogEventProperty("Name", new ScalarValue("Jane")),
            new LogEventProperty("Email", new ScalarValue("jane@example.com"))
        ]);
        var evt = Event(new LogEventProperty("Customer", customer));

        new SensitiveDataMaskingEnricher().Enrich(evt, null!);

        var masked = (StructureValue)evt.Properties["Customer"];
        Assert.Equal(SensitiveDataMaskingEnricher.Mask, ((ScalarValue)masked.Properties.Single(p => p.Name == "Email").Value).Value);
        Assert.Equal("Jane", ((ScalarValue)masked.Properties.Single(p => p.Name == "Name").Value).Value);
    }
}
