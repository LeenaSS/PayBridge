using System.Net;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.ProcessingService.Resilience;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace PayBridge.UnitTests.Resilience;

/// <summary>Exercises the real Polly pipelines used by the processing service against stubbed transports.</summary>
public class ResiliencePoliciesTests
{
    private static ResilienceSettings FastSettings(int retries = 3) => new()
    {
        MaxRetryAttempts = retries,
        RetryBaseDelayMs = 1,
        AttemptTimeoutMs = 200,
        TotalTimeoutMs = 5_000,
        FailureRatio = 0.5,
        MinimumThroughput = 4,
        SamplingDurationSeconds = 30,
        BreakDurationSeconds = 30
    };

    private sealed class StubHandler(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            respond(Interlocked.Increment(ref Calls), ct);
    }

    private static HttpClient ProviderClient(StubHandler stub, ResilienceSettings settings)
    {
        var services = new ServiceCollection();
        services.AddHttpClient("provider", c => c.BaseAddress = new Uri("http://provider.test/"))
            .ConfigurePrimaryHttpMessageHandler(() => stub)
            .AddResilienceHandler(ResiliencePolicies.ProviderPipeline,
                (builder, _) => ResiliencePolicies.ConfigureProvider(builder, settings, NullLogger.Instance));
        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient("provider");
    }

    [Fact]
    public async Task ProviderTransient503sAreRetriedUntilSuccessAsync()
    {
        var stub = new StubHandler((call, _) => Task.FromResult(new HttpResponseMessage(
            call <= 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Accepted)));
        var client = ProviderClient(stub, FastSettings());

        var response = await client.PostAsync("api/charges", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(3, stub.Calls);
    }

    [Fact]
    public async Task ProviderClientErrorsAreNotRetriedAsync()
    {
        var stub = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.PaymentRequired)));
        var client = ProviderClient(stub, FastSettings());

        var response = await client.PostAsync("api/charges", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Equal(1, stub.Calls);
    }

    [Fact]
    public async Task ProviderSlowResponsesHitTheAttemptTimeoutAsync()
    {
        var stub = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var client = ProviderClient(stub, FastSettings(retries: 1));

        await Assert.ThrowsAsync<TimeoutRejectedException>(() => client.PostAsync("api/charges", new StringContent("{}")));
        Assert.Equal(2, stub.Calls); // first attempt + one retry, each cut at 200 ms
    }

    [Fact]
    public async Task ProviderCircuitOpensAfterRepeatedFailuresAndFailsFastAsync()
    {
        var stub = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var client = ProviderClient(stub, FastSettings(retries: 3));

        // First logical call: 4 failing attempts reach MinimumThroughput and open the breaker.
        try { await client.PostAsync("api/charges", new StringContent("{}")); }
        catch (BrokenCircuitException) { }
        var callsWhenOpened = stub.Calls;

        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.PostAsync("api/charges", new StringContent("{}")));
        Assert.Equal(callsWhenOpened, stub.Calls); // no request reached the provider while open
        Assert.Equal(PayBridge.BuildingBlocks.Observability.CircuitState.Open, CircuitBreakerStateRegistry.Get(ResiliencePolicies.ProviderPipeline));
    }

    [Fact]
    public async Task FraudUnavailableIsRetriedThenSucceedsAsync()
    {
        var pipeline = new ResiliencePipelineBuilder();
        ResiliencePolicies.ConfigureFraud(pipeline, FastSettings(), NullLogger.Instance);
        var attempts = 0;

        var result = await pipeline.Build().ExecuteAsync(_ =>
        {
            if (++attempts < 3) throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            return ValueTask.FromResult("approved");
        });

        Assert.Equal("approved", result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task FraudInvalidArgumentIsNotRetriedAsync()
    {
        var pipeline = new ResiliencePipelineBuilder();
        ResiliencePolicies.ConfigureFraud(pipeline, FastSettings(), NullLogger.Instance);
        var attempts = 0;

        await Assert.ThrowsAsync<RpcException>(async () => await pipeline.Build().ExecuteAsync<string>(_ =>
        {
            attempts++;
            throw new RpcException(new Status(StatusCode.InvalidArgument, "bad"));
        }));
        Assert.Equal(1, attempts);
    }

    [Theory]
    [InlineData(StatusCode.Unavailable, true)]
    [InlineData(StatusCode.DeadlineExceeded, true)]
    [InlineData(StatusCode.ResourceExhausted, true)]
    [InlineData(StatusCode.InvalidArgument, false)]
    [InlineData(StatusCode.PermissionDenied, false)]
    public void GrpcTransientClassification(StatusCode code, bool transient) =>
        Assert.Equal(transient, ResiliencePolicies.IsTransient(new RpcException(new Status(code, ""))));
}
