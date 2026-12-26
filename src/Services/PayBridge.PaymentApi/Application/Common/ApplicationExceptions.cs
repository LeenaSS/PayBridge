namespace PayBridge.PaymentApi.Application.Common;

public sealed class NotFoundException(string resource, object id) : Exception($"{resource} '{id}' was not found.");

public sealed class ConflictException(string message) : Exception(message);

/// <summary>The same Idempotency-Key was reused with a different request body (HTTP 422).</summary>
public sealed class IdempotencyKeyReuseException()
    : Exception("This Idempotency-Key was already used with a different request payload.");

public sealed class RequestValidationException(IDictionary<string, string[]> errors)
    : Exception("One or more validation errors occurred.")
{
    public IDictionary<string, string[]> Errors { get; } = errors;

    public RequestValidationException(string field, string error) : this(new Dictionary<string, string[]> { [field] = [error] }) { }
}
