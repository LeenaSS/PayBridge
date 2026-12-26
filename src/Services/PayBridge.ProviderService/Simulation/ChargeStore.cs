using System.Collections.Concurrent;

namespace PayBridge.ProviderService.Simulation;

public sealed record Charge(
    string ProviderReference,
    string IdempotencyKey,
    string MerchantReference,
    decimal Amount,
    string Currency,
    string Status,
    string? FailureReason,
    DateTimeOffset CreatedAt);

/// <summary>In-memory charge ledger of the mock provider, keyed by idempotency key.</summary>
public sealed class ChargeStore
{
    private readonly ConcurrentDictionary<string, Charge> _byKey = new();
    private readonly ConcurrentDictionary<string, Charge> _byReference = new();
    private readonly ConcurrentDictionary<string, int> _attempts = new();

    public bool TryGetByKey(string key, out Charge charge) => _byKey.TryGetValue(key, out charge!);
    public bool TryGetByReference(string reference, out Charge charge) => _byReference.TryGetValue(reference, out charge!);

    /// <summary>Returns the stored charge (existing one wins on races) and whether it was newly created.</summary>
    public (Charge Charge, bool IsCreated) GetOrAdd(Charge charge)
    {
        var stored = _byKey.GetOrAdd(charge.IdempotencyKey, charge);
        if (ReferenceEquals(stored, charge)) _byReference[charge.ProviderReference] = charge;
        return (stored, ReferenceEquals(stored, charge));
    }

    public int IncrementAttempts(string key) => _attempts.AddOrUpdate(key, 1, (_, n) => n + 1);
}
