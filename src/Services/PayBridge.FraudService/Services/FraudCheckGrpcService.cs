using System.Diagnostics;
using System.Globalization;
using Grpc.Core;
using Microsoft.Extensions.Options;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.Fraud.Grpc;
using PayBridge.FraudService.Rules;

namespace PayBridge.FraudService.Services;

public sealed class FraudCheckGrpcService(
    FraudRulesEngine engine,
    IOptions<FraudOptions> options,
    ILogger<FraudCheckGrpcService> logger) : FraudCheck.FraudCheckBase
{
    public override async Task<FraudCheckReply> CheckPayment(FraudCheckRequest request, ServerCallContext context)
    {
        var activity = Activity.Current;
        activity?.SetTag("payment.id", request.PaymentId);
        activity?.SetTag("merchant.id", request.MerchantId);

        using var scope = logger.BeginScope(new Dictionary<string, object> { ["PaymentId"] = request.PaymentId });
        var fraudOptions = options.Value;

        // Simulated scoring latency.
        await Task.Delay(Random.Shared.Next(fraudOptions.MinLatencyMs, Math.Max(fraudOptions.MinLatencyMs + 1, fraudOptions.MaxLatencyMs)), context.CancellationToken);

        if (request.PaymentMethodToken.Equals("tok_fraud_unavailable", StringComparison.OrdinalIgnoreCase)
            || Random.Shared.NextDouble() < fraudOptions.FailureRate)
        {
            logger.LogWarning("Simulated fraud engine outage for payment {PaymentId}", request.PaymentId);
            throw new RpcException(new Status(StatusCode.Unavailable, "Fraud engine temporarily unavailable"));
        }

        if (!decimal.TryParse(request.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "amount must be a positive decimal string"));

        var result = engine.Evaluate(new FraudInput(request.PaymentId, request.MerchantId, amount, request.Currency,
            request.CustomerReference, request.PaymentMethodToken));

        var decision = result.Decision switch
        {
            Decision.Approve => FraudDecision.Approve,
            Decision.Review => FraudDecision.Review,
            _ => FraudDecision.Reject
        };

        activity?.SetTag("fraud.decision", result.Decision.ToString());
        activity?.SetTag("fraud.risk_score", result.RiskScore);
        PayBridgeTelemetry.FraudDecisions.Add(1, new TagList { { "decision", result.Decision.ToString() } });
        logger.LogInformation("Fraud decision {Decision} (score {RiskScore}) for payment {PaymentId}: {Reasons}",
            result.Decision, result.RiskScore, request.PaymentId, string.Join(",", result.Reasons));

        var reply = new FraudCheckReply
        {
            PaymentId = request.PaymentId,
            Decision = decision,
            RiskScore = result.RiskScore,
            ModelVersion = FraudRulesEngine.ModelVersion
        };
        reply.Reasons.AddRange(result.Reasons);
        return reply;
    }
}
