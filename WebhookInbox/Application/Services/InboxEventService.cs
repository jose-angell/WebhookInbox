using Microsoft.Extensions.Options;
using WebhookInbox.Application.Abstractions;
using WebhookInbox.Application.Dtos;
using WebhookInbox.Application.Exceptions;
using WebhookInbox.Application.Options;
using WebhookInbox.Domain.Entities;
using WebhookInbox.Domain.Enums;

namespace WebhookInbox.Application.Services;

public sealed class InboxEventService(
    IInboxEventRepository repository,
    IInboxEventProcessor processor,
    TimeProvider timeProvider,
    IOptions<ProcessingRecoveryOptions> recoveryOptions)
{
    private const int MaxPageSize = 100;

    public async Task<RegisterResult> RegisterAsync(string eventId, string source, string eventType,
                                                    string payload, CancellationToken ct)
    {
        var inboxEvent = InboxEvent.Receive(eventId, source, eventType, payload, timeProvider.GetUtcNow());

        if (await repository.ExistsAsync(eventId, ct))
            return new RegisterResult(await LoadExistingAsync(eventId, ct), Created: false);

        try
        {
            await repository.AddAsync(inboxEvent, ct);
        }
        catch (DuplicateEventException)
        {
            // Lost a race with a concurrent request for the same EventId: the row is already committed.
            return new RegisterResult(await LoadExistingAsync(eventId, ct), Created: false);
        }

        return new RegisterResult(InboxEventDto.From(inboxEvent), Created: true);
    }

    private async Task<InboxEventDto> LoadExistingAsync(string eventId, CancellationToken ct)
    {
        var existing = await repository.GetByEventIdAsync(eventId, ct)
                       ?? throw new EventNotFoundException(eventId);
        return InboxEventDto.From(existing);
    }

    public async Task<InboxEventDto> ProcessAsync(string eventId, CancellationToken ct)
    {
        var inboxEvent = await repository.GetByEventIdAsync(eventId, ct)
                         ?? throw new EventNotFoundException(eventId);

        inboxEvent.StartProcessing(timeProvider.GetUtcNow());
        await repository.UpdateAsync(inboxEvent, ct);

        try
        {
            await processor.ProcessAsync(InboxEventDto.From(inboxEvent), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // MarkFailed rejects empty messages, so fall back to the exception type name.
            inboxEvent.MarkFailed(string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message);
            await repository.UpdateAsync(inboxEvent, ct);
            return InboxEventDto.From(inboxEvent);
        }

        inboxEvent.MarkProcessed(timeProvider.GetUtcNow());
        await repository.UpdateAsync(inboxEvent, ct);
        return InboxEventDto.From(inboxEvent);
    }

    public async Task<InboxEventDto> RecoverAsync(string eventId, CancellationToken ct)
    {
        var inboxEvent = await repository.GetByEventIdAsync(eventId, ct)
                         ?? throw new EventNotFoundException(eventId);

        inboxEvent.MarkTimedOut(timeProvider.GetUtcNow(), recoveryOptions.Value.ProcessingTimeout);
        await repository.UpdateAsync(inboxEvent, ct);
        return InboxEventDto.From(inboxEvent);
    }

    public async Task<InboxEventDto> GetByEventIdAsync(string eventId, CancellationToken ct)
    {
        var inboxEvent = await repository.GetByEventIdAsync(eventId, ct)
                         ?? throw new EventNotFoundException(eventId);
        return InboxEventDto.From(inboxEvent);
    }

    public async Task<PagedResult<InboxEventDto>> ListAsync(EventStatus? status, int page, int pageSize,
                                                            CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, MaxPageSize);

        var skip = (page - 1) * pageSize;
        var (items, total) = await repository.ListAsync(status, skip, pageSize, ct);

        return new PagedResult<InboxEventDto>(items.Select(InboxEventDto.From).ToList(), page, pageSize, total);
    }
}
