using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services.Operations;
using CoreConstants = NimBus.Core.Messages.Constants;

namespace NimBus.WebApp.Services;

// Resubmit / dead-letter recovery / deferred reprocessing — operations that
// move messages out of a Failed / DeadLettered state and back into the
// processing pipeline. Read-only previews live next to their executing twins.
public partial class AdminService
{
    public async Task<BulkResubmitPreview> PreviewFailedMessagesAsync(string endpointId)
    {
        // One server-side count: the preview needs only the two numbers, not the rows.
        var cutoff = DateTime.UtcNow.AddMinutes(-AgeThresholdMinutes);
        var count = await _messageStore.CountEventsByFilter(
            new MessageStore.EventFilter
            {
                EndPointId = endpointId,
                ResolutionStatus = new List<string> { MessageStore.ResolutionStatus.Failed.ToString() }
            },
            cutoff);

        return new BulkResubmitPreview
        {
            TotalFailedCount = count.Total,
            EligibleCount = count.UpdatedBefore,
            AgeThresholdMinutes = AgeThresholdMinutes
        };
    }

    // Recorded as the reason on each resubmit's audit row, so a bulk resubmit can be told apart
    // from a per-message one.
    private static readonly OperatorCommandContext BulkResubmitCommand =
        new(OperatorChannel.WebApp, Reason: "Bulk resubmit from Operations");

    private const string ChangedSinceSelection = "changed since selection";

