using PayBridge.BuildingBlocks.Security;

namespace PayBridge.UnitTests.BuildingBlocks;

public class WebhookSignatureTests
{
    private const string Secret = "whsec_test";
    private const string Body = """{"eventId":"evt_1","status":"succeeded"}""";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    [Fact]
    public void ValidSignatureVerifies()
    {
        var header = WebhookSignature.Create(Secret, Body, Now);
        Assert.True(WebhookSignature.Verify(Secret, Body, header, Now.AddSeconds(30), Tolerance));
    }

    [Fact]
    public void TamperedBodyFails()
    {
        var header = WebhookSignature.Create(Secret, Body, Now);
        Assert.False(WebhookSignature.Verify(Secret, Body.Replace("succeeded", "failed"), header, Now, Tolerance));
    }

    [Fact]
    public void WrongSecretFails()
    {
        var header = WebhookSignature.Create("other", Body, Now);
        Assert.False(WebhookSignature.Verify(Secret, Body, header, Now, Tolerance));
    }

    [Fact]
    public void ReplayedOldSignatureFails()
    {
        var header = WebhookSignature.Create(Secret, Body, Now);
        Assert.False(WebhookSignature.Verify(Secret, Body, header, Now.AddMinutes(10), Tolerance));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("t=abc,v1=00")]
    public void MalformedHeadersFail(string? header) =>
        Assert.False(WebhookSignature.Verify(Secret, Body, header, Now, Tolerance));
}
