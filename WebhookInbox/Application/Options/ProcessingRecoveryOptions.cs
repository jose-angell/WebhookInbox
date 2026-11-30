namespace WebhookInbox.Application.Options;

public sealed class ProcessingRecoveryOptions
{
    public const string SectionName = "Inbox:Recovery";

    public TimeSpan ProcessingTimeout { get; set; } = TimeSpan.FromMinutes(5);
}
