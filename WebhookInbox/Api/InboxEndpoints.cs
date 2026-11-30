using System.Text;
using WebhookInbox.Application.Services;
using WebhookInbox.Domain.Enums;

namespace WebhookInbox.Api;

public static class InboxEndpoints
{
    public const string EventIdHeader = "X-Event-Id";
    public const string EventTypeHeader = "X-Event-Type";

    // Keep in sync with InboxEventConfiguration (Infrastructure/Configurations).
    public const int MaxSourceLength = 100;
    public const int MaxEventIdLength = 200;
    public const int MaxEventTypeLength = 200;

    public static IEndpointRouteBuilder MapInboxEndpoints(this IEndpointRouteBuilder app)
    {
        var webhooks = app.MapGroup("/webhooks");

        webhooks.MapPost("/{source}", async (
            string source,
            HttpRequest request,
            InboxEventService service,
            CancellationToken ct) =>
        {
            var eventId = request.Headers[EventIdHeader].ToString();
            var eventType = request.Headers[EventTypeHeader].ToString();

            if (string.IsNullOrWhiteSpace(eventId))
                return ValidationProblem($"Header '{EventIdHeader}' is required.");
            if (string.IsNullOrWhiteSpace(eventType))
                return ValidationProblem($"Header '{EventTypeHeader}' is required.");
            if (source.Length > MaxSourceLength)
                return ValidationProblem($"'source' must be at most {MaxSourceLength} characters.");
            if (eventId.Length > MaxEventIdLength)
                return ValidationProblem($"Header '{EventIdHeader}' must be at most {MaxEventIdLength} characters.");
            if (eventType.Length > MaxEventTypeLength)
                return ValidationProblem($"Header '{EventTypeHeader}' must be at most {MaxEventTypeLength} characters.");

            // Raw body, stored exactly as received.
            using var reader = new StreamReader(request.Body, Encoding.UTF8);
            var payload = await reader.ReadToEndAsync(ct);

            var result = await service.RegisterAsync(eventId, source, eventType, payload, ct);

            // Idempotent: senders retry, so a known EventId answers 200 with the existing event.
            return result.Created
                ? Results.Accepted($"/inbox/events/{Uri.EscapeDataString(eventId)}", result.Event)
                : TypedResults.Ok(result.Event);
        });

        var events = app.MapGroup("/inbox/events");

        events.MapGet("/", async (
            string? status,
            InboxEventService service,
            CancellationToken ct,
            int page = 1,
            int pageSize = 20) =>
        {
            EventStatus? parsedStatus = null;
            if (status is not null)
            {
                // Reject numeric values (Enum.TryParse accepts "0") and undefined names.
                if (!Enum.TryParse<EventStatus>(status, ignoreCase: true, out var value)
                    || !Enum.IsDefined(value)
                    || int.TryParse(status, out _))
                {
                    return Results.Problem(
                        title: "Invalid status",
                        detail: $"'{status}' is not a valid status. Valid values: {string.Join(", ", Enum.GetNames<EventStatus>())}.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                parsedStatus = value;
            }

            return TypedResults.Ok(await service.ListAsync(parsedStatus, page, pageSize, ct));
        });

        // A processor failure is a result (200 with status Failed), not an error.
        events.MapPost("/{eventId}/process", async (string eventId, InboxEventService service, CancellationToken ct) =>
            TypedResults.Ok(await service.ProcessAsync(eventId, ct)));

        // Moves an event stuck in Processing past the configured timeout to Failed so it can be retried.
        events.MapPost("/{eventId}/recover", async (string eventId, InboxEventService service, CancellationToken ct) =>
            TypedResults.Ok(await service.RecoverAsync(eventId, ct)));

        events.MapGet("/{eventId}", async (string eventId, InboxEventService service, CancellationToken ct) =>
            TypedResults.Ok(await service.GetByEventIdAsync(eventId, ct)));

        return app;
    }

    private static IResult ValidationProblem(string detail) =>
        Results.Problem(
            title: "Invalid request",
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest);
}
