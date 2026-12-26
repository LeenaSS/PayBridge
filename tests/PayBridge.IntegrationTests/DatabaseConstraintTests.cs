using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayBridge.Domain.Payments;
using PayBridge.Infrastructure.Persistence;
using PayBridge.IntegrationTests.Infrastructure;

namespace PayBridge.IntegrationTests;

/// <summary>The database enforces the invariants even if application code is bypassed.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class DatabaseConstraintTests(InfrastructureFixture infra)
{
    private static Payment NewPayment(string key) =>
        Payment.Create("merchant_demo", 10m, "USD", "cust_db", "tok_visa", key, "fp", null, DateTimeOffset.UtcNow);

    [Fact]
    public async Task DuplicateIdempotencyKeyPerMerchantIsRejectedByUniqueIndexAsync()
    {
        var key = $"db-{Guid.NewGuid():N}";
        await using (var db = infra.CreateDbContext())
        {
            db.Payments.Add(NewPayment(key));
            await db.SaveChangesAsync();
        }

        await using var second = infra.CreateDbContext();
        second.Payments.Add(NewPayment(key));
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
        Assert.True(ex.IsUniqueViolation("ix_payments_merchant_id_idempotency_key"));
    }

    [Fact]
    public async Task NonPositiveAmountIsRejectedByCheckConstraintAsync()
    {
        await using var db = infra.CreateDbContext();
        var ex = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("""
            INSERT INTO payments (id, merchant_id, amount, currency, customer_reference, payment_method_token,
                                  idempotency_key, request_fingerprint, status, created_at, updated_at)
            VALUES (gen_random_uuid(), 'merchant_demo', 0, 'USD', 'c', 'tok_visa', 'k-zero-amount', 'fp', 'Pending', now(), now())
            """));
        Assert.Equal(PostgresErrorCodes.CheckViolation, ex.SqlState);
    }

    [Fact]
    public async Task PaymentForUnknownMerchantIsRejectedByForeignKeyAsync()
    {
        await using var db = infra.CreateDbContext();
        db.Payments.Add(Payment.Create("merchant_missing", 10m, "USD", "c", "tok_visa", $"fk-{Guid.NewGuid():N}", "fp", null, DateTimeOffset.UtcNow));
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, ((PostgresException)ex.InnerException!).SqlState);
    }

    [Fact]
    public async Task ConcurrentUpdatesAreDetectedWithOptimisticConcurrencyAsync()
    {
        var payment = NewPayment($"cc-{Guid.NewGuid():N}");
        await using (var db = infra.CreateDbContext())
        {
            db.Payments.Add(payment);
            await db.SaveChangesAsync();
        }

        await using var a = infra.CreateDbContext();
        await using var b = infra.CreateDbContext();
        var pa = await a.Payments.SingleAsync(p => p.Id == payment.Id);
        var pb = await b.Payments.SingleAsync(p => p.Id == payment.Id);

        pa.TransitionTo(PaymentStatus.Processing, "a", "test", null, DateTimeOffset.UtcNow);
        await a.SaveChangesAsync();
        pb.TransitionTo(PaymentStatus.Cancelled, "b", "test", null, DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => b.SaveChangesAsync());
    }
}
