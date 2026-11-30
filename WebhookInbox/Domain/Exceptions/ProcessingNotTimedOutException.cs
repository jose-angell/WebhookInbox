namespace WebhookInbox.Domain.Exceptions;

public sealed class ProcessingNotTimedOutException(DateTimeOffset processingStartedAt, TimeSpan timeout)
    : DomainException($"Event has been processing since '{processingStartedAt:O}' and has not exceeded the timeout of '{timeout}'.");
