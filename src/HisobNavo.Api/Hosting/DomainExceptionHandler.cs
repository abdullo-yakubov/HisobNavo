using HisobNavo.Domain.Common;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Api.Hosting;

/// <summary>Maps domain/business errors to RFC 9457 ProblemDetails with a stable machine-readable <c>code</c>.</summary>
public sealed class DomainExceptionHandler(IProblemDetailsService problems, ILogger<DomainExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        var (status, code, details) = exception switch
        {
            DomainException d => (StatusFor(d.Kind), d.Code, d.Details),
            DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, "concurrency_conflict", null),
            BadHttpRequestException b => (b.StatusCode, "bad_request", null),
            OperationCanceledException when context.RequestAborted.IsCancellationRequested => (499, "request_cancelled", null),
            _ => (0, string.Empty, (IReadOnlyDictionary<string, object?>?)null),
        };

        if (status == 0)
        {
            return false; // let the default handler produce a generic 500 without leaking internals
        }

        if (status >= 500 || exception is DbUpdateConcurrencyException)
        {
            logger.LogWarning(exception, "Request failed with {Code}", code);
        }

        var problem = new ProblemDetails
        {
            Status = status,
            Title = code,
            Type = $"https://hisobnavo.tj/errors/{code}",
        };
        problem.Extensions["code"] = code;
        if (details is { Count: > 0 })
        {
            problem.Extensions["details"] = details;
        }

        context.Response.StatusCode = status;
        return await problems.TryWriteAsync(new ProblemDetailsContext { HttpContext = context, ProblemDetails = problem, Exception = exception });
    }

    public static int StatusFor(DomainErrorKind kind) => kind switch
    {
        DomainErrorKind.Validation => StatusCodes.Status400BadRequest,
        DomainErrorKind.NotFound => StatusCodes.Status404NotFound,
        DomainErrorKind.Conflict => StatusCodes.Status409Conflict,
        DomainErrorKind.NeedsConfirmation => StatusCodes.Status422UnprocessableEntity,
        DomainErrorKind.Forbidden => StatusCodes.Status403Forbidden,
        DomainErrorKind.PlanLimit => StatusCodes.Status402PaymentRequired,
        DomainErrorKind.TooManyRequests => StatusCodes.Status429TooManyRequests,
        DomainErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
        _ => StatusCodes.Status400BadRequest,
    };
}
