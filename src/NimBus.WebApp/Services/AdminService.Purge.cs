using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using NimBus.MessageStore.Abstractions;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services.Operations;
using CoreConstants = NimBus.Core.Messages.Constants;

namespace NimBus.WebApp.Services;

// Session purge + subscription purge + bulk delete-by-recipient/status/skip
// operations. These all walk message-store state and/or Service Bus
// subscriptions to remove or mark messages — destructive admin actions that
// the WebApp's Advanced Operations surface exposes to operators.
public partial class AdminService
{
    public async Task<SessionPurgePreview> PreviewSessionPurgeAsync(string endpointId, string sessionId)
    {
        var sessionState = await _messageStore.DownloadEndpointSessionStateCount(endpointId, sessionId);

        // Count Cosmos events for the session
        int cosmosEventCount = 0;
        string? continuationToken = string.Empty;

        do
        {
            var response = await _messageStore.GetEventsByFilter(
                new MessageStore.EventFilter { EndPointId = endpointId, SessionId = sessionId },
                continuationToken, PageSize);

            cosmosEventCount += response.Events.Count();
            continuationToken = response.ContinuationToken;
        }
        while (continuationToken != null);

        // Peek Deferred subscription
        int deferredSubscriptionCount = 0;
        try
        {
            var deferredReceiver = await _sbClient.AcceptSessionAsync(
                endpointId, CoreConstants.DeferredSubscriptionName, sessionId);
            await using (deferredReceiver)
            {
                var peeked = await deferredReceiver.PeekMessagesAsync(100);
                deferredSubscriptionCount = peeked.Count;
            }
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.SessionCannotBeLocked)
        {
            // No session — 0 messages
        }

        return new SessionPurgePreview
        {
            SessionId = sessionId,
            PendingCount = sessionState.PendingEvents.Count(),
            DeferredCount = sessionState.DeferredEvents.Count(),
            DeferredSubscriptionCount = deferredSubscriptionCount,
            CosmosEventCount = cosmosEventCount
        };
    }

    /// <summary>
    /// The error a session purge or deferred reprocess reports when another receiver holds the
    /// session lock, so the action changed nothing.
    /// </summary>
    private const string SessionBusyError =
        "Session is busy: another receiver holds the session lock. Nothing was changed; try again shortly.";

