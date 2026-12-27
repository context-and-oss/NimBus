using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.SDK;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Operations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Cosmos;
using Newtonsoft.Json;
using System.Net;

namespace NimBus.WebApp.Controllers.ApiContract;

public partial class EventImplementation
{
    public async Task<IActionResult> PostMessageAuditAsync(MessageAudit body, string eventId)
    {
        try
        {
            // Writing an operator comment is an action on the event, so it needs Contributor on
            // the endpoint operator commands for it go to: TargetEndpoint of its latest request.
            // The route names only the event, so that endpoint comes from its stored history,
            // never from the client. An event with no resolvable target is not found; falling
            // back to a site-wide check would let any Contributor write rows for any event id.
            var endpointId = await CommentTargetEndpointAsync(eventId);
            if (string.IsNullOrEmpty(endpointId) || !await authorizationService.HasRoleFreshAsync(AccessRole.Reader, endpointId))
                return new NotFoundResult();

            if (!await authorizationService.HasRoleAsync(AccessRole.Contributor, endpointId))
                return new ForbidResult();

            // Only the comment comes from the body: the auditor, time and type are the server's,
            // so a row cannot be attributed to someone else, backdated or posed as another action.
            var audit = new MessageAuditEntity
            {
                AuditorName = AuditLogService.ResolveAuditorName(httpContextAccessor.HttpContext),
                AuditTimestamp = timeProvider.GetUtcNow().UtcDateTime,
                AuditType = MessageAuditType.Comment,
                Comment = body?.Comment,
            };
            await messageStore.StoreMessageAudit(eventId, audit);
            return new OkResult();
        }
        catch (Exception e)
        {
            LogFailedToPostMessageAudit(logger, e, ForLog(eventId));
            return new BadRequestResult();
        }
    }

    // The endpoint a comment on the event is authorized against: the target of its latest
    // request message, by the same rule the operator commands use. Endpoints that appear only
    // earlier in the history do not count.
    private async Task<string?> CommentTargetEndpointAsync(string eventId)
    {
        var request = await messageStore.GetLatestEventRequestMessage(eventId);
        return request == null ? null : OperatorCommandCoordinator.TargetEndpoint(request);
    }

    public async Task<IActionResult> PostResubmitEventIdsAsync(string eventId, string messageId)
    {
        LogResubmitMessage(logger, eventId, messageId);

        var lookup = await operatorCommands.FindByMessageAsync(eventId, messageId);
        if (lookup.Status != OperatorCommandStatus.Accepted || lookup.Target == null)
            return await LookupFailureAsync(lookup, MessageAuditType.Resubmit, eventId, messageId);

        var result = await operatorCommands.ResubmitAsync(lookup.Target, WebAppCommand);
        return CommandResult(result);
    }

    public async Task<IActionResult> PostSkipEventIdsAsync(string eventId, string messageId)
    {
        LogSkipMessage(logger, eventId, messageId);

        var lookup = await operatorCommands.FindByMessageAsync(eventId, messageId);
        if (lookup.Status != OperatorCommandStatus.Accepted || lookup.Target == null)
            return await LookupFailureAsync(lookup, MessageAuditType.Skip, eventId, messageId);

        var result = await operatorCommands.SkipAsync(lookup.Target, WebAppCommand);
        return CommandResult(result);
    }

    public async Task<IActionResult> PostReportEventAsync(ReportEventRequest body, string endpointId, string eventId)
    {
        // `Reported` is modelled nullable so an omitted value binds as null
        // (MVC binds with System.Text.Json, which ignores the generated
        // Newtonsoft Required attribute) — an empty `{}` body must be a 400,
        // not a silent "clear the marker".
        if (body?.Reported is not bool reported)
            return new BadRequestObjectResult("The 'reported' field is required.");

        if (body.OnlyIfUnmarked == true)
        {
            // Bulk and group Report from the Failed page: never replace a ticket another
            // operator recorded. A marker under another ticket comes back as 409.
            if (!reported)
                return new BadRequestObjectResult("'onlyIfUnmarked' applies only when marking reported, not when clearing.");
            return CommandResult(await operatorCommands.SetReportedIfUnmarkedAsync(endpointId, eventId, body.TicketId, WebAppCommand));
        }

        var result = await operatorCommands.SetReportedAsync(endpointId, eventId, reported, body.TicketId, WebAppCommand);
        return CommandResult(result);
    }

