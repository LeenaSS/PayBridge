using PayBridge.Infrastructure.Messaging;

namespace PayBridge.UnitTests.Resilience;

public class RetryBackoffTests
{
    [Theory]
    [InlineData(1, 1000)]
    [InlineData(2, 2000)]
    [InlineData(3, 4000)]
    [InlineData(5, 16000)]
    [InlineData(10, 60000)] // capped
    [InlineData(0, 1000)]   // defensive lower bound
    public void DelayGrowsExponentiallyAndIsCapped(int attempt, int expectedMs) =>
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs),
            RetryBackoff.Compute(attempt, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60)));

    [Theory]
    [InlineData(0, 5, false)]
    [InlineData(4, 5, false)]
    [InlineData(5, 5, true)]
    [InlineData(6, 5, true)]
    public void DeadLetterAfterMaxRetries(int retries, int max, bool expected) =>
        Assert.Equal(expected, RetryBackoff.ShouldDeadLetter(retries, max));
}
