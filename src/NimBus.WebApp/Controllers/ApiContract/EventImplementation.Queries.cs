using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Cosmos;
using System.Net;

using NimBus.WebApp.Services.Operations;

namespace NimBus.WebApp.Controllers.ApiContract;

public partial class EventImplementation
{
    public async Task<ActionResult<Message>> GetEventIdsAsync(string eventId, string messageId)
    {
        // Cross-endpoint message lookup (no endpoint scope on the route) —
        // the read floor is a site role.
        if (!await authorizationService.HasRoleAsync(AccessRole.Reader))
            return new ForbidResult();

        try
        {
            var messageEntity = await messageStore.GetMessage(eventId, messageId);
            if (messageEntity != null)
            {
                var message = Mapper.MessageFromMessageEntity(messageEntity);
                if (!await authorizationService.CanReadPiiAsync())
                    await payloadRedaction.RedactAsync([message], messageStore);
                return message;
            }
            return new NotFoundObjectResult("Event Message not found");
        }
        catch (Exception e)
        {
            LogEventMessageNotFound(logger, e, ForLog(eventId), ForLog(messageId));
            return new NotFoundObjectResult("Event Message not found");
        }
    }

    public async Task<ActionResult<Event>> GetUnresolvedFailedEventIdAsync(string endpointId, string eventId, string sessionId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();

        try
        {
            var unresolvedEvent = await messageStore.GetFailedEvent(endpointId, eventId, sessionId);
            if (unresolvedEvent is null)
                return new NotFoundObjectResult("Unresolved failed not found");
            var result = Mapper.EventFromMessageStoreEvent(unresolvedEvent);
            if (!await authorizationService.CanReadPiiAsync())
                await payloadRedaction.RedactAsync([result], messageStore);
            return result;
        }
        catch (Exception e)
        {
            LogUnresolvedFailedNotFound(logger, e, ForLog(endpointId), ForLog(eventId), ForLog(sessionId));
            return new NotFoundObjectResult("Unresolved failed not found");
        }
    }

    public async Task<ActionResult<IEnumerable<MessageAudit>>> GetMessageAuditsEventIdAsync(string eventId)
    {
        if (!await authorizationService.HasRoleAsync(AccessRole.Reader))
            return new ForbidResult();

        var audits = await messageStore.GetMessageAudits(eventId);
        if (audits != null)
        {
            return audits.Reverse().Select(Mapper.MessageAuditFromMessageAuditEntity).ToList();
        }

        return new NotFoundResult();
    }

