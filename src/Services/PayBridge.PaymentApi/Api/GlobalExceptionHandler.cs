using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PayBridge.Domain.Common;
using PayBridge.PaymentApi.Application.Common;

namespace PayBridge.PaymentApi.Api;

/// <summary>Maps application/domain exceptions to RFC 7807 problem details that carry the trace id.</summary>
public sealed class GlobalExceptionHandler(IProblemDetailsService problemDetails, ILogger<GlobalExceptionHandler> logger)
    : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        var (status, title) = exception switch
        {
            RequestValidationException => (StatusCodes.Status400BadRequest, "Validation failed"),
            NotFoundException => (StatusCodes.Status404NotFound, "Not found"),
            ConflictException => (StatusCodes.Status409Conflict, "Conflict"),
            InvalidPaymentTransitionException => (StatusCodes.Status409Conflict, "Invalid payment state transition"),
            DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, "Concurrent modification, retry the request"),
            DomainException => (StatusCodes.Status409Conflict, "Business rule violated"),
            IdempotencyKeyReuseException => (StatusCodes.Status422UnprocessableEntity, "Idempotency key reused"),
            _ => (StatusCodes.Status500InternalServerError, "Unexpected error")
        };

        if (status >= 500) logger.LogError(exception, "Unhandled exception");
        else logger.LogInformation("Request rejected with {StatusCode}: {Reason}", status, exception.Message);

        var problem = exception is RequestValidationException validation
            ? new ValidationProblemDetails(validation.Errors) { Title = title }
            : new ProblemDetails { Title = title };
        problem.Status = status;
        problem.Detail = status >= 500 ? "An unexpected error occurred." : exception.Message;
        problem.Extensions["traceId"] = Activity.Current?.TraceId.ToHexString() ?? context.TraceIdentifier;

        context.Response.StatusCode = status;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = problem,
            Exception = exception
        });
    }
}
