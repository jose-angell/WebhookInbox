namespace WebhookInbox.Application.Exceptions;

public sealed class ConcurrencyConflictException(string eventId)
    : ApplicationLayerException($"The event with EventId '{eventId}' was modified concurrently.")
{
    public string EventId { get; } = eventId;
}
