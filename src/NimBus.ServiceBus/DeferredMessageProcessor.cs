using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NimBus.Core.Diagnostics;
using NimBus.Core.Messages;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NimBus.ServiceBus;

/// <summary>
/// Processes deferred messages from the session-enabled deferred subscription. The senders that
/// republish replays are cached per topic for the processor's lifetime and disposed in
/// <see cref="DisposeAsync"/>; the <see cref="ServiceBusClient"/> it was given is not disposed.
/// </summary>
public partial class DeferredMessageProcessor : IDeferredMessageProcessor, IAsyncDisposable, IDisposable
{
    private readonly ServiceBusClient _serviceBusClient;
    private readonly ServiceBusSenderCache _senders;
    private volatile bool _disposed;
    private readonly string _deferredSubscriptionName;
    private readonly ILogger _logger;
    private const int BatchSize = 100;

    // A session receiver, unlike a session processor, never renews its session lock, and the
    // Deferred subscription's lock is 30 s. The drain renews the lock once less than this is
    // left, which covers the 5 s receive wait and a replay's send and completion.
    private static readonly TimeSpan SessionLockRenewalMargin = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Creates a processor that writes no logs.
    /// </summary>
    /// <param name="serviceBusClient">Client that accepts the deferred session and republishes replays; not disposed by the processor.</param>
    /// <param name="deferredSubscriptionName">The session-enabled parking subscription; defaults to <c>Deferred</c> (<see cref="NimBus.Core.Messages.Constants.DeferredSubscriptionName"/>).</param>
    public DeferredMessageProcessor(ServiceBusClient serviceBusClient, string? deferredSubscriptionName = null)
        : this(serviceBusClient, deferredSubscriptionName, null)
    {
    }

