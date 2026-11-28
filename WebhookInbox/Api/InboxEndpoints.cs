using WebhookInbox.Application.Services;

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

        events.MapGet("/{eventId}", async (string eventId, InboxEventService service, CancellationToken ct) =>
            TypedResults.Ok(await service.GetByEventIdAsync(eventId, ct)));

        return app;
    }
}