    public async Task<SessionPurgeResult> PurgeSessionAsync(string endpointId, string sessionId)
    {
        var result = new SessionPurgeResult
        {
            SessionId = sessionId,
            Errors = new List<string>()
        };

        ServiceBusSessionReceiver? receiver = null;
        try
        {
            receiver = await _sbClient.AcceptSessionAsync(endpointId, endpointId, sessionId);
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.SessionCannotBeLocked)
        {
            // Another receiver holds the session: its messages and state are out of reach, so
            // removing the Deferred subscription's messages or the stored rows would leave the
            // session blocked by an event the store no longer shows. Change nothing.
            LogAcceptSessionFailed(ex, sessionId, endpointId);
            result.Errors.Add(SessionBusyError);
            return result;
        }
        catch (Exception ex)
        {
            LogAcceptSessionFailed(ex, sessionId, endpointId);
            result.Errors.Add($"Could not accept session: {ex.Message}");
            return result;
        }

        if (receiver != null)
        {
            // Remove active messages
            try
            {
                int activeRemoved = 0;
                int batchCount;
                do
                {
                    var messages = await receiver.ReceiveMessagesAsync(100, TimeSpan.FromSeconds(5));
                    batchCount = messages.Count;
                    foreach (var message in messages)
                    {
                        try
                        {
                            await receiver.CompleteMessageAsync(message);
                            activeRemoved++;
                        }
                        catch (Exception ex)
                        {
                            LogCompleteActiveMessageFailed(ex, message.MessageId);
                            result.Errors.Add($"Active message {message.MessageId}: {ex.Message}");
                        }
                    }
                }
                while (batchCount > 0);

                result.ActiveMessagesRemoved = activeRemoved;
            }
            catch (Exception ex)
            {
                LogRemoveActiveMessagesError(ex, sessionId);
                result.Errors.Add($"Active messages error: {ex.Message}");
            }

            // Remove deferred messages
            try
            {
                int deferredRemoved = 0;
                long? fromSequenceNumber = null;
                int peekCount;
                do
                {
                    var peekedMessages = fromSequenceNumber.HasValue
                        ? await receiver.PeekMessagesAsync(100, fromSequenceNumber.Value)
                        : await receiver.PeekMessagesAsync(100);
                    peekCount = peekedMessages.Count;
                    if (peekCount > 0)
                        fromSequenceNumber = peekedMessages[peekCount - 1].SequenceNumber + 1;
                    foreach (var message in peekedMessages)
                    {
                        if (message.State == ServiceBusMessageState.Deferred)
                        {
                            try
                            {
                                var deferredMessage = await receiver.ReceiveDeferredMessageAsync(message.SequenceNumber);
                                if (deferredMessage != null)
                                {
                                    await receiver.CompleteMessageAsync(deferredMessage);
                                    deferredRemoved++;
                                }
                            }
                            catch (Exception ex)
                            {
                                LogCompleteDeferredMessageFailed(ex, message.SequenceNumber);
                                result.Errors.Add($"Deferred message seq {message.SequenceNumber}: {ex.Message}");
                            }
                        }
                    }
                }
                while (peekCount > 0);

                result.DeferredMessagesRemoved = deferredRemoved;
            }
            catch (Exception ex)
            {
                LogRemoveDeferredMessagesError(ex, sessionId);
                result.Errors.Add($"Deferred messages error: {ex.Message}");
            }

            // Clear session state
            try
            {
                // Keep the deferral sequence, so a replay still in flight isn't mistaken for
                // a message parked after the purge.
                await ClearSessionState(receiver, state => state.ClearAfterPurge());
                result.SessionStateCleared = true;
            }
            catch (Exception ex)
            {
                LogClearSessionStateFailed(ex, sessionId);
                result.Errors.Add($"Clear session state: {ex.Message}");
            }

            await receiver.DisposeAsync();
        }

        // Remove messages from "Deferred" subscription
        try
        {
            var deferredReceiver = await _sbClient.AcceptSessionAsync(
                endpointId, CoreConstants.DeferredSubscriptionName, sessionId);

            await using (deferredReceiver)
            {
                int deferredSubRemoved = 0;
                int deferredBatchCount;
                do
                {
                    var messages = await deferredReceiver.ReceiveMessagesAsync(100, TimeSpan.FromSeconds(5));
                    deferredBatchCount = messages.Count;
                    foreach (var message in messages)
                    {
                        await deferredReceiver.CompleteMessageAsync(message);
                        deferredSubRemoved++;
                    }
                }
                while (deferredBatchCount > 0);

                result.DeferredSubscriptionMessagesRemoved = deferredSubRemoved;
            }
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.SessionCannotBeLocked)
        {
            // No deferred messages for this session — not an error
            result.DeferredSubscriptionMessagesRemoved = 0;
        }
        catch (Exception ex)
        {
            LogRemoveDeferredSubscriptionError(ex, sessionId);
            result.Errors.Add($"Deferred subscription error: {ex.Message}");
        }

        // Remove Cosmos events for this session
        try
        {
            int cosmosRemoved = 0;
            string? continuationToken = string.Empty;

            do
            {
                var response = await _messageStore.GetEventsByFilter(
                    new MessageStore.EventFilter { EndPointId = endpointId, SessionId = sessionId },
                    continuationToken, PageSize);

                foreach (var ev in response.Events)
                {
                    try
                    {
                        await _messageStore.RemoveMessage(ev.EventId, sessionId, endpointId);
                        cosmosRemoved++;
                    }
                    catch (Exception ex)
                    {
                        LogRemoveCosmosEventFailed(ex, ev.EventId);
                        result.Errors.Add($"Cosmos event {ev.EventId}: {ex.Message}");
                    }
                }

                continuationToken = response.ContinuationToken;
            }
            while (continuationToken != null);

            result.CosmosEventsRemoved = cosmosRemoved;
        }
        catch (Exception ex)
        {
            LogRemoveCosmosEventsError(ex, sessionId);
            result.Errors.Add($"Cosmos removal error: {ex.Message}");
        }

        return result;
    }

