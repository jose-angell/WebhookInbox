namespace WebhookInbox.Application.Dtos;

public sealed record RegisterResult(InboxEventDto Event, bool Created);