    /// <summary>
    /// Creates a processor that logs to <paramref name="logger"/>, such as the Error written
    /// when a session stays locked by another receiver through every drain retry.
    /// </summary>
    /// <param name="serviceBusClient">Client that accepts the deferred session and republishes replays; not disposed by the processor.</param>
    /// <param name="deferredSubscriptionName">The session-enabled parking subscription; defaults to <c>Deferred</c> (<see cref="NimBus.Core.Messages.Constants.DeferredSubscriptionName"/>).</param>
    /// <param name="logger">Logger; <see langword="null"/> writes no logs.</param>
    public DeferredMessageProcessor(ServiceBusClient serviceBusClient, string? deferredSubscriptionName, ILogger? logger)
    {
        _serviceBusClient = serviceBusClient ?? throw new ArgumentNullException(nameof(serviceBusClient));
        _senders = new ServiceBusSenderCache(_serviceBusClient);
        _deferredSubscriptionName = deferredSubscriptionName ?? Constants.DeferredSubscriptionName;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Disposes the cached republish senders. Calling it again does nothing; a drain started
    /// afterwards throws <see cref="ObjectDisposedException"/>.
    /// </summary>
    /// <returns>A task that completes once the senders are disposed.</returns>
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await _senders.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Synchronous counterpart of <see cref="DisposeAsync"/>, for containers disposed
    /// synchronously; it blocks until the senders are closed.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        _senders.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Processes all deferred messages for the specified session.
    /// Messages are retrieved from the session-enabled deferred subscription using AcceptSessionAsync,
    /// sorted by DeferralSequence, and re-published to the main topic for normal processing,
    /// keeping DeferralSequence so the endpoint recognises each replay.
    /// The drain stops early when the endpoint parks one of its replays again, because the
    /// session is blocked again; that copy and everything after it stay parked for the next
    /// unblock.
    /// <para>When another receiver holds the session, nothing is replayed: a retry trigger is
    /// scheduled as for <see cref="DrainDeferredSessionAsync"/> with no retries carried, and the
    /// method returns normally.</para>
    /// </summary>
    public Task ProcessDeferredMessagesAsync(string sessionId, string topicName, CancellationToken cancellationToken = default) =>
        DrainDeferredSessionAsync(sessionId, topicName, 0, cancellationToken);

    /// <summary>
    /// Drains the session like <see cref="ProcessDeferredMessagesAsync"/>. When another receiver
    /// holds the session (<see cref="ServiceBusFailureReason.SessionCannotBeLocked"/>), nothing
    /// is replayed: below <see cref="DeferredDrainRetry.MaxRetries"/> a new drain trigger for
    /// the session is scheduled on <paramref name="topicName"/>
    /// <see cref="DeferredDrainRetry.RetryDelay"/> later, carrying
    /// <paramref name="contendedRetries"/> + 1, and <see cref="DeferredDrainOutcome.RetryScheduled"/>
    /// is returned; at the bound one Error is logged and <see cref="DeferredDrainOutcome.SessionBusy"/>
    /// is returned. If scheduling the retry fails, the exception propagates so the current
    /// trigger is redelivered rather than completed.
    /// </summary>
    /// <param name="sessionId">The session ID to process deferred messages for.</param>
    /// <param name="topicName">The endpoint topic to re-publish messages to.</param>
    /// <param name="contendedRetries">Retries the current trigger already carries; 0 for a first attempt.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether the session was drained, a retry was scheduled, or the retries ran out.</returns>
    public async Task<DeferredDrainOutcome> DrainDeferredSessionAsync(
        string sessionId,
        string topicName,
        int contendedRetries,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(sessionId))
            throw new ArgumentException("Session ID is required", nameof(sessionId));
        if (string.IsNullOrEmpty(topicName))
            throw new ArgumentException("Topic name is required", nameof(topicName));
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var replaySpan = NimBusActivitySources.DeferredProcessor.StartActivity(
            "NimBus.DeferredProcessor.Replay", ActivityKind.Internal);
        if (replaySpan is not null)
        {
            replaySpan.SetTag(MessagingAttributes.NimBusEndpoint, topicName);
            replaySpan.SetTag(MessagingAttributes.NimBusSessionKey, sessionId);
        }

        int totalReplayed = 0;
        try
        {
            ServiceBusSessionReceiver receiver;
            try
            {
                // Accept the specific session - only receives messages for this sessionId
                receiver = await _serviceBusClient.AcceptSessionAsync(topicName, _deferredSubscriptionName, sessionId, cancellationToken: cancellationToken);
            }
            catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.SessionCannotBeLocked)
            {
                // Another receiver holds the session lock (an empty session can be accepted, so
                // this does not mean nothing is parked): typically a drain on another replica
                // that is finishing. A message parked after its last receive would stay parked,
                // so the drain is retried by a scheduled trigger rather than waited for here,
                // which would hold the trigger processor's only slot.
                var outcome = await HandleSessionHeldElsewhereAsync(sessionId, topicName, contendedRetries, cancellationToken)
                    .ConfigureAwait(false);
                if (outcome == DeferredDrainOutcome.RetryScheduled)
                    replaySpan?.SetStatus(ActivityStatusCode.Ok);
                else
                    replaySpan?.SetStatus(ActivityStatusCode.Error, DeferredDrainRetry.SessionBusyReason);
                return outcome;
            }

            await using (receiver)
            {
                // Cached for the processor's lifetime: a drain no longer attaches its own link.
                var sender = _senders.GetSender(topicName);
                try
                {
                    // MessageIds of this drain's replays. A parked message whose ParentMessageId
                    // is one of them is a replay the endpoint parked again.
                    var replayedMessageIds = new HashSet<string>(StringComparer.Ordinal);
                    var sessionBlockedAgain = false;

                    // Receive messages in batches until we've processed all messages for this session
                    while (!sessionBlockedAgain && !cancellationToken.IsCancellationRequested)
                    {
                        await RenewSessionLockIfExpiringAsync(receiver, topicName, sessionId, cancellationToken);
                        var messages = await receiver.ReceiveMessagesAsync(BatchSize, TimeSpan.FromSeconds(5), cancellationToken);
                        if (messages == null || messages.Count == 0)
                            break;

                        // Sort by DeferralSequence to ensure FIFO ordering
                        var orderedMessages = messages.OrderBy(m => GetDeferralSequence(m)).ToList();

                        var batchTimestamp = Stopwatch.GetTimestamp();
                        var batchReplayed = 0;

                        for (var i = 0; i < orderedMessages.Count; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var message = orderedMessages[i];
                            await RenewSessionLockIfExpiringAsync(receiver, topicName, sessionId, cancellationToken);

                            if (IsReplayParkedAgain(message, replayedMessageIds))
                            {
                                // A replay failed or handed off, so the session is blocked again and
                                // the endpoint parks every later replay straight back here. Draining
                                // on would replay the same messages in a tight loop until the block
                                // clears. Leave this copy and everything after it for the next unblock.
                                for (var j = i; j < orderedMessages.Count; j++)
                                    await receiver.AbandonMessageAsync(orderedMessages[j], cancellationToken: cancellationToken);

                                sessionBlockedAgain = true;
                                LogDeferredDrainStoppedSessionReblocked(_logger, topicName, sessionId, totalReplayed + batchReplayed, orderedMessages.Count - i);
                                break;
                            }

                            // Re-publish to main topic for normal processing
                            var republishedMessage = CreateRepublishedMessage(message, sessionId, topicName);
                            replayedMessageIds.Add(republishedMessage.MessageId);
                            await sender.SendMessageAsync(republishedMessage, cancellationToken);

                            // Complete the deferred message
                            await receiver.CompleteMessageAsync(message, cancellationToken);
                            batchReplayed++;
                        }

                        if (batchReplayed > 0)
                        {
                            var batchElapsedMs = Stopwatch.GetElapsedTime(batchTimestamp).TotalMilliseconds;
                            var endpointTag = BuildEndpointTag(topicName);
                            NimBusMeters.DeferredReplayed.Add(batchReplayed, endpointTag);
                            NimBusMeters.DeferredReplayDuration.Record(batchElapsedMs, endpointTag);
                            totalReplayed += batchReplayed;
                        }

                        // A short receive does not mean the session is drained: the SDK
                        // can return a partial batch while more messages are available.
                        // Keep receiving until an empty batch confirms the drain is done.
                    }
                }
                catch (ServiceBusException ex) when (ex.IsTransient)
                {
                    LogDeferredDrainTransientError(_logger, ex, topicName, sessionId, totalReplayed);
                    throw new Core.Messages.Exceptions.TransientException("Transient error processing deferred messages", ex);
                }
            }

            if (totalReplayed > 0)
            {
                LogDeferredDrainCompleted(_logger, topicName, sessionId, totalReplayed);
            }
            else
            {
                LogDeferredDrainEmpty(_logger, topicName, sessionId);
            }

            replaySpan?.SetStatus(ActivityStatusCode.Ok);
            return DeferredDrainOutcome.Drained;
        }
        catch (Exception ex) when (replaySpan is not null)
        {
            replaySpan.SetStatus(ActivityStatusCode.Error, ex.Message);
            replaySpan.SetTag(MessagingAttributes.ErrorType, ex.GetType().FullName);
            throw;
        }
        finally
        {
            replaySpan?.SetTag(MessagingAttributes.NimBusDeferredBatchSize, totalReplayed);
        }
    }

    private async Task<DeferredDrainOutcome> HandleSessionHeldElsewhereAsync(
        string sessionId, string topicName, int contendedRetries, CancellationToken cancellationToken)
    {
        var retries = Math.Max(contendedRetries, 0);
        if (retries >= DeferredDrainRetry.MaxRetries)
        {
            LogDeferredSessionBusy(_logger, topicName, sessionId, retries);
            return DeferredDrainOutcome.SessionBusy;
        }

        // Scheduled before the current trigger is settled: if this throws, the trigger is
        // abandoned and redelivered, so a drain may repeat but is never lost.
        var retry = MessageHelper.ToServiceBusMessage(new Message
        {
            To = Constants.DeferredProcessorId,
            SessionId = sessionId,
            MessageType = MessageType.ProcessDeferredRequest,
            MessageContent = new MessageContent(),
            CorrelationId = Guid.NewGuid().ToString(),
        });
        retry.ApplicationProperties[DeferredDrainRetry.RetryCountPropertyName] = retries + 1;
        await _senders.GetSender(topicName)
            .ScheduleMessageAsync(retry, DateTimeOffset.UtcNow + DeferredDrainRetry.RetryDelay, cancellationToken)
            .ConfigureAwait(false);
        LogDeferredDrainRetryScheduled(_logger, topicName, sessionId, retries + 1, DeferredDrainRetry.MaxRetries);
        return DeferredDrainOutcome.RetryScheduled;
    }

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Error,
        EventName = "DeferredSessionBusy",
        Message = "Deferred drain for endpoint {Endpoint}, session {SessionId} gave up after {Retries} retries: another receiver held the Deferred session throughout. The trigger is dead-lettered as DeferredSessionBusy; messages parked for the session stay parked until the next drain.")]
    private static partial void LogDeferredSessionBusy(ILogger logger, string endpoint, string sessionId, int retries);

    // Without renewal a drain that outlasts the lock fails partway with SessionLockLost, and a
    // lock lost between a replay's send and its completion gets that message replayed twice.
    private async Task RenewSessionLockIfExpiringAsync(ServiceBusSessionReceiver receiver, string topicName, string sessionId, CancellationToken cancellationToken)
    {
        if (receiver.SessionLockedUntil - DateTimeOffset.UtcNow <= SessionLockRenewalMargin)
        {
            await receiver.RenewSessionLockAsync(cancellationToken);
            LogDeferredSessionLockRenewed(_logger, topicName, sessionId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deferred drain completed for endpoint {EndpointId}, session {SessionId}: replayed {Count} message(s).")]
    private static partial void LogDeferredDrainCompleted(ILogger logger, string endpointId, string sessionId, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deferred drain found no parked messages for endpoint {EndpointId}, session {SessionId}.")]
    private static partial void LogDeferredDrainEmpty(ILogger logger, string endpointId, string sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deferred drain stopped early for endpoint {EndpointId}, session {SessionId} because a replay re-blocked the session (Replayed:{ReplayedCount}, Abandoned:{AbandonedCount}).")]
    private static partial void LogDeferredDrainStoppedSessionReblocked(ILogger logger, string endpointId, string sessionId, int replayedCount, int abandonedCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deferred session held by another receiver for endpoint {EndpointId}, session {SessionId}; scheduled retry {Attempt}/{MaxAttempts}.")]
    private static partial void LogDeferredDrainRetryScheduled(ILogger logger, string endpointId, string sessionId, int attempt, int maxAttempts);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Renewed Deferred session lock for endpoint {EndpointId}, session {SessionId}.")]
    private static partial void LogDeferredSessionLockRenewed(ILogger logger, string endpointId, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transient Service Bus failure during deferred drain for endpoint {EndpointId}, session {SessionId} after replaying {ReplayedCount} message(s).")]
    private static partial void LogDeferredDrainTransientError(ILogger logger, Exception exception, string endpointId, string sessionId, int replayedCount);

    private static KeyValuePair<string, object?>[] BuildEndpointTag(string endpoint) =>
        new[] { new KeyValuePair<string, object?>(MessagingAttributes.NimBusEndpoint, endpoint) };

    private static int GetDeferralSequence(ServiceBusReceivedMessage message)
    {
        if (message.ApplicationProperties.TryGetValue(UserPropertyName.DeferralSequence.ToString(), out var value))
        {
            if (value is int intValue)
                return intValue;
            if (int.TryParse(value?.ToString(), out var parsed))
                return parsed;
        }
        return 0;
    }

    // Only a replay the endpoint parked again carries one of this drain's replay ids: the
    // endpoint stamps the id of the delivery it parks as the parked copy's ParentMessageId.
    private static bool IsReplayParkedAgain(ServiceBusReceivedMessage message, HashSet<string> replayedMessageIds) =>
        message.ApplicationProperties.TryGetValue(UserPropertyName.ParentMessageId.ToString(), out var parentMessageId)
        && parentMessageId?.ToString() is { } id
        && replayedMessageIds.Contains(id);

    private static Azure.Messaging.ServiceBus.ServiceBusMessage CreateRepublishedMessage(ServiceBusReceivedMessage deferredMessage, string sessionId, string topicName)
    {
        var result = new Azure.Messaging.ServiceBus.ServiceBusMessage(deferredMessage.Body)
        {
            // Our own id instead of the broker's, so the drain can recognise this replay if
            // the endpoint parks it again (see IsReplayParkedAgain).
            MessageId = Guid.NewGuid().ToString(),
        };

        // Copy all application properties except OriginalSessionId, which the Deferred
        // subscription's filter matches on. DeferralSequence stays: it marks the delivery as
        // a replay, so the endpoint lets it through while newer events wait behind it.
        // We also drop "To" because the inbound deferred message's To is "Deferred"
        // (set by SendToDeferredSubscription so the message routes to the Deferred
        // subscription on the topic). Re-using that value would route the republish
        // back into the Deferred subscription instead of the main endpoint.
        foreach (var prop in deferredMessage.ApplicationProperties)
        {
            if (prop.Key != UserPropertyName.OriginalSessionId.ToString() &&
                prop.Key != UserPropertyName.To.ToString())
            {
                result.ApplicationProperties[prop.Key] = prop.Value;
            }
        }

        // Restore To to the destination endpoint so the main subscription's
        // `user.To = '<endpointId>'` filter matches. In NimBus's topology, topic
        // name equals endpoint name (one topic per endpoint).
        result.ApplicationProperties[UserPropertyName.To.ToString()] = topicName;

        // Set the session ID so it goes back to the correct session
        result.SessionId = sessionId;
        result.CorrelationId = deferredMessage.CorrelationId;

        if (!string.IsNullOrEmpty(deferredMessage.ContentType))
            result.ContentType = deferredMessage.ContentType;

        if (!string.IsNullOrEmpty(deferredMessage.ReplyTo))
            result.ReplyTo = deferredMessage.ReplyTo;
        if (!string.IsNullOrEmpty(deferredMessage.ReplyToSessionId))
            result.ReplyToSessionId = deferredMessage.ReplyToSessionId;

        return result;
    }
}