    public async Task<ActionResult<DeferredReprocessResult>> PostReprocessDeferredAsync(string endpointId, string sessionId)
    {
        if (!EndpointVerificationService.EndpointExists(platform, endpointId))
            return new NotFoundObjectResult("Endpoint not found");

        // Audited as over MCP (OperatorRecoveryCommands), minus the deferred count the Web UI
        // doesn't preview. The route carries no event id, so the row is filed under the endpoint.
        var auditEndpointId = CanonicalEndpointId(endpointId);
        var auditData = JsonConvert.SerializeObject(new
        {
            channel = WebAppCommand.Channel.ToString(),
            reason = WebAppCommand.Reason,
            idempotencyKey = WebAppCommand.IdempotencyKey,
            clientId = WebAppCommand.ClientId,
            sessionId,
        });

        if (!await authorizationService.HasRoleAsync(AccessRole.Contributor, endpointId))
        {
            await auditLogService.LogAuditAsync(MessageAuditType.ReprocessDeferred, httpContextAccessor.HttpContext!,
                accessDenied: true, data: auditData, endpointId: auditEndpointId);
            return new ForbidResult();
        }

        // Resetting the session's block lets later events overtake a failure, so it runs only
        // once its audit row exists.
        try
        {
            await auditLogService.LogRequiredAuditAsync(MessageAuditType.ReprocessDeferred, httpContextAccessor.HttpContext!,
                data: auditData, endpointId: auditEndpointId);
        }
        catch (AuditUnavailableException ex)
        {
            return new ObjectResult(ex.Message) { StatusCode = StatusCodes.Status503ServiceUnavailable };
        }

        var result = await adminService.ReprocessDeferredAsync(endpointId, sessionId);
        return new OkObjectResult(result);
    }

