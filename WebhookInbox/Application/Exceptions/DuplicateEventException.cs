namespace WebhookInbox.Application.Exceptions;

public sealed class DuplicateEventException(string eventId)
    : ApplicationLayerException($"An event with EventId '{eventId}' is already registered.")
{
    public string EventId { get; } = eventId;
}