    public async Task<bool> DeleteEventAsync(string endpointId, string eventId)
    {
        var ev = await _messageStore.GetEvent(endpointId, eventId);
        if (ev == null)
            return false;

        // Deleting the event its session is blocked on would strand the session (#288).
        if (BlockedEventRules.BlocksItsSession(ev))
            throw new EventBlocksSessionException(ev.EventId);

        return await _messageStore.RemoveMessage(ev.EventId, ev.SessionId!, endpointId);
    }

    public async Task<PurgePreview> PurgeSubscriptionPreviewAsync(string endpointId, string subscription, List<string> states, DateTime? before)
    {
        bool purgeActive = states.Count == 0 || states.Contains("active");
        bool purgeDeferred = states.Count == 0 || states.Contains("deferred");

        await using var peekReceiver = _sbClient.CreateReceiver(endpointId, subscription);
        int totalScanned = 0;
        int totalMatching = 0;
        var sessionIds = new HashSet<string>();
        long fromSequenceNumber = 0;

        while (true)
        {
            var peeked = await peekReceiver.PeekMessagesAsync(100, fromSequenceNumber);
            if (peeked.Count == 0) break;

            foreach (var msg in peeked)
            {
                totalScanned++;
                bool stateMatch = (purgeActive && msg.State == ServiceBusMessageState.Active)
                               || (purgeDeferred && msg.State == ServiceBusMessageState.Deferred);

                if (stateMatch && (!before.HasValue || msg.EnqueuedTime.UtcDateTime < before.Value))
                {
                    totalMatching++;
                    sessionIds.Add(msg.SessionId ?? "");
                }
            }

            fromSequenceNumber = peeked[peeked.Count - 1].SequenceNumber + 1;
        }

        return new PurgePreview { TotalScanned = totalScanned, TotalMatching = totalMatching, SessionCount = sessionIds.Count };
    }