    public async Task<ActionResult<Event>> GetEventIdAsync(string id, string endpoint)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpoint);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await authorizationService.HasRoleAsync(AccessRole.Reader, endpoint))
            return new ForbidResult();

        try
        {
            var unresolvedEvent = await messageStore.GetEvent(endpoint, id);
            if (unresolvedEvent is null)
                return new NotFoundObjectResult("Event not found");
            var result = Mapper.EventFromMessageStoreEvent(unresolvedEvent);
            await EventRowEnrichment.AttachAsync(messageStore, logger, result.EndpointId ?? endpoint, [result]);

            var effectiveEndpoint = result.EndpointId ?? endpoint;
            var failClosedMasking = false;
            string? selectedType = null;

            if (OperatorCommandCoordinator.IsActionable(unresolvedEvent, OperatorChannel.WebApp))
            {
                var source = await ResolveActionablePayloadAsync(unresolvedEvent, effectiveEndpoint);
                var selectedJson = source?.MessageContent?.EventContent?.EventJson;
                if (!string.IsNullOrEmpty(selectedJson))
                {
                    result.MessageContent ??= new ManagementApi.MessageContent();
                    result.MessageContent.EventContent ??= new ManagementApi.EventContent();
                    result.MessageContent.EventContent.EventJson = selectedJson;

                    var bodyType = string.IsNullOrWhiteSpace(source!.MessageContent?.EventContent?.EventTypeId)
                        ? null : source.MessageContent.EventContent.EventTypeId;
                    var headerType = string.IsNullOrWhiteSpace(source.EventTypeId) ? null : source.EventTypeId;
                    selectedType = bodyType ?? headerType;
                    result.MessageContent.EventContent.EventTypeId = selectedType;

                    // If the chosen message's type and the row's type differ or either is missing,
                    // treat the type as unknown when masking for callers without PiiReader.
                    failClosedMasking = !(OperatorCommandCoordinator.TryGetUnambiguousEventType(source, requireHeader: false, out var sourceType)
                        && !string.IsNullOrWhiteSpace(result.EventTypeId)
                        && string.Equals(sourceType, result.EventTypeId, StringComparison.OrdinalIgnoreCase));
                }
                else if (result.MessageContent?.EventContent is not null)
                {
                    // Selection failed or found no payload: show nothing rather than a terminal guess.
                    result.MessageContent.EventContent.EventJson = null;
                }
            }
            else
            {
                var requestJson = await GetLatestEventRequestPayload(id, effectiveEndpoint);
                if (!string.IsNullOrEmpty(requestJson))
                {
                    result.MessageContent ??= new ManagementApi.MessageContent();
                    result.MessageContent.EventContent ??= new ManagementApi.EventContent();
                    result.MessageContent.EventContent.EventJson = requestJson;
                }
            }

            if (!await authorizationService.CanReadPiiAsync())
            {
                if (failClosedMasking && result.MessageContent?.EventContent is not null)
                    result.MessageContent.EventContent.EventTypeId = null;
                await payloadRedaction.RedactAsync([result], messageStore);
                if (failClosedMasking && result.MessageContent?.EventContent is not null)
                    result.MessageContent.EventContent.EventTypeId = selectedType;
            }

            return result;
        }
        catch (Exception e)
        {
            LogEventNotFound(logger, e, ForLog(endpoint), ForLog(id));
            return new NotFoundObjectResult("Event not found");
        }
    }

    public async Task<ActionResult<EventDetails>> GetEventDetailsIdAsync(string id, string endpoint)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpoint);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await authorizationService.HasRoleAsync(AccessRole.Reader, endpoint))
        {
            await auditLogService.LogAuditAsync(MessageAuditType.GetEventDetails, httpContextAccessor.HttpContext!,
                accessDenied: true, eventId: id, endpointId: endpoint);
            return new ForbidResult();
        }

        await auditLogService.LogAuditAsync(MessageAuditType.GetEventDetails, httpContextAccessor.HttpContext!,
            eventId: id, endpointId: endpoint);

        var eventDetails = new EventDetails();

        try
        {
            var failedMessage = await messageStore.GetFailedMessage(id, endpoint);
            if (failedMessage != null)
            {
                LogFailedMessageFound(logger, failedMessage.EventId, failedMessage.MessageId, endpoint, failedMessage.MessageType);
                eventDetails.FailedMessage = Mapper.MessageFromMessageEntity(failedMessage);

                var downloadedMsg = await messageStore.GetMessage(eventDetails.FailedMessage.EventId,
                    eventDetails.FailedMessage.OriginatingMessageId);
                if (downloadedMsg != null)
                {
                    eventDetails.OriginatingMessage = Mapper.MessageFromMessageEntity(downloadedMsg);
                }

                return await RedactDetailsForNonPiiReadersAsync(eventDetails);
            }

            var deadletteredMessage = await messageStore.GetDeadletteredMessage(id, endpoint);


            if (deadletteredMessage != null)
            {
                LogMessageFoundInDeadletter(logger, deadletteredMessage.EventId, deadletteredMessage.MessageId, endpoint, deadletteredMessage.MessageType);
                if (deadletteredMessage.MessageType == Core.Messages.MessageType.ResolutionResponse)
                {
                    var completedMsg = await messageStore.GetMessage(deadletteredMessage.EventId, deadletteredMessage.OriginatingMessageId!);
                    if (completedMsg != null)
                    {
                        eventDetails.FailedMessage = Mapper.MessageFromMessageEntity(completedMsg);
                    }
                    return await RedactDetailsForNonPiiReadersAsync(eventDetails);
                }

                eventDetails.FailedMessage = Mapper.MessageFromMessageEntity(deadletteredMessage);

                eventDetails.FailedMessage.ErrorContent = Mapper.MessageErrorContentFromErroryContent(deadletteredMessage);
            }
        }
        catch (Exception e)
        {
            LogGetEventDetailsIdAsync(logger, e, ForLog(endpoint), ForLog(id));
        }

        return await RedactDetailsForNonPiiReadersAsync(eventDetails);
    }

    // Every GetEventDetailsIdAsync return path funnels through here so no
    // branch can leak a raw payload to a non-PiiReader.
    private async Task<EventDetails> RedactDetailsForNonPiiReadersAsync(EventDetails details)
    {
        if (!await authorizationService.CanReadPiiAsync())
            await payloadRedaction.RedactAsync(new[] { details.FailedMessage, details.OriginatingMessage }.Where(m => m != null).ToList(), messageStore);
        return details;
    }

    public async Task<ActionResult<IEnumerable<EventLogEntry>>> GetEventDetailsLogsIdAsync(string id, string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();

        var logs = new List<(EventLogEntry Entry, string? WrittenBy)>();
        try
        {
            logs = (await applicationInsightsService.GetLogs(id))
                .Where(l => string.Equals(l.To, endpointId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(l.From, endpointId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(l.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase))
                .Select(l => (Mapper.EventLogEntryFromLogEntry(l), l.EndpointId))
                .ToList();
        }
        catch (Exception e)
        {
            LogGetEventDetailsLogsIdAsync(logger, e, ForLog(endpointId), ForLog(id));
        }

        if (!await authorizationService.CanReadPiiAsync())
            await payloadRedaction.RedactAsync(logs, endpointId, id, messageStore);

        return logs.Select(l => l.Entry).ToList();
    }

    public async Task<ActionResult<IEnumerable<Message>>> GetEventDetailsHistoryIdAsync(string id, string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();

        var histories = new List<Message>();
        List<MessageEntity> stored = [];
        try
        {
            stored = (await messageStore.GetEventHistory(id)).ToList();
            histories = stored
                .Where(x => x.EndpointId.Equals(endpointId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => a.EnqueuedTimeUtc)
                .Select(Mapper.MessageFromMessageEntity)
                .ToList();
        }
        catch (Exception e)
        {
            LogGetEventDetailsHistoryIdAsync(logger, e, ForLog(endpointId), ForLog(id));
        }

        if (!await authorizationService.CanReadPiiAsync())
            payloadRedaction.Redact(histories, stored);

        return histories;
    }

    public async Task<ActionResult<BlockedEventsPage>> GetEventBlockedIdAsync(int skip, int take, string endpointId, string sessionId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();

        // Server-side bounds: skip is non-negative; take clamps to [1, 200] with a default of 50.
        // NSwag binds the route's optional query params with their schema defaults (skip=0, take=50);
        // the clamping below is belt-and-braces against external callers passing negatives or huge values.
        var safeSkip = skip < 0 ? 0 : skip;
        var safeTake = take <= 0 ? 50 : Math.Min(take, 200);

        try
        {
            var page = await messageStore.GetBlockedEventsOnSession(endpointId, sessionId, safeSkip, safeTake);

            return new BlockedEventsPage
            {
                Items = page.Items.Select(Mapper.BlockedEventFromBlockedMessageEvent).ToList(),
                Total = page.Total,
            };
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
        }
        catch (EndpointNotFoundException)
        {
            return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
        }
    }

    public async Task<ActionResult<IEnumerable<Event>>> GetEventPendingIdAsync(string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();

        try
        {
            var events = (await messageStore.GetPendingEventsOnSession(endpointId))!
                .Select(Mapper.EventFromMessageStoreEvent)
                .ToList();

            if (!await authorizationService.CanReadPiiAsync())
                await payloadRedaction.RedactAsync(events, messageStore);

            return events;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
        }
        catch (EndpointNotFoundException)
        {
            return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
        }
    }


    public async Task<ActionResult<Event>> GetEventUnsupportedEndpointIdEventIdAsync(string endpointId, string eventId, string sessionId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();

        try
        {
            var result = await messageStore.GetUnsupportedEvent(endpointId, eventId, sessionId);
            if (result is null)
                return new NotFoundObjectResult("Event not found");
            var mapped = Mapper.EventFromMessageStoreEvent(result);
            if (!await authorizationService.CanReadPiiAsync())
                await payloadRedaction.RedactAsync([mapped], messageStore);
            return mapped;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
        }
        catch (EndpointNotFoundException)
        {
            return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
        }
    }

    public async Task<ActionResult<Event>> GetEventDeadletterEndpointIdEventIdAsync(string endpointId, string eventId, string sessionId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();

        try
        {
            var result = await messageStore.GetDeadletteredEvent(endpointId, eventId, sessionId);
            if (result is null)
                return new NotFoundObjectResult("Event not found");
            var mapped = Mapper.EventFromMessageStoreEvent(result);
            if (!await authorizationService.CanReadPiiAsync())
                await payloadRedaction.RedactAsync([mapped], messageStore);
            return mapped;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
        }
        catch (EndpointNotFoundException)
        {
            return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
        }
    }

    private async Task<MessageEntity?> ResolveActionablePayloadAsync(UnresolvedEvent unresolvedEvent, string endpointId)
    {
        try
        {
            var history = (await messageStore.GetEventHistory(unresolvedEvent.EventId)).ToList();
            var target = history.FirstOrDefault(m =>
                    string.Equals(m.MessageId, unresolvedEvent.LastMessageId, StringComparison.Ordinal)
                    && string.Equals(m.EventId, unresolvedEvent.EventId, StringComparison.Ordinal)
                    && OperatorCommandCoordinator.IsRecordedUnder(m, endpointId))
                ?? OperatorCommandCoordinator.MessageEntityFromUnresolvedEvent(unresolvedEvent);
            return OperatorCommandCoordinator.ResolvePayloadSource(target, history, endpointId, unresolvedEvent);
        }
        catch (Exception e)
        {
            LogGetLatestEventRequestPayloadFailedForEventId(logger, e, ForLog(unresolvedEvent.EventId));
            return null;
        }
    }

    // The detail-page Payload should reflect the event request that was
    // processed, not whatever the last message on the event happened to carry
    // (a ResolutionResponse, handoff control message, etc.). Returns the
    // EventJson of the most recent EventRequest / ResubmissionRequest in the
    // event's history, or null when none carries event content.
    //
    // Only a request recorded under the endpoint being viewed counts: an endpoint chooses the
    // event id of what it sends to its own topic, so another endpoint's request can share this id
    // (OperatorCommandCoordinator.IsRecordedUnder).
    private async Task<string?> GetLatestEventRequestPayload(string eventId, string endpointId)
    {
        try
        {
            // Server-side TOP 1 (single-partition on the messages container)
            // instead of pulling the whole message history and filtering in
            // memory on every event-detail load.
            var request = await messageStore.GetLatestEventRequestMessage(eventId);
            if (request == null || OperatorCommandCoordinator.IsRecordedUnder(request, endpointId))
                return request?.MessageContent?.EventContent?.EventJson;

            // The newest request belongs to another endpoint. Rare, so only now read the history
            // for this endpoint's own latest EventRequest or ResubmissionRequest.
            return (await messageStore.GetEventHistory(eventId))
                .Where(m => OperatorCommandCoordinator.IsRecordedUnder(m, endpointId)
                    && m.MessageType is NimBus.Core.Messages.MessageType.EventRequest or NimBus.Core.Messages.MessageType.ResubmissionRequest
                    && !string.IsNullOrEmpty(m.MessageContent?.EventContent?.EventJson))
                .OrderByDescending(m => m.EnqueuedTimeUtc)
                .FirstOrDefault()?.MessageContent?.EventContent?.EventJson;
        }
        catch (Exception e)
        {
            LogGetLatestEventRequestPayloadFailedForEventId(logger, e, ForLog(eventId));
            return null;
        }
    }

    // The latest request message that still carries the event payload — the
    // "latest request message sent". Lets resubmit-with-changes resolve the
    // event type from the original EventRequest (or a later Resubmission/
    // Retry/Continuation/ProcessDeferredRequest) rather than the terminal
    // ErrorResponse, which for a failed hand-off carries neither payload nor
    // event type. Internal for unit tests (InternalsVisibleTo).
    internal static MessageEntity? LatestRequestMessageWithPayload(IEnumerable<MessageEntity> history, string endpointId) =>
        OperatorCommandCoordinator.LatestRequestMessageWithPayload(history, endpointId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event Message not found. EventId: {EventId}, MessageId: {MessageId}")]
    private static partial void LogEventMessageNotFound(ILogger logger, Exception exception, string eventId, string messageId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Unresolved failed not found. EndpointId: {EndpointId}, EventId: {EventId}, SessionId: {SessionId}")]
    private static partial void LogUnresolvedFailedNotFound(ILogger logger, Exception exception, string endpointId, string eventId, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event not found. EndpointId: {EndpointId}, EventId: {EventId}")]
    private static partial void LogEventNotFound(ILogger logger, Exception exception, string endpointId, string eventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Failed message found. EventId: {EventId}, MessageId: {MessageId}, Endpoint: {EndpointId}, MessageType: {MessageType}")]
    private static partial void LogFailedMessageFound(ILogger logger, string eventId, string messageId, string endpointId, Core.Messages.MessageType messageType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Message found in deadletter. EventId: {EventId}, MessageId: {MessageId}, Endpoint: {EndpointId}, MessageType: {MessageType}")]
    private static partial void LogMessageFoundInDeadletter(ILogger logger, string eventId, string messageId, string endpointId, Core.Messages.MessageType messageType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "GetEventDetailsIdAsync failed. EndpointId: {EndpointId}, EventId: {EventId}")]
    private static partial void LogGetEventDetailsIdAsync(ILogger logger, Exception exception, string endpointId, string eventId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "GetEventDetailsLogsIdAsync failed. EndpointId: {EndpointId}, EventId: {EventId}")]
    private static partial void LogGetEventDetailsLogsIdAsync(ILogger logger, Exception exception, string endpointId, string eventId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "GetEventDetailsHistoryIdAsync failed. EndpointId: {EndpointId}, EventId: {EventId}")]
    private static partial void LogGetEventDetailsHistoryIdAsync(ILogger logger, Exception exception, string endpointId, string eventId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "GetLatestEventRequestPayload failed for EventId {EventId}.")]
    private static partial void LogGetLatestEventRequestPayloadFailedForEventId(ILogger logger, Exception exception, string eventId);
}