    public async Task<BulkOperationResult> BulkResubmitFailedAsync(string endpointId, CancellationToken cancellationToken = default)
    {
        var operatorCommands = _operatorCommands
            ?? throw new InvalidOperationException($"Bulk resubmit needs an {nameof(IOperatorCommands)}.");

        var cutoff = DateTime.UtcNow.AddMinutes(-AgeThresholdMinutes);

        // Select every eligible row, with the version it has now, before resubmitting any:
        // archiving shifts offset-paged stores, which would skip rows past the first page (P7a).
        // GetFailedEventsAcrossEndpoints leaves out archived rows on every provider, which the
        // Cosmos DB filter search does not (P7b): an archived row would read as changed below.
        var selected = new List<(string EventId, OperatorMessageVersion Version)>();
        string? continuationToken = null;
        do
        {
            if (cancellationToken.IsCancellationRequested)
                return new BulkOperationResult { Processed = 0, Succeeded = 0, Failed = 0, Errors = new List<string>() };

            var response = await _messageStore.GetFailedEventsAcrossEndpoints(
                new MessageStore.EventFilter
                {
                    ResolutionStatus = new List<string> { MessageStore.ResolutionStatus.Failed.ToString() }
                },
                new[] { endpointId }, continuationToken, PageSize);

            selected.AddRange(response.Events
                .Where(ev => ev.UpdatedAt < cutoff)
                .Select(ev => (ev.EventId, OperatorMessageVersion.From(ev))));

            continuationToken = response.ContinuationToken;
        }
        while (!string.IsNullOrEmpty(continuationToken));

        int succeeded = 0;
        int failed = 0;
        int stopRecorded = 0;
        var errors = new ConcurrentBag<string>();

        // Per-event work is independent across distinct EventIds. Parallelize with a small
        // concurrency cap so storage + Service Bus don't see a thundering herd. The request token
        // and a fatal refusal stop rows from starting; once a row starts, nothing cancels it, so
        // a started row always ends with its audit row and its count.
        const int ResubmitConcurrency = 5;
        using var gate = new SemaphoreSlim(ResubmitConcurrency);
        using var stopCts = new CancellationTokenSource();
        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(stopCts.Token, cancellationToken);

        void Fail(string eventId, string detail)
        {
            Interlocked.Increment(ref failed);
            errors.Add($"{eventId}: {detail}");
        }

        await Task.WhenAll(selected.Select(async row =>
        {
            var eventId = row.EventId;
            try
            {
                await gate.WaitAsync(startCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                // The request token is checked directly as well: CancelAsync marks it cancelled at
                // once but cancels the linked startCts later, from a callback, and rows that start
                // in between would ignore the request.
                if (startCts.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                    return;

                // The row has started: from here on it runs to the end and is counted.
                var lookup = await operatorCommands.FindCurrentAsync(endpointId, eventId);

                // Gone, resolved, retried or otherwise moved on since selection: not this run's
                // to resubmit, and not to be archived over its newer state.
                if (lookup.Status is OperatorCommandStatus.NotFound or OperatorCommandStatus.Stale
                    || (lookup.Target is { } current && !current.Version.Equals(row.Version)))
                {
                    Fail(eventId, ChangedSinceSelection);
                    return;
                }

                if (lookup.Target is not { } target)
                {
                    Fail(eventId, lookup.Status.ToString());
                    return;
                }

                if (!await HasReplayablePayloadAsync(target))
                {
                    Fail(eventId, "no event content");
                    return;
                }

                var result = await operatorCommands.ResubmitAsync(target, BulkResubmitCommand);

                switch (result.Status)
                {
                    case OperatorCommandStatus.Accepted:
                        Interlocked.Increment(ref succeeded);
                        return;

                    // Changed between the lookup and the coordinator's guarded claim.
                    case OperatorCommandStatus.Stale:
                        Fail(eventId, ChangedSinceSelection);
                        return;

                    // These refuse every row alike, so stop instead of repeating the refusal per row.
                    case OperatorCommandStatus.AuditUnavailable or OperatorCommandStatus.Forbidden:
                        await stopCts.CancelAsync();
                        Interlocked.Increment(ref failed);
                        if (Interlocked.Exchange(ref stopRecorded, 1) == 0)
                            errors.Add($"Stopped after {Volatile.Read(ref succeeded)} of {selected.Count} events: {DescribeResubmitRefusal(result)}");
                        return;

                    default:
                        Fail(eventId, DescribeResubmitRefusal(result));
                        return;
                }
            }
            catch (Exception ex)
            {
                LogResubmitFailed(ex, eventId);
                Fail(eventId, ex.Message);
            }
            finally
            {
                gate.Release();
            }
        }));

        return new BulkOperationResult
        {
            Processed = succeeded + failed,
            Succeeded = succeeded,
            Failed = failed,
            Errors = errors.ToList()
        };
    }

    // Whether ResubmitAsync has a payload to replay for the target: the latest request message
    // with event JSON, otherwise the latest PendingHandoffResponse with event JSON, otherwise the
    // target message's own. Only messages recorded under the target endpoint count.
    private async Task<bool> HasReplayablePayloadAsync(OperatorCommandTarget target)
    {
        if (!string.IsNullOrEmpty(await OperatorCommandCoordinator.StoredPayloadAsync(_messageStore, target)))
            return true;

        var history = await _messageStore.GetEventHistory(target.EventId);
        return history.Any(m => OperatorCommandCoordinator.IsRecordedUnder(m, target.EndpointId)
            && m.MessageType == NimBus.Core.Messages.MessageType.PendingHandoffResponse
            && !string.IsNullOrEmpty(m.MessageContent?.EventContent?.EventJson));
    }

    private static string DescribeResubmitRefusal(OperatorCommandResult result) => result.Detail ?? result.Status switch
    {
        OperatorCommandStatus.Forbidden => "resubmitting needs the Contributor role on this endpoint",
        _ => result.Status.ToString(),
    };

    public async Task<int> GetDeadLetteredCountAsync(string endpointId)
    {
        var stateCount = await _messageStore.DownloadEndpointStateCount(endpointId);
        return stateCount.DeadletterCount;
    }

    public async Task<DeadLetterQueueCounts?> GetDeadLetterQueueCountsAsync(string endpointId)
    {
        var eventIds = (await GetDeadLetteredEventsAsync(endpointId)).Select(ev => ev.EventId).ToHashSet(StringComparer.Ordinal);
        try
        {
            var runtime = await _sbAdmin.GetSubscriptionRuntimePropertiesAsync(endpointId, endpointId);
            int matching = 0;
            if (eventIds.Count > 0)
            {
                var receiver = CreateDeadLetterReceiver(endpointId);
                await using (receiver)
                {
                    matching = (await SubscriptionAdminService.PeekMatchingAsync(
                        receiver, message => IsDeadLetterOf(message, eventIds))).Count;
                }
            }

            return new DeadLetterQueueCounts(runtime.Value.DeadLetterMessageCount, matching);
        }
        catch (Exception ex)
        {
            LogDeadLetterQueueCountFailed(ex, endpointId);
            return null;
        }
    }

    // A DeadLettered row stands for a message the endpoint dead-lettered on its own subscription.
    // Deleting the row alone left the message in that subscription's dead-letter queue, which
    // Service Bus never empties on its own (#286). Complete the rows' messages first, matched on
    // EventId, then delete only the rows whose messages are verifiably gone: a row whose message
    // is still queued stays, so a rerun finds both. A queue message that matches no row is left
    // alone: it may be one NimBus never showed as dead-lettered, and Admin → Subscriptions →
    // Purge dead letters is the action that removes it.
    public async Task<BulkOperationResult> DeleteDeadLetteredAsync(string endpointId)
    {
        int processed = 0;
        int succeeded = 0;
        int failed = 0;
        var errors = new List<string>();

        // Read every row before deleting any: each delete moves a row out of the filter.
        var events = await GetDeadLetteredEventsAsync(endpointId);
        if (events.Count == 0)
            return new BulkOperationResult { Processed = 0, Succeeded = 0, Failed = 0, Errors = errors };

        var eventIds = events.Select(ev => ev.EventId).ToHashSet(StringComparer.Ordinal);
        int removedFromQueue = 0;
        HashSet<string> stillQueued;
        try
        {
            var receiver = CreateDeadLetterReceiver(endpointId);
            await using (receiver)
            {
                await SubscriptionAdminService.CompleteMatchingAsync(
                    receiver, message => IsDeadLetterOf(message, eventIds), () => removedFromQueue++);

                // The scan ends at an empty receive, which Service Bus can return while messages
                // are still waiting. Peek for what is left before deleting any row.
                stillQueued = (await SubscriptionAdminService.PeekMatchingAsync(
                        receiver, message => IsDeadLetterOf(message, eventIds)))
                    .Select(message => EventIdOf(message)!)
                    .ToHashSet(StringComparer.Ordinal);
            }
        }
        catch (Exception ex)
        {
            LogRemoveDeadLettersFailed(ex, endpointId);
            errors.Add($"Removing the dead-lettered messages from the dead-letter queue of {endpointId}/{endpointId} " +
                $"failed after {removedFromQueue}: {ex.Message} The stored dead-lettered events were kept, so this can be run again.");
            return new BulkOperationResult { Processed = removedFromQueue + 1, Succeeded = removedFromQueue, Failed = 1, Errors = errors };
        }

        processed = removedFromQueue;
        succeeded = removedFromQueue;

        foreach (var ev in events)
        {
            processed++;

            if (stillQueued.Contains(ev.EventId))
            {
                failed++;
                continue;
            }

            try
            {
                bool removed = await _messageStore.RemoveMessage(ev.EventId, ev.SessionId!, endpointId);
                if (removed)
                    succeeded++;
                else
                {
                    failed++;
                    errors.Add($"{ev.EventId}: remove returned false");
                }
            }
            catch (Exception ex)
            {
                LogDeleteDeadLetteredFailed(ex, ev.EventId);
                failed++;
                errors.Add($"{ev.EventId}: {ex.Message}");
            }
        }

        if (stillQueued.Count > 0)
        {
            errors.Add($"{stillQueued.Count} dead-lettered events were kept because their messages are still in the " +
                "dead-letter queue. Run this again to finish them.");
        }

        return new BulkOperationResult
        {
            Processed = processed,
            Succeeded = succeeded,
            Failed = failed,
            Errors = errors
        };
    }

    private async Task<List<MessageStore.UnresolvedEvent>> GetDeadLetteredEventsAsync(string endpointId)
    {
        var events = new List<MessageStore.UnresolvedEvent>();
        string? continuationToken = string.Empty;
        do
        {
            var response = await _messageStore.GetEventsByFilter(
                new MessageStore.EventFilter
                {
                    EndPointId = endpointId,
                    ResolutionStatus = new List<string> { MessageStore.ResolutionStatus.DeadLettered.ToString() }
                },
                continuationToken, PageSize);
            events.AddRange(response.Events);
            continuationToken = response.ContinuationToken;
        }
        while (continuationToken != null);

        return events;
    }

    private ServiceBusReceiver CreateDeadLetterReceiver(string endpointId) =>
        _sbClient.CreateReceiver(endpointId, endpointId, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });

    // Every NimBus message carries its event's id as the EventId application property, and
    // dead-lettering keeps the application properties.
    private static string? EventIdOf(ServiceBusReceivedMessage message) =>
        message.ApplicationProperties.TryGetValue(NimBus.Core.Messages.UserPropertyName.EventId.ToString(), out var value)
            ? value as string
            : null;

    private static bool IsDeadLetterOf(ServiceBusReceivedMessage message, HashSet<string> eventIds) =>
        EventIdOf(message) is { } eventId && eventIds.Contains(eventId);

    public async Task<DeferredReprocessResult> ReprocessDeferredAsync(string endpointId, string sessionId)
    {
        var result = new DeferredReprocessResult
        {
            SessionId = sessionId,
            Errors = new List<string>()
        };

        // Step 1: Clear session state
        try
        {
            ServiceBusSessionReceiver receiver;
            try
            {
                receiver = await _sbClient.AcceptSessionAsync(endpointId, endpointId, sessionId);
            }
            catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.SessionCannotBeLocked)
            {
                // Another receiver holds the session, so its state was not cleared; a drain
                // requested now would replay behind a block that is still in place.
                LogClearSessionStateFailedForEndpoint(ex, sessionId, endpointId);
                result.Errors.Add(SessionBusyError);
                return result;
            }

            await using (receiver)
            {
                // Reset the block, keeping the replay position: events that arrive before
                // the replays this reprocess requests must still park behind them.
                await ClearSessionState(receiver, state => state.ClearForReprocess());
                result.SessionStateCleared = true;
            }
        }
        catch (Exception ex)
        {
            LogClearSessionStateFailedForEndpoint(ex, sessionId, endpointId);
            result.Errors.Add($"Clear session state: {ex.Message}");
        }

        // Step 2: Send ProcessDeferredRequest to DeferredProcessor subscription
        try
        {
            var message = NimBus.ServiceBus.MessageHelper.ToServiceBusMessage(new NimBus.Core.Messages.Message
            {
                To = CoreConstants.DeferredProcessorId,
                SessionId = sessionId,
                MessageType = NimBus.Core.Messages.MessageType.ProcessDeferredRequest,
                MessageContent = new NimBus.Core.Messages.MessageContent(),
                CorrelationId = Guid.NewGuid().ToString(),
            });

            await SendAsync(endpointId, message);
            result.ProcessRequestSent = true;
        }
        catch (Exception ex)
        {
            LogSendProcessDeferredRequestFailed(ex, sessionId, endpointId);
            result.Errors.Add($"Send ProcessDeferredRequest: {ex.Message}");
        }

        return result;
    }
}