    public async Task<BulkOperationResult> PurgeSubscriptionAsync(string endpointId, string subscription, List<string> states, DateTime? before)
    {
        bool purgeActive = states.Count == 0 || states.Contains("active");
        bool purgeDeferred = states.Count == 0 || states.Contains("deferred");

        // Peek to discover sessions and matching messages
        await using var peekReceiver = _sbClient.CreateReceiver(endpointId, subscription);
        var sessionMessages = new Dictionary<string, List<(long SequenceNumber, ServiceBusMessageState State)>>();
        long fromSequenceNumber = 0;

        while (true)
        {
            var peeked = await peekReceiver.PeekMessagesAsync(100, fromSequenceNumber);
            if (peeked.Count == 0) break;

            foreach (var msg in peeked)
            {
                bool stateMatch = (purgeActive && msg.State == ServiceBusMessageState.Active)
                               || (purgeDeferred && msg.State == ServiceBusMessageState.Deferred);

                if (stateMatch && (!before.HasValue || msg.EnqueuedTime.UtcDateTime < before.Value))
                {
                    var sid = msg.SessionId ?? "";
                    if (!sessionMessages.ContainsKey(sid))
                        sessionMessages[sid] = new();
                    sessionMessages[sid].Add((msg.SequenceNumber, msg.State));
                }
            }

            fromSequenceNumber = peeked[peeked.Count - 1].SequenceNumber + 1;
        }

        int succeeded = 0;
        int failed = 0;
        var errors = new List<string>();

        // The event id and session of every message the purge completes, first one wins, so a
        // row shared by several messages is looked up and deleted once (#289).
        var completedEvents = new Dictionary<string, string>(StringComparer.Ordinal);
        void RecordCompleted(ServiceBusReceivedMessage message, string sessionId)
        {
            if (EventIdOf(message) is { Length: > 0 } eventId)
                completedEvents.TryAdd(eventId, sessionId);
        }

        foreach (var (sid, messages) in sessionMessages)
        {
            ServiceBusSessionReceiver sessionReceiver;
            try
            {
                sessionReceiver = await _sbClient.AcceptSessionAsync(endpointId, subscription, sid);
            }
            catch (ServiceBusException ex)
            {
                failed += messages.Count;
                errors.Add($"Session '{sid}': {ex.Message}");
                continue;
            }

            try
            {
                // Complete deferred messages
                foreach (var seqNum in messages.Where(m => m.State == ServiceBusMessageState.Deferred).Select(m => m.SequenceNumber))
                {
                    try
                    {
                        var msg = await sessionReceiver.ReceiveDeferredMessageAsync(seqNum);
                        if (msg != null)
                        {
                            await sessionReceiver.CompleteMessageAsync(msg);
                            succeeded++;
                            RecordCompleted(msg, sid);
                        }
                    }
                    catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessageNotFound) { }
                    catch (Exception ex) { failed++; errors.Add($"Deferred seq {seqNum}: {ex.Message}"); }
                }

                // Complete active messages
                if (messages.Any(m => m.State == ServiceBusMessageState.Active))
                {
                    while (true)
                    {
                        var received = await sessionReceiver.ReceiveMessagesAsync(100, TimeSpan.FromSeconds(5));
                        if (received.Count == 0) break;

                        bool anyCompleted = false;
                        foreach (var msg in received)
                        {
                            if (!before.HasValue || msg.EnqueuedTime.UtcDateTime < before.Value)
                            {
                                await sessionReceiver.CompleteMessageAsync(msg);
                                succeeded++;
                                RecordCompleted(msg, sid);
                                anyCompleted = true;
                            }
                            else
                            {
                                await sessionReceiver.AbandonMessageAsync(msg);
                            }
                        }
                        if (!anyCompleted) break;
                    }
                }
            }
            finally
            {
                await sessionReceiver.DisposeAsync();
            }
        }

