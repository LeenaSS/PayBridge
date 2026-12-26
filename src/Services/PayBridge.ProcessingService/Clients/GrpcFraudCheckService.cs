using System.Globalization;
using PayBridge.Fraud.Grpc;
using PayBridge.ProcessingService.Resilience;
using Polly.Registry;

namespace PayBridge.ProcessingService.Clients;

public sealed record FraudCheckInput(Guid PaymentId, string MerchantId, decimal Amount, string Currency,
    string CustomerReference, string PaymentMethodToken);

public sealed record FraudAssessment(bool IsApproved, bool IsReviewRequired, int RiskScore, IReadOnlyList<string> Reasons);

public interface IFraudCheckService
{
    Task<FraudAssessment> AssessFraudRiskAsync(FraudCheckInput input, CancellationToken ct);
}

/// <summary>gRPC client for the Fraud Detection Service wrapped in the "fraud-service" resilience pipeline.</summary>
public sealed class GrpcFraudCheckService(
    FraudCheck.FraudCheckClient client,
    ResiliencePipelineProvider<string> pipelines,
    ResilienceSettings settings) : IFraudCheckService
{
    public async Task<FraudAssessment> AssessFraudRiskAsync(FraudCheckInput input, CancellationToken ct)
    {
        var pipeline = pipelines.GetPipeline(ResiliencePolicies.FraudPipeline);
        var request = new FraudCheckRequest
        {
            PaymentId = input.PaymentId.ToString(),
            MerchantId = input.MerchantId,
            Amount = input.Amount.ToString(CultureInfo.InvariantCulture),
            Currency = input.Currency,
            CustomerReference = input.CustomerReference,
            PaymentMethodToken = input.PaymentMethodToken
        };

        var reply = await pipeline.ExecuteAsync(async token =>
            await client.CheckPaymentAsync(request,
                deadline: DateTime.UtcNow.AddMilliseconds(settings.AttemptTimeoutMs),
                cancellationToken: token), ct);

        return new FraudAssessment(
            IsApproved: reply.Decision is FraudDecision.Approve or FraudDecision.Review,
            IsReviewRequired: reply.Decision == FraudDecision.Review,
            RiskScore: reply.RiskScore,
            Reasons: reply.Reasons.ToList());
    }
}
