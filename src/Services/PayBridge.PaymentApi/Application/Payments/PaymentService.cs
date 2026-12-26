using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.Domain.Common;
using PayBridge.Domain.Payments;
using PayBridge.Infrastructure.Caching;
using PayBridge.Infrastructure.Payments;
using PayBridge.Infrastructure.Persistence;
using PayBridge.PaymentApi.Application.Common;

namespace PayBridge.PaymentApi.Application.Payments;

public interface IPaymentService
{
    Task<CreatePaymentResult> CreatePaymentAsync(CreatePaymentRequest request, string? idempotencyKey, CancellationToken ct);
    Task<PaymentResponse> GetPaymentByIdAsync(Guid id, CancellationToken ct);
    Task<PagedResult<PaymentResponse>> GetPaymentsAsync(PaymentQuery query, CancellationToken ct);
    Task<PaymentResponse> CancelPaymentAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<PaymentHistoryResponse>> GetPaymentHistoryAsync(Guid id, CancellationToken ct);
}

public sealed class PaymentService(
    PayBridgeDbContext db,
    IPaymentLifecycle lifecycle,
    IIdempotencyStore idempotency,
    IMerchantConfigurationProvider merchants,
    TimeProvider clock,
    ILogger<PaymentService> logger) : IPaymentService
{
    public const string Source = "payment-api";
    private static readonly TimeSpan LockTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ResultTtl = TimeSpan.FromHours(24);

    public async Task<CreatePaymentResult> CreatePaymentAsync(CreatePaymentRequest request, string? idempotencyKey, CancellationToken ct)
    {
        var activity = Activity.Current;
        activity?.SetTag("merchant.id", request.MerchantId);

        var keyError = CreatePaymentValidator.ValidateIdempotencyKey(idempotencyKey);
        if (keyError is not null)
        {
            CountRequest("rejected");
            throw new RequestValidationException("Idempotency-Key", keyError);
        }

        var key = idempotencyKey!;
        var scope = request.MerchantId;
        var fingerprint = RequestFingerprint.Compute(request);

        // 1) Redis fast path: completed requests are replayed without touching PostgreSQL.
        var cached = await idempotency.GetIdempotencyRecordAsync(scope, key, ct);
        if (cached is not null)
            return await ReplayFromCacheAsync(cached, fingerprint, ct);

        // 2) Short Redis lock so two concurrent identical requests do not both do the work.
        if (!await idempotency.TryBeginRequestAsync(scope, key, fingerprint, LockTtl, ct))
        {
            cached = await idempotency.GetIdempotencyRecordAsync(scope, key, ct);
            if (cached is { State: IdempotencyState.Completed })
                return await ReplayFromCacheAsync(cached, fingerprint, ct);
            CountRequest("conflict");
            throw new ConflictException("A request with this Idempotency-Key is already in progress. Retry shortly.");
        }

        var completed = false;
        try
        {
            // 3) The database is the source of truth (the Redis entry may have expired).
            var existing = await FindPaymentByIdempotencyKeyAsync(scope, key, ct);
            if (existing is not null)
            {
                var replay = Replay(existing, fingerprint);
                await idempotency.CompleteRequestAsync(scope, key, fingerprint, existing.Id, ResultTtl, ct);
                completed = true;
                return replay;
            }

            // 4) Business validation against merchant configuration (cached in Redis).
            var merchant = await merchants.GetMerchantConfigurationAsync(request.MerchantId, ct);
            var errors = CreatePaymentValidator.Validate(request, merchant);
            if (errors.Count > 0)
            {
                CountRequest("rejected");
                throw new RequestValidationException(errors);
            }

            // 5) Payment + audit entry + PaymentInitiated outbox event in ONE transaction.
            var payment = Payment.Create(request.MerchantId, request.Amount, request.Currency, request.CustomerReference,
                request.PaymentMethodToken, key, fingerprint, activity?.Id, clock.GetUtcNow());
            lifecycle.InitiatePayment(payment, Source);

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                // Lost a race against a concurrent request with the same key (e.g. Redis was down).
                db.ChangeTracker.Clear();
                existing = await FindPaymentByIdempotencyKeyAsync(scope, key, ct)
                           ?? throw new ConflictException("Concurrent duplicate payment detected.");
                var replay = Replay(existing, fingerprint);
                await idempotency.CompleteRequestAsync(scope, key, fingerprint, existing.Id, ResultTtl, ct);
                completed = true;
                return replay;
            }

            await idempotency.CompleteRequestAsync(scope, key, fingerprint, payment.Id, ResultTtl, ct);
            completed = true;

            activity?.SetTag("payment.id", payment.Id.ToString());
            CountRequest("created");
            using (logger.BeginScope(new Dictionary<string, object> { ["PaymentId"] = payment.Id }))
            {
                logger.LogInformation("Payment {PaymentId} created for merchant {MerchantId}: {Amount} {Currency}",
                    payment.Id, payment.MerchantId, payment.Amount, payment.Currency);
            }

            return new CreatePaymentResult { Payment = PaymentMapper.ToResponse(payment), IsReplayed = false };
        }
        finally
        {
            if (!completed) await idempotency.ReleaseRequestAsync(scope, key, CancellationToken.None);
        }
    }

    public async Task<PaymentResponse> GetPaymentByIdAsync(Guid id, CancellationToken ct)
    {
        Activity.Current?.SetTag("payment.id", id.ToString());
        var payment = await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct)
                      ?? throw new NotFoundException("Payment", id);
        return PaymentMapper.ToResponse(payment);
    }

    public async Task<PagedResult<PaymentResponse>> GetPaymentsAsync(PaymentQuery paymentQuery, CancellationToken ct)
    {
        var query = db.Payments.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(paymentQuery.MerchantId)) query = query.Where(p => p.MerchantId == paymentQuery.MerchantId);
        if (paymentQuery.Status is not null) query = query.Where(p => p.Status == paymentQuery.Status);
        if (!string.IsNullOrWhiteSpace(paymentQuery.CustomerReference)) query = query.Where(p => p.CustomerReference == paymentQuery.CustomerReference);
        if (paymentQuery.From is not null) query = query.Where(p => p.CreatedAt >= paymentQuery.From);
        if (paymentQuery.To is not null) query = query.Where(p => p.CreatedAt < paymentQuery.To);
        if (paymentQuery.MinAmount is not null) query = query.Where(p => p.Amount >= paymentQuery.MinAmount);
        if (paymentQuery.MaxAmount is not null) query = query.Where(p => p.Amount <= paymentQuery.MaxAmount);

        var descending = !string.Equals(paymentQuery.SortDirection, "asc", StringComparison.OrdinalIgnoreCase);
        query = (paymentQuery.SortBy?.ToLowerInvariant()) switch
        {
            "amount" => descending ? query.OrderByDescending(p => p.Amount).ThenByDescending(p => p.Id) : query.OrderBy(p => p.Amount).ThenBy(p => p.Id),
            "updatedat" => descending ? query.OrderByDescending(p => p.UpdatedAt).ThenByDescending(p => p.Id) : query.OrderBy(p => p.UpdatedAt).ThenBy(p => p.Id),
            "createdat" or null or "" => descending ? query.OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id) : query.OrderBy(p => p.CreatedAt).ThenBy(p => p.Id),
            _ => throw new RequestValidationException("sortBy", "sortBy must be one of createdAt, amount, updatedAt.")
        };

        var page = Math.Max(1, paymentQuery.Page);
        var pageSize = Math.Clamp(paymentQuery.PageSize, 1, 100);
        var total = await query.LongCountAsync(ct);
        var items = await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return PagedResults.Create<PaymentResponse>(items.Select(PaymentMapper.ToResponse).ToList(), page, pageSize, total);
    }

    public async Task<PaymentResponse> CancelPaymentAsync(Guid id, CancellationToken ct)
    {
        var payment = await LoadPaymentAsync(id, ct);
        lifecycle.TransitionPayment(payment, PaymentStatus.Cancelled, "Cancelled by merchant", Source);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Payment {PaymentId} cancelled", id);
        return PaymentMapper.ToResponse(payment);
    }

    public async Task<IReadOnlyList<PaymentHistoryResponse>> GetPaymentHistoryAsync(Guid id, CancellationToken ct)
    {
        if (!await db.Payments.AnyAsync(p => p.Id == id, ct)) throw new NotFoundException("Payment", id);
        var history = await db.PaymentHistory.AsNoTracking()
            .Where(h => h.PaymentId == id)
            .OrderBy(h => h.OccurredAt).ThenBy(h => h.Id)
            .ToListAsync(ct);
        return history.Select(PaymentMapper.ToResponse).ToList();
    }

    private async Task<Payment> LoadPaymentAsync(Guid id, CancellationToken ct)
    {
        Activity.Current?.SetTag("payment.id", id.ToString());
        return await db.Payments.FirstOrDefaultAsync(p => p.Id == id, ct) ?? throw new NotFoundException("Payment", id);
    }

    private Task<Payment?> FindPaymentByIdempotencyKeyAsync(string merchantId, string key, CancellationToken ct) =>
        db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.MerchantId == merchantId && p.IdempotencyKey == key, ct);

    private async Task<CreatePaymentResult> ReplayFromCacheAsync(IdempotencyRecord cached, string fingerprint, CancellationToken ct)
    {
        if (cached.Fingerprint != fingerprint)
        {
            CountRequest("idempotency_mismatch");
            throw new IdempotencyKeyReuseException();
        }

        if (cached.State == IdempotencyState.InProgress || cached.ResourceId is null)
        {
            CountRequest("conflict");
            throw new ConflictException("A request with this Idempotency-Key is already in progress. Retry shortly.");
        }

        var payment = await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == cached.ResourceId, ct)
                      ?? throw new NotFoundException("Payment", cached.ResourceId);
        return Replay(payment, fingerprint);
    }

    private CreatePaymentResult Replay(Payment existing, string fingerprint)
    {
        if (existing.RequestFingerprint != fingerprint)
        {
            CountRequest("idempotency_mismatch");
            throw new IdempotencyKeyReuseException();
        }

        CountRequest("replayed");
        PayBridgeTelemetry.IdempotentReplays.Add(1);
        Activity.Current?.SetTag("payment.id", existing.Id.ToString());
        Activity.Current?.SetTag("idempotency.replayed", true);
        logger.LogInformation("Idempotent replay for payment {PaymentId}", existing.Id);
        return new CreatePaymentResult { Payment = PaymentMapper.ToResponse(existing), IsReplayed = true };
    }

    private static void CountRequest(string outcome) =>
        PayBridgeTelemetry.PaymentRequests.Add(1, new TagList { { "outcome", outcome } });
}