    public async Task<ActionResult<ComposeNewEventResult>> PostComposeNewEventAsync(ResubmitWithChanges body)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            var eventTypeId = ForLog(body?.EventTypeId);
            LogComposeNewEvent(logger, eventTypeId);
        }

        var eventType = platform.EventTypes.FirstOrDefault(x => x.Id.Equals(body!.EventTypeId, StringComparison.OrdinalIgnoreCase));
        if (eventType == null)
        {
            LogCouldNotFindEventType(logger, ForLog(body!.EventTypeId));
            return new BadRequestObjectResult("Could not find event type: " + body.EventTypeId);
        }

        var producingEndpoint = platform.GetProducers(eventType).FirstOrDefault();
        if (producingEndpoint == null)
        {
            LogCouldNotFindAnyProducers(logger, eventType.Id);
            return new BadRequestObjectResult("Could not find any producers for the given event");
        }

        if (string.IsNullOrWhiteSpace(body!.EventContent))
        {
            LogEventContentIsEmpty(logger);
            return new BadRequestObjectResult("Event content is empty");
        }

        if (!await authorizationService.HasRoleAsync(AccessRole.Contributor, producingEndpoint.Id))
        {
            await auditLogService.LogAuditAsync(MessageAuditType.Compose, httpContextAccessor.HttpContext!,
                accessDenied: true, data: DescribeComposed(eventType.Id, body.EventContent),
                endpointId: producingEndpoint.Id, eventTypeId: body.EventTypeId);
            return new ForbidResult();
        }

        var type = eventType.GetEventClassType();
        try
        {
            var @event = (Core.Events.IEvent)JsonConvert.DeserializeObject(body.EventContent, type)!;
            var validationResult = @event.TryValidate();
            if (!validationResult.IsValid)
            {
                string errorMessage = string.Join(", ", validationResult.ValidationResults.Select(x => x.ErrorMessage));
                return new BadRequestObjectResult($"Validation failed. Event does not fulfill the scheme '{type.Name}' Error: '{errorMessage}'");
            }

            // Publish directly to the producing endpoint's topic via the SDK PublisherClient,
            // so the message envelope (sessionId, correlationId, EventRequest type, EventContent)
            // matches what every other producer in the platform sends.
            // The ids Publish(@event) would derive itself, made explicit so the response can
            // name what was published: the operator follows it by message id (carried by every
            // subscriber's Event Request) or by session.
            var sessionId = @event.GetSessionId();
            var messageId = PublisherClient.GetMessageId(@event);
            var publisher = await PublisherClient.CreateAsync(serviceBusClient, producingEndpoint.Id);
            await publisher.Publish(@event, sessionId, Guid.NewGuid().ToString(), messageId);
            await auditLogService.LogAuditAsync(MessageAuditType.Compose, httpContextAccessor.HttpContext!,
                data: DescribeComposed(eventType.Id, body.EventContent),
                endpointId: producingEndpoint.Id, eventTypeId: body.EventTypeId);
            return new OkObjectResult(new ComposeNewEventResult
            {
                EventTypeId = eventType.Id,
                PublishedBy = producingEndpoint.Id,
                MessageId = messageId,
                SessionId = sessionId,
            });
        }
        catch (JsonReaderException e)
        {
            LogCouldNotParseTheEventContent(logger, e, ForLog(body.EventTypeId));
            return new BadRequestObjectResult($"Could not parse the value '{e.Path}'");
        }
        catch (Exception e)
        {
            // The exception can carry Service Bus, auth or storage details; it goes to the
            // server log only, and the browser gets a fixed message.
            LogCouldNotComposeEvent(logger, e);
            return new BadRequestObjectResult("Could not compose event. See the server log for details.");
        }
    }

    public async Task<IActionResult> PostResubmitWithChangesEventIdsAsync(ResubmitWithChanges body, string eventId, string messageId)
    {
        var lookup = await operatorCommands.FindByMessageAsync(eventId, messageId);
        if (lookup.Status != OperatorCommandStatus.Accepted || lookup.Target == null)
            return await LookupFailureAsync(lookup, MessageAuditType.ResubmitWithChanges, eventId, messageId);

        var target = lookup.Target;
        var endpoint = target.EndpointId;

        string eventTypeId = body.EventTypeId;
        if (string.IsNullOrEmpty(body.EventTypeId))
        {
            eventTypeId = await operatorCommands.ResolveEventTypeIdAsync(target);
        }

        // The body may have round-tripped the $piiMasked sidecar marker; strip it so
        // the marker never leaks into the actual event payload.
        var forwardedContent = masker.StripMaskedMarker(body.EventContent);
        var auditData = DescribeEdit(target, eventTypeId, forwardedContent,
            await OperatorCommandCoordinator.StoredPayloadAsync(messageStore, target));

        // Checked here as well as in the coordinator so a caller without the role is refused
        // before the payload checks below reveal anything about the event type.
        if (!await authorizationService.HasRoleFreshAsync(AccessRole.Contributor, endpoint))
        {
            await auditLogService.LogAuditAsync(MessageAuditType.ResubmitWithChanges, httpContextAccessor.HttpContext!,
                accessDenied: true, data: auditData,
                eventId: eventId, endpointId: endpoint, eventTypeId: eventTypeId);
            return new ForbidResult();
        }

        // Ids only, and only once the caller holds the role: the payload can carry
        // [Sensitive] values, and the audit row records its hash, never the content.
        LogResubmitMessageWithChanges(logger, eventId, messageId);

        // A non-PiiReader was served a payload whose [Sensitive] fields were masked.
        // Resubmitting that body verbatim would overwrite the real values with the
        // mask token, so reject it and make them re-enter the sensitive fields.
        // The type id is always resolved server-side here: trusting body.EventTypeId
        // would let a caller name a type with no [Sensitive] members to skip the check.
        if (!await authorizationService.CanReadPiiAsync())
        {
            var serverEventTypeId = string.IsNullOrEmpty(body.EventTypeId)
                ? eventTypeId
                : await operatorCommands.ResolveEventTypeIdAsync(target);

            // Fail closed: with no resolvable type we cannot prove the body is clean.
            if (string.IsNullOrEmpty(serverEventTypeId))
            {
                await auditLogService.LogAuditAsync(MessageAuditType.ResubmitWithChanges, httpContextAccessor.HttpContext!,
                    accessDenied: true, data: auditData,
                    eventId: eventId, endpointId: endpoint, eventTypeId: eventTypeId);
                return new BadRequestObjectResult(
                    "Resubmit rejected: the event type could not be resolved server-side, so the payload cannot be checked for masked PII. Ask a site Owner for the PiiReader role on the Access Control page.");
            }

            if (masker.ContainsRedactPlaceholder(serverEventTypeId, body.EventContent))
            {
                await auditLogService.LogAuditAsync(MessageAuditType.ResubmitWithChanges, httpContextAccessor.HttpContext!,
                    accessDenied: true, data: auditData,
                    eventId: eventId, endpointId: endpoint, eventTypeId: eventTypeId);
                return new BadRequestObjectResult(
                    "Resubmit rejected: sensitive fields still contain the mask placeholder. Re-enter every masked value, or ask a site Owner for the PiiReader role to resubmit the payload unmodified.");
            }
        }

        var result = await operatorCommands.ResubmitWithChangesAsync(target, eventTypeId, forwardedContent, auditData, WebAppCommand);
        return CommandResult(result);
    }

    private static readonly OperatorCommandContext WebAppCommand = new(OperatorChannel.WebApp);

    // Audit rows record what an operator sent without keeping a copy of the payload: the event
    // type, the payload's hash and the JSON paths the edit changes, as the MCP tool does.
    private static string DescribeEdit(OperatorCommandTarget target, string? eventTypeId, string? editedJson, string? originalJson) =>
        JsonConvert.SerializeObject(new
        {
            channel = WebAppCommand.Channel.ToString(),
            priorStatus = target.Row.ResolutionStatus.ToString(),
            messageId = target.Version.LastMessageId,
            messageVersion = target.Version.Encode(),
            eventTypeId,
            contentHash = editedJson is null ? null : OperatorPayloadEdit.Hash(editedJson),
            changedPaths = OperatorPayloadEdit.TryChangedPaths(originalJson, editedJson),
        });

    // A composed event is recorded by its type, its payload's hash and its top-level property
    // names, never the values.
    private static string DescribeComposed(string eventTypeId, string eventContent) =>
        JsonConvert.SerializeObject(new
        {
            channel = WebAppCommand.Channel.ToString(),
            eventTypeId,
            contentHash = OperatorPayloadEdit.Hash(eventContent),
            properties = OperatorPayloadEdit.PropertyNames(eventContent),
        });

    // The composed event type id comes from the caller; strip line breaks so it cannot forge
    // log entries.
    private static string ForLog(string? value)
        => (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');

    private const string StaleMessageDetail =
        "This message changed since it was loaded: it was resubmitted, skipped or failed again. Refresh and try again.";

    private async Task<IActionResult> LookupFailureAsync(OperatorTargetLookup lookup, MessageAuditType auditType, string eventId, string messageId)
    {
        if (lookup.Status == OperatorCommandStatus.Forbidden)
        {
            await auditLogService.LogAuditAsync(auditType, httpContextAccessor.HttpContext!,
                accessDenied: true, eventId: eventId, endpointId: lookup.Target?.EndpointId ?? lookup.DeniedEndpointId);
            return new ForbidResult();
        }

        if (lookup.Status == OperatorCommandStatus.Stale)
        {
            LogOperatorCommandRefusedMessageOfEvent(logger, messageId, eventId);
            return new ConflictObjectResult(StaleMessageDetail);
        }

        LogOperatorCommandRefusedMessageNotFound(logger, eventId, messageId);
        return new NotFoundObjectResult("Message not found");
    }

    private static IActionResult CommandResult(OperatorCommandResult result) => result.Status switch
    {
        OperatorCommandStatus.Accepted => new OkResult(),
        OperatorCommandStatus.NotFound => new NotFoundObjectResult(result.Detail ?? "Message not found"),
        OperatorCommandStatus.Stale => new ConflictObjectResult(StaleMessageDetail),
        OperatorCommandStatus.NotAllowed => new ConflictObjectResult(result.Detail),
        OperatorCommandStatus.Conflict => new ConflictObjectResult(result.Detail),
        OperatorCommandStatus.Forbidden => new ForbidResult(),
        OperatorCommandStatus.Invalid => new BadRequestObjectResult(result.Detail),
        OperatorCommandStatus.AuditUnavailable => new ObjectResult(result.Detail) { StatusCode = StatusCodes.Status503ServiceUnavailable },
        _ => throw new InvalidOperationException($"Unhandled operator command status {result.Status}."),
    };

    public async Task<IActionResult> DeleteEventInvalidIdAsync(string endpointId, string eventId, string sessionId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await authorizationService.HasRoleAsync(AccessRole.Contributor, endpointId))
            return new ForbidResult();

        try
        {
            // Deleting the event its session is blocked on would strand the session (#288).
            var blocking = await messageStore.GetFailedEvent(endpointId, eventId, sessionId)
                ?? await messageStore.GetPendingEvent(endpointId, eventId, sessionId);
            if (blocking != null && BlockedEventRules.BlocksItsSession(blocking))
                return new ConflictObjectResult(EventBlocksSessionException.Describe(eventId));

            var result = await messageStore.RemoveMessage(eventId, sessionId, endpointId);
            return result
                ? new OkResult()
                : new NotFoundObjectResult($"Event '{eventId}' not found or could not be deleted");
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to PostMessageAudit for EventId:{EventId}.")]
    private static partial void LogFailedToPostMessageAudit(ILogger logger, Exception exception, string eventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resubmit message. EventId:{EventId}, MessageId:{MessageId}")]
    private static partial void LogResubmitMessage(ILogger logger, string eventId, string messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Skip message. EventId:{EventId}, MessageId:{MessageId}")]
    private static partial void LogSkipMessage(ILogger logger, string eventId, string messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compose new event. EventTypeId:{EventTypeId}")]
    private static partial void LogComposeNewEvent(ILogger logger, string eventTypeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not find event type: {EventTypeId}")]
    private static partial void LogCouldNotFindEventType(ILogger logger, string eventTypeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not find any producers for the given event: {EventTypeId}")]
    private static partial void LogCouldNotFindAnyProducers(ILogger logger, string eventTypeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event content is empty")]
    private static partial void LogEventContentIsEmpty(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not parse the event content for EventTypeId:{EventTypeId}.")]
    private static partial void LogCouldNotParseTheEventContent(ILogger logger, Exception exception, string eventTypeId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not compose event.")]
    private static partial void LogCouldNotComposeEvent(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resubmit message with changes. EventId:{EventId}, MessageId:{MessageId}")]
    private static partial void LogResubmitMessageWithChanges(ILogger logger, string eventId, string messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator command refused: message {MessageId} of event {EventId} is no longer current")]
    private static partial void LogOperatorCommandRefusedMessageOfEvent(ILogger logger, string messageId, string eventId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Operator command refused: message not found. EventId: {EventId}, MessageId: {MessageId}")]
    private static partial void LogOperatorCommandRefusedMessageNotFound(ILogger logger, string eventId, string messageId);
}