        // The Resolver recorded each purged message as Pending (or Deferred); with the message gone
        // nothing would ever settle that row. Rows that block their session, and settled rows,
        // are kept. A row that cannot be deleted is a failure; its message is still purged.
        int rowsDeleted = 0;
        foreach (var (eventId, sessionId) in completedEvents)
        {
            try
            {
                var row = await _messageStore.GetEvent(endpointId, eventId);
                if (row is null || !IsLeftByPurge(row))
                    continue;

                if (await _messageStore.RemoveMessage(eventId, sessionId, endpointId))
                {
                    rowsDeleted++;
                }
                else
                {
                    failed++;
                    errors.Add($"Stored row {eventId}: not removed");
                }
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"Stored row {eventId}: {ex.Message}");
            }
        }

        return new BulkOperationResult
        {
            Processed = succeeded + failed,
            Succeeded = succeeded,
            Failed = failed,
            Errors = errors,
            RowsDeleted = rowsDeleted,
        };
    }

    // A Pending row (other than a pending hand-off, which blocks its session) or a Deferred row
    // only ever waits for its message, so it is stranded once the purge removes that message.
    private static bool IsLeftByPurge(MessageStore.UnresolvedEvent row) =>
        row.ResolutionStatus == MessageStore.ResolutionStatus.Deferred
        || (row.ResolutionStatus == MessageStore.ResolutionStatus.Pending && !BlockedEventRules.BlocksItsSession(row));

    public async Task<int> DeleteMessagesByToPreviewAsync(string toField)
    {
        EnsureCosmosOnlyOperation(nameof(DeleteMessagesByToPreviewAsync));
        var container = _rawCosmosClient!.GetDatabase(DatabaseId).GetContainer(MessagesContainer);
        var query = new QueryDefinition("SELECT VALUE COUNT(1) FROM c WHERE c.message.To = @to")
            .WithParameter("@to", toField);

        using var iterator = container.GetItemQueryIterator<int>(query);
        int count = 0;
        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            count += response.Sum();
        }
        return count;
    }

    public async Task<BulkOperationResult> DeleteMessagesByToAsync(string toField)
    {
        EnsureCosmosOnlyOperation(nameof(DeleteMessagesByToAsync));
        var container = _rawCosmosClient!.GetDatabase(DatabaseId).GetContainer(MessagesContainer);
        var query = new QueryDefinition("SELECT * FROM c WHERE c.message.To = @to")
            .WithParameter("@to", toField);

        int succeeded = 0;
        int failed = 0;
        var errors = new List<string>();

        using var iterator = container.GetItemQueryIterator<JObject>(query);
        while (iterator.HasMoreResults)
        {
            var batch = await iterator.ReadNextAsync();
            foreach (var doc in batch)
            {
                var id = doc["id"]?.ToString();
                var eventId = doc["eventId"]?.ToString();
                if (id == null || eventId == null) continue;

                try
                {
                    await container.DeleteItemAsync<JObject>(id, new PartitionKey(eventId));
                    succeeded++;
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"{id}: {ex.Message}");
                }
            }
        }

        return new BulkOperationResult { Processed = succeeded + failed, Succeeded = succeeded, Failed = failed, Errors = errors };
    }

    public async Task<int> CountSessionBlockingEventsAsync(string endpointId, List<string> statuses) =>
        (await CountDeleteByStatusAsync(endpointId, statuses)).Kept;

    // The events a delete by status will remove: every match except those it keeps.
    public async Task<int> DeleteByStatusPreviewAsync(string endpointId, List<string> statuses) =>
        (await CountDeleteByStatusAsync(endpointId, statuses)).Deleted;

    // Splits the events among statuses into those a delete removes and those it keeps because they
    // block their session: every Failed event, and the Pending events that wait for a hand-off.
    // Each event is counted on one side only, never as a difference of two counts read at
    // different times, so an event that arrives or changes between the reads cannot shrink the
    // other side. The store counts every status but Pending; the Pending rows are read, because
    // the filter cannot tell a hand-off from a plain Pending event.
    private async Task<(int Deleted, int Kept)> CountDeleteByStatusAsync(string endpointId, List<string> statuses)
    {
        statuses = AdminStatusValidation.NormalizeDeleteStatuses(statuses);
        const string Failed = nameof(MessageStore.ResolutionStatus.Failed);
        const string Pending = nameof(MessageStore.ResolutionStatus.Pending);
        int deleted = 0;
        int kept = 0;

        var removable = statuses.Where(status => status != Failed && status != Pending).ToList();
        if (removable.Count > 0)
            deleted += await CountByStatusAsync(endpointId, removable);

        if (statuses.Contains(Failed))
            kept += await CountByStatusAsync(endpointId, new List<string> { Failed });

        if (statuses.Contains(Pending))
        {
            string? continuationToken = string.Empty;
            do
            {
                var response = await _messageStore.GetEventsByFilter(
                    new MessageStore.EventFilter { EndPointId = endpointId, ResolutionStatus = new List<string> { Pending } },
                    continuationToken, PaginationLimits.MaxPageSize);

                foreach (var ev in response.Events)
                {
                    if (BlockedEventRules.BlocksItsSession(ev)) kept++;
                    else deleted++;
                }

                continuationToken = response.ContinuationToken;
            }
            while (!string.IsNullOrEmpty(continuationToken));
        }

        return (deleted, kept);
    }

    private async Task<int> CountByStatusAsync(string endpointId, List<string> statuses) =>
        (await _messageStore.CountEventsByFilter(
            new MessageStore.EventFilter { EndPointId = endpointId, ResolutionStatus = statuses },
            DateTime.MaxValue)).Total;

    // An event that blocks its session (a failure, or a pending hand-off) is kept: deleting it
    // would leave the session blocked by an event no one can see, with nothing left to skip
    // (#288). It has to be skipped first, which releases the session; then it can go as Skipped.
    // Pending and Deferred rows use guarded TryArchiveUnresolvedEvent so a row that transitions
    // to Failed or Pending+Handoff between query and delete is kept rather than hidden (never
    // followed by unconditional RemoveMessage, which could hide a row revived in between).
    // External providers that do not implement TryArchiveUnresolvedEvent fall back to RemoveMessage
    // only on NotSupportedException.
    public async Task<BulkOperationResult> DeleteByStatusAsync(string endpointId, List<string> statuses)
    {
        statuses = AdminStatusValidation.NormalizeDeleteStatuses(statuses);
        int succeeded = 0;
        int failed = 0;
        int kept = 0;
        int changed = 0;
        var errors = new List<string>();
        string? continuationToken = string.Empty;

        do
        {
            var response = await _messageStore.GetEventsByFilter(
                new MessageStore.EventFilter { EndPointId = endpointId, ResolutionStatus = statuses },
                continuationToken, PageSize);

            foreach (var ev in response.Events)
            {
                if (BlockedEventRules.BlocksItsSession(ev))
                {
                    kept++;
                    continue;
                }

                try
                {
                    if (ev.ResolutionStatus is MessageStore.ResolutionStatus.Pending or MessageStore.ResolutionStatus.Deferred)
                    {
                        try
                        {
                            if (await _messageStore.TryArchiveUnresolvedEvent(
                                    ev.EventId, ev.SessionId!, endpointId, ev.ResolutionStatus, ev.LastMessageId, ev.UpdatedAt))
                                succeeded++;
                            else
                                changed++;
                            continue;
                        }
                        catch (NotSupportedException)
                        {
                            // External provider without conditional archive: fall back to RemoveMessage below.
                        }
                    }

                    bool removed = await _messageStore.RemoveMessage(ev.EventId, ev.SessionId!, endpointId);
                    if (removed) succeeded++;
                    else { failed++; errors.Add($"{ev.EventId}: remove returned false"); }
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"{ev.EventId}: {ex.Message}");
                }
            }

            continuationToken = response.ContinuationToken;
        }
        while (continuationToken != null);

        if (kept > 0)
        {
            failed += kept;
            errors.Add($"{kept} events were kept because each blocks its session. Skip them first " +
                "(Operations → Skip messages), then delete them as Skipped.");
        }

        if (changed > 0)
        {
            errors.Add($"{changed} {(changed == 1 ? "event was" : "events were")} changed or no longer available while deleting; look again");
        }

        return new BulkOperationResult { Processed = succeeded + failed + changed, Succeeded = succeeded, Failed = failed, Errors = errors };
    }

    // Counted by the store: the built-in providers count on the server instead of returning the
    // rows. (Cosmos DB reads only the rows in the cut's own second, projected to their dates.)
    public async Task<int> SkipMessagesPreviewAsync(string endpointId, List<string> statuses, DateTime? before)
    {
        statuses = AdminStatusValidation.NormalizeSkipStatuses(statuses);
        var counted = await _messageStore.CountEventsByFilter(
            new MessageStore.EventFilter { EndPointId = endpointId, ResolutionStatus = statuses },
            before ?? DateTime.MaxValue);
        return before.HasValue ? counted.UpdatedBefore : counted.Total;
    }

    // Recorded as the reason on each skip's audit row, so a bulk skip can be told apart from a
    // per-message one.
    private static readonly OperatorCommandContext BulkSkipCommand =
        new(OperatorChannel.WebApp, Reason: "Bulk skip from Operations");

    // Only the endpoint can clear a session's block, so each skip goes out as the same operator
    // command a per-message Skip sends: role check, claim of the row at the version read, audit
    // row, SkipRequest. The Resolver records Skipped from the endpoint's SkipResponse. Writing
    // Skipped to the store directly would leave the session blocked (#287).
    public async Task<BulkOperationResult> SkipMessagesAsync(string endpointId, List<string> statuses, DateTime? before)
    {
        statuses = AdminStatusValidation.NormalizeSkipStatuses(statuses);
        var operatorCommands = _operatorCommands
            ?? throw new InvalidOperationException($"Bulk skip needs an {nameof(IOperatorCommands)}.");

        // Read every match before skipping any: each skip archives its row, which would shift the
        // pages of a filter that is still being read.
        var eventIds = new List<string>();
        string? continuationToken = string.Empty;
        do
        {
            var response = await _messageStore.GetEventsByFilter(
                new MessageStore.EventFilter { EndPointId = endpointId, ResolutionStatus = statuses },
                continuationToken, PageSize);

            eventIds.AddRange(response.Events
                .Where(ev => !before.HasValue || ev.UpdatedAt < before.Value)
                .Select(ev => ev.EventId));

            continuationToken = response.ContinuationToken;
        }
        while (continuationToken != null);

        int succeeded = 0;
        int failed = 0;
        var errors = new List<string>();

        foreach (var eventId in eventIds)
        {
            // One row's store or Service Bus failure is that row's, not the batch's.
            OperatorCommandResult result;
            try
            {
                var lookup = await operatorCommands.FindCurrentAsync(endpointId, eventId);
                var target = lookup.Target;

                // Resolved or skipped by someone else since it was read: nothing left to do.
                if (lookup.Status == OperatorCommandStatus.NotFound)
                    continue;

                if (target == null)
                {
                    failed++;
                    errors.Add($"{eventId}: {lookup.Status}");
                    continue;
                }

                // A row that moved on since it was read (a newer attempt, another status) is no
                // longer one the operator asked to skip.
                if (!statuses.Contains(target.Row.ResolutionStatus.ToString())
                    || (before.HasValue && target.Row.UpdatedAt >= before.Value))
                {
                    continue;
                }

                result = await operatorCommands.SkipAsync(target, BulkSkipCommand);
            }
            catch (Exception ex)
            {
                LogBulkSkipFailed(ex, eventId, endpointId);
                failed++;
                errors.Add($"{eventId}: {ex.Message}");
                continue;
            }

            if (result.Status == OperatorCommandStatus.Accepted)
            {
                succeeded++;
                continue;
            }

            failed++;

            // These refuse every row alike, so stop instead of repeating the refusal per row.
            if (result.Status is OperatorCommandStatus.AuditUnavailable or OperatorCommandStatus.Forbidden)
            {
                errors.Add($"Stopped after {succeeded} of {eventIds.Count} events: {DescribeSkipRefusal(result)}");
                break;
            }

            errors.Add($"{eventId}: {DescribeSkipRefusal(result)}");
        }

        return new BulkOperationResult { Processed = succeeded + failed, Succeeded = succeeded, Failed = failed, Errors = errors };
    }

    private static string DescribeSkipRefusal(OperatorCommandResult result) => result.Detail ?? result.Status switch
    {
        OperatorCommandStatus.Stale => "changed while the skip ran, so it was not skipped",
        OperatorCommandStatus.Forbidden => "skipping needs the Contributor role on this endpoint",
        _ => result.Status.ToString(),
    };

    public async Task<BulkOperationResult> DeleteAllEventsAsync(string endpointId)
    {
        var steps = new List<OperationStepResult>();

        // Service Bus first: once the backlog is gone nothing still queued can land in
        // storage again after the purge below. A failed step doesn't stop the rest — the
        // operator asked for everything gone, and the result gives each step's outcome.
        foreach (var subscriptionName in new[] { endpointId, CoreConstants.DeferredSubscriptionName })
        {
            steps.Add(await RunDeleteAllStepAsync(endpointId, $"Subscription {endpointId}/{subscriptionName}", async () =>
            {
                var recreated = await _subscriptionAdmin.RecreateSubscriptionAsync(endpointId, subscriptionName);
                return (recreated.Succeeded, DescribeRecreate(recreated));
            }));
        }

        steps.Add(await RunDeleteAllStepAsync(endpointId, "Stored events", async () =>
        {
            if (await _messageStore.PurgeMessages(endpointId))
                return (true, "Deleted.");

            // False says only that the purge removed nothing. That is an endpoint with nothing
            // stored, which is already wiped, or the Cosmos DB provider, which answers false
            // instead of throwing when a delete fails. What is still stored tells them apart.
            var remaining = await CountStoredEventsAsync(endpointId);
            var scope = _capabilities.SupportsCrossAccountCopy ? ", counting archived ones" : "";
            return remaining == 0
                ? (true, "Nothing left to delete.")
                : (false, $"The store still holds {remaining} of the endpoint's events{scope} (see logs).");
        }));

        steps.Add(await RunDeleteAllStepAsync(endpointId, "Message history", async () =>
        {
            var deleted = await _messageStore.PurgeStoredMessages(endpointId);
            return (true, deleted switch
            {
                0 => "Nothing to delete.",
                1 => "1 record deleted.",
                _ => $"{deleted} records deleted.",
            });
        }));

        var succeeded = steps.Count(step => step.Succeeded);
        return new BulkOperationResult
        {
            Processed = steps.Count,
            Succeeded = succeeded,
            Failed = steps.Count - succeeded,
            Errors = steps.Where(step => !step.Succeeded).Select(step => $"{step.Name}: {step.Detail}").ToList(),
            Steps = steps,
        };
    }

    // The store's own count leaves archived events out. With Cosmos DB the endpoint's container is
    // counted instead, because a failed purge can leave only those behind. The other built-in
    // providers throw when a purge fails.
    private async Task<int> CountStoredEventsAsync(string endpointId)
    {
        // Only the Cosmos DB provider supports the copy.
        if (!_capabilities.SupportsCrossAccountCopy)
        {
            return (await _messageStore.CountEventsByFilter(
                new MessageStore.EventFilter { EndPointId = endpointId }, DateTime.MaxValue)).Total;
        }

        if (_rawCosmosClient is null)
            throw new InvalidOperationException("The store deleted nothing, and what is left can't be checked without a registered CosmosClient.");

        // The store refuses these ids too: their containers hold its own data.
        MessageStore.CosmosContainerDefaults.EnsureNotReservedEndpointId(endpointId);

        using var iterator = _rawCosmosClient.GetDatabase(DatabaseId).GetContainer(endpointId)
            .GetItemQueryIterator<int>(new QueryDefinition("SELECT VALUE COUNT(1) FROM c"));
        var count = 0;
        while (iterator.HasMoreResults)
            count += (await iterator.ReadNextAsync()).Sum();
        return count;
    }

    private async Task<OperationStepResult> RunDeleteAllStepAsync(
        string endpointId, string name, Func<Task<(bool Succeeded, string Detail)>> step)
    {
        try
        {
            var (succeeded, detail) = await step();
            return new OperationStepResult { Name = name, Succeeded = succeeded, Detail = detail };
        }
        catch (Exception ex)
        {
            LogDeleteAllEventsFailed(ex, endpointId);
            return new OperationStepResult { Name = name, Succeeded = false, Detail = ex.Message };
        }
    }

    // A failed rebuild gives its cause in Errors, which Message may or may not repeat.
    private static string DescribeRecreate(SubscriptionActionResult recreated) =>
        string.Join(" ", new[] { recreated.Message }
            .Concat(recreated.Errors ?? Enumerable.Empty<string>())
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Distinct());
}
