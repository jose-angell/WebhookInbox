using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using WebhookInbox.Application.Exceptions;
using WebhookInbox.Domain.Exceptions;

namespace WebhookInbox.Api;

public sealed class GlobalExceptionHandler(
    IProblemDetailsService problemDetails,
    IHostEnvironment environment,
    ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var (status, title) = exception switch
        {
            EventNotFoundException => (StatusCodes.Status404NotFound, "Event not found"),
            InvalidEventTransitionException => (StatusCodes.Status409Conflict, "Invalid event transition"),
            ProcessingNotTimedOutException => (StatusCodes.Status409Conflict, "Processing not timed out"),
            ConcurrencyConflictException => (StatusCodes.Status409Conflict, "Concurrency conflict"),
            DuplicateEventException => (StatusCodes.Status409Conflict, "Duplicate event"),
            ArgumentException => (StatusCodes.Status400BadRequest, "Invalid request"),
            _ => (StatusCodes.Status500InternalServerError, "An unexpected error occurred")
        };

        string? detail;
        if (status == StatusCodes.Status500InternalServerError)
        {
            logger.LogError(exception, "Unhandled exception while processing {Method} {Path}",
                httpContext.Request.Method, httpContext.Request.Path);
            detail = environment.IsDevelopment() ? exception.Message : null;
        }
        else
        {
            logger.LogWarning("{ExceptionType} while processing {Method} {Path}: {Message}",
                exception.GetType().Name, httpContext.Request.Method, httpContext.Request.Path, exception.Message);
            detail = exception.Message;
        }

        httpContext.Response.StatusCode = status;

        await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = new ProblemDetails
            {
                Status = status,
                Title = title,
                Detail = detail
            }
        });

        return true;
    }
}
