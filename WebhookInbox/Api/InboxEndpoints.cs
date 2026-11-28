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

        events.MapGet("/{eventId}", async (string eventId, InboxEventService service, CancellationToken ct) =>
            TypedResults.Ok(await service.GetByEventIdAsync(eventId, ct)));

        return app;
    }
}
