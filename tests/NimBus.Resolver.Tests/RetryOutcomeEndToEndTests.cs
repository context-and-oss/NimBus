#pragma warning disable CA1707, CA2007
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Inbox;
using NimBus.Core.Messages;
using NimBus.Core.Messages.Exceptions;
using NimBus.MessageStore;
using NimBus.Resolver.Services;
using NimBus.ServiceBus;
using NimBus.ServiceBus.Provisioning;
using NimBus.Testing;
using NimBus.Testing.Conformance;

namespace NimBus.Resolver.Tests;

/// <summary>
/// End-to-end verification of automatic retry resolution outcomes through the real
/// <see cref="StrictMessageHandler"/>, <see cref="ResponseService"/>, Service Bus wire conversion
/// (<see cref="MessageHelper"/>), topology rule actions (<see cref="TopologyDescriptor"/>),
/// <see cref="MessageContext"/> with serialized session snapshots, <see cref="ResolverService"/>,
/// and <see cref="InMemoryMessageStore"/>.
/// </summary>
[TestClass]
public sealed class RetryOutcomeEndToEndTests
{
    private const string Endpoint = "BillingEndpoint";
    private const string PublisherEndpoint = "OrderEndpoint";
    private const string EventId = "evt-skip-retry-1";
    private const string SessionId = "sess-skip-retry-1";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Scheduled_retry_arriving_after_operator_skip_keeps_event_Skipped(bool inboxEnabled)
    {
        var harness = CreateHarness(inboxEnabled, _ => throw new InvalidOperationException("downstream timeout"));

        // 1. Initial EventRequest fails, blocks the session, sends ErrorResponse and schedules RetryRequest.
        var eventRequest = CreateEventRequest("req-1");
        await harness.DeliverToResolver(eventRequest, fromOverride: PublisherEndpoint, brokerMessageId: "req-1");
        await harness.DeliverToSubscriber(eventRequest, "req-1");

        Assert.AreEqual(1, harness.HandlerCalls, "Initial delivery should invoke the handler once.");
        Assert.AreEqual(EventId, harness.ReadSessionState().BlockedByEventId, "Failure should block the session.");

        var errorResponse = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        var scheduledRetry = harness.Sender.DequeueSingle(MessageType.RetryRequest);
        await harness.DeliverFromEndpointToResolver(errorResponse, "err-rsp-1");
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);

        // 2. Operator skips the failed event before the scheduled retry fires.
        var skipRequest = CreateSkipRequest("skip-req-1", parentMessageId: "err-rsp-1");
        await harness.DeliverToResolver(skipRequest, fromOverride: Constants.ManagerId, brokerMessageId: "skip-req-1");
        await harness.DeliverToSubscriber(skipRequest, "skip-req-1");
        Assert.IsNull(harness.ReadSessionState().BlockedByEventId, "Skip should unblock the session.");

        var skipResponse = harness.Sender.DequeueSingle(MessageType.SkipResponse);
        await harness.DeliverFromEndpointToResolver(skipResponse, "skip-rsp-1");

        var skippedRow = (await harness.Store.GetEvent(Endpoint, EventId))!;
        Assert.AreEqual(ResolutionStatus.Skipped, skippedRow.ResolutionStatus);
        Assert.AreEqual("skip-rsp-1", skippedRow.LastMessageId);
        var expectedReason = skippedRow.Reason;

        // 3. The scheduled retry arrives after the skip via the topology's retry rule.
        var retryResult = await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");
        var lateResolution = harness.Sender.DequeueSingle(MessageType.ResolutionResponse);
        Assert.AreEqual(1, lateResolution.RetryCount, "Retry resolution must carry positive RetryCount.");
        Assert.AreEqual(Constants.RetryId, lateResolution.OriginatingFrom, "Retry resolution must carry OriginatingFrom = Retry.");

        await harness.DeliverFromEndpointToResolver(lateResolution, "late-rsp-1");

        Assert.AreEqual(1, harness.HandlerCalls, "A stale retry after Skip must not invoke the handler again.");
        Assert.IsTrue(retryResult.WasCompleted, "The stale retry delivery must be completed.");

        var finalRow = (await harness.Store.GetEvent(Endpoint, EventId))!;
        Assert.AreEqual(
            ResolutionStatus.Skipped,
            finalRow.ResolutionStatus,
            "A scheduled retry arriving after an operator skip must leave the event Skipped.");
        Assert.AreEqual("skip-rsp-1", finalRow.LastMessageId, "The skip response's own message id must be kept.");
        Assert.AreEqual(expectedReason, finalRow.Reason, "The skip response's own reason must be kept.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Several_delayed_retries_with_different_ids_after_operator_skip_keep_event_Skipped(bool inboxEnabled)
    {
        var harness = CreateHarness(inboxEnabled, _ => throw new InvalidOperationException("downstream timeout"));

        var eventRequest = CreateEventRequest("req-1");
        await harness.DeliverToResolver(eventRequest, fromOverride: PublisherEndpoint, brokerMessageId: "req-1");
        await harness.DeliverToSubscriber(eventRequest, "req-1");

        var errorResponse = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        var scheduledRetry = harness.Sender.DequeueSingle(MessageType.RetryRequest);
        await harness.DeliverFromEndpointToResolver(errorResponse, "err-rsp-1");

        // Operator skips the event; stamp a distinct reason on the skip response to verify it survives.
        var skipRequest = CreateSkipRequest("skip-req-1", parentMessageId: "err-rsp-1");
        await harness.DeliverToResolver(skipRequest, fromOverride: Constants.ManagerId, brokerMessageId: "skip-req-1");
        await harness.DeliverToSubscriber(skipRequest, "skip-req-1");

        var skipResponse = harness.Sender.DequeueSingle(MessageType.SkipResponse);
        var skipWithReason = new Message
        {
            To = skipResponse.To,
            CorrelationId = skipResponse.CorrelationId,
            SessionId = skipResponse.SessionId,
            EventId = skipResponse.EventId,
            OriginatingMessageId = skipResponse.OriginatingMessageId,
            ParentMessageId = skipResponse.ParentMessageId,
            OriginatingFrom = skipResponse.OriginatingFrom,
            EventTypeId = skipResponse.EventTypeId,
            MessageType = MessageType.SkipResponse,
            MessageContent = new MessageContent
            {
                ErrorContent = new ErrorContent { ErrorText = "Skipped by operator" },
            },
        };
        await harness.DeliverFromEndpointToResolver(skipWithReason, "skip-rsp-1");

        // Deliver three delayed retries with distinct broker ids and retry counts.
        var retryCases = new (string RetryId, int RetryCount, string ResponseId)[]
        {
            ("retry-1", 1, "late-rsp-1"),
            ("retry-2", 2, "late-rsp-2"),
            ("retry-3", 1, "late-rsp-3"),
        };

        foreach (var (retryId, retryCount, responseId) in retryCases)
        {
            var retryCopy = CloneWithRetryCount(scheduledRetry, retryCount);
            await harness.DeliverScheduledRetryToSubscriber(retryCopy, retryId);
            var lateResolution = harness.Sender.DequeueSingle(MessageType.ResolutionResponse);
            await harness.DeliverFromEndpointToResolver(lateResolution, responseId);
        }

        Assert.AreEqual(1, harness.HandlerCalls, "None of the delayed retries may invoke the handler.");
        var finalRow = (await harness.Store.GetEvent(Endpoint, EventId))!;
        Assert.AreEqual(ResolutionStatus.Skipped, finalRow.ResolutionStatus);
        Assert.AreEqual("skip-rsp-1", finalRow.LastMessageId, "The skip response's own message id must be kept.");
        Assert.AreEqual("Skipped by operator", finalRow.Reason, "The skip response's own reason must be kept.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Operator_resubmission_succeeding_after_skip_becomes_Completed(bool inboxEnabled)
    {
        var shouldFail = true;
        var harness = CreateHarness(inboxEnabled, _ =>
        {
            if (shouldFail)
                throw new InvalidOperationException("downstream timeout");
            return Task.CompletedTask;
        });

        var eventRequest = CreateEventRequest("req-1");
        await harness.DeliverToResolver(eventRequest, fromOverride: PublisherEndpoint, brokerMessageId: "req-1");
        await harness.DeliverToSubscriber(eventRequest, "req-1");

        var errorResponse = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        _ = harness.Sender.DequeueSingle(MessageType.RetryRequest);
        await harness.DeliverFromEndpointToResolver(errorResponse, "err-rsp-1");

        // Operator skips the event.
        var skipRequest = CreateSkipRequest("skip-req-1", parentMessageId: "err-rsp-1");
        await harness.DeliverToResolver(skipRequest, fromOverride: Constants.ManagerId, brokerMessageId: "skip-req-1");
        await harness.DeliverToSubscriber(skipRequest, "skip-req-1");
        var skipResponse = harness.Sender.DequeueSingle(MessageType.SkipResponse);
        await harness.DeliverFromEndpointToResolver(skipResponse, "skip-rsp-1");
        Assert.AreEqual(ResolutionStatus.Skipped, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);

        // Operator later issues a resubmission that succeeds — even if its ResolutionResponse
        // overtakes the ResubmissionRequest's own Pending write so the row is still Skipped.
        shouldFail = false;
        var resubmission = CreateResubmissionRequest("resub-1", parentMessageId: "skip-rsp-1");
        await harness.DeliverToSubscriber(resubmission, "resub-1");
        var resubResolution = harness.Sender.DequeueSingle(MessageType.ResolutionResponse);
        Assert.AreEqual(Constants.ManagerId, resubResolution.OriginatingFrom);

        await harness.DeliverFromEndpointToResolver(resubResolution, "resub-rsp-1");

        Assert.AreEqual(2, harness.HandlerCalls, "The resubmission should invoke the handler.");
        var finalRow = (await harness.Store.GetEvent(Endpoint, EventId))!;
        Assert.AreEqual(ResolutionStatus.Completed, finalRow.ResolutionStatus);
        Assert.AreEqual("resub-rsp-1", finalRow.LastMessageId);
    }

    [TestMethod]
    public async Task Dead_letter_notice_with_failed_broker_settlement_followed_by_successful_redelivery_becomes_Completed()
    {
        var attempt = 0;
        var harness = CreateHarness(inboxEnabled: false, _ =>
        {
            attempt++;
            if (attempt == 1)
                throw new InvalidOperationException("initial failure");
            if (attempt == 2)
                throw new PermanentFailureException(new InvalidOperationException("transiently classified permanent"));
            return Task.CompletedTask;
        });

        // 1. Initial failure blocks the session and schedules RetryRequest.
        var eventRequest = CreateEventRequest("req-1");
        await harness.DeliverToResolver(eventRequest, fromOverride: PublisherEndpoint, brokerMessageId: "req-1");
        await harness.DeliverToSubscriber(eventRequest, "req-1");

        var errorResponse = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        var scheduledRetry = harness.Sender.DequeueSingle(MessageType.RetryRequest);
        await harness.DeliverFromEndpointToResolver(errorResponse, "err-rsp-1");

        // 2. First delivery of RetryRequest throws PermanentFailureException: subscriber sends
        //    DeadLetterResponse (Resolver records DeadLettered), then broker DeadLetterAsync fails
        //    transiently so the delivery is abandoned and the session block stays in place.
        harness.Session.DeadLetterException = new ServiceBusException("lock lost", ServiceBusFailureReason.SessionLockLost);
        await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");
        harness.Session.DeadLetterException = null;

        var deadLetterNotice = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        Assert.IsFalse(string.IsNullOrEmpty(deadLetterNotice.DeadLetterErrorDescription));
        await harness.DeliverFromEndpointToResolver(deadLetterNotice, "dlq-rsp-1");
        Assert.AreEqual(ResolutionStatus.DeadLettered, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);
        Assert.AreEqual(EventId, harness.ReadSessionState().BlockedByEventId, "Failed dead-letter settlement must keep the session block.");

        // 3. Redelivery of the same retry succeeds and sends a genuine ResolutionResponse with
        //    RetryCount = 1 and OriginatingFrom = Retry. The store must accept it.
        var redeliveryResult = await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");
        var resolution = harness.Sender.DequeueSingle(MessageType.ResolutionResponse);
        Assert.AreEqual(1, resolution.RetryCount);
        Assert.AreEqual(Constants.RetryId, resolution.OriginatingFrom);

        await harness.DeliverFromEndpointToResolver(resolution, "retry-ok-rsp-1");

        Assert.AreEqual(3, harness.HandlerCalls);
        Assert.IsTrue(redeliveryResult.WasCompleted);
        var finalRow = (await harness.Store.GetEvent(Endpoint, EventId))!;
        Assert.AreEqual(
            ResolutionStatus.Completed,
            finalRow.ResolutionStatus,
            "A genuine retry resolution after a failed dead-letter settlement must complete the event.");
        Assert.AreEqual("retry-ok-rsp-1", finalRow.LastMessageId);
    }

    private static Harness CreateHarness(bool inboxEnabled, Func<IMessageContext, Task> onHandle)
    {
        // Verify that TopologyDescriptor's real rule definitions match the routing simulated below.
        var endpointSub = TopologyDescriptor.EndpointSubscription(Endpoint);
        var retryRule = endpointSub.Rules.Single(r => r.Name == "retry");
        Assert.AreEqual($"user.To = '{Constants.RetryId}'", retryRule.Filter);
        Assert.AreEqual($"SET user.To = '{Endpoint}'; SET user.From = '{Constants.RetryId}'", retryRule.Action);

        var fanoutSub = TopologyDescriptor.ResolverFanoutSubscription(Endpoint);
        var fromRule = fanoutSub.Rules.Single(r => r.Name == $"from-{Endpoint}");
        Assert.AreEqual($"user.To = '{Constants.ResolverId}'", fromRule.Filter);
        Assert.AreEqual($"SET user.From = '{Endpoint}'; SET user.NimBusSource = '{Endpoint}'", fromRule.Action);

        var sender = new RecordingSender();
        var responseService = new ResponseService(sender);
        var retries = new DefaultRetryPolicyProvider()
            .SetDefaultPolicy(new RetryPolicy { MaxRetries = 3, BaseDelay = TimeSpan.FromMinutes(5) });

        var calls = 0;
        IEventContextHandler handler = new DelegateEventContextHandler(ctx =>
        {
            calls++;
            return onHandle(ctx);
        });

        InboxDuplicateDetector? duplicateDetector = null;
        if (inboxEnabled)
        {
            var inboxStore = new InMemoryInboxStore();
            duplicateDetector = new InboxDuplicateDetector(inboxStore, endpointScope: Endpoint);
            handler = new InboxMiddleware(handler, inboxStore, checkHandledUpstream: true, endpointScope: Endpoint);
        }

        var subscriber = new StrictMessageHandler(
            handler,
            responseService,
            NullLogger.Instance,
            retries,
            inboxDuplicateDetector: duplicateDetector);

        var store = new InMemoryMessageStore();
        var resolver = new ResolverService(store);
        return new Harness(subscriber, resolver, store, sender, new SnapshotServiceBusSession(), () => calls);
    }

    private static Message CreateEventRequest(string messageId) => new()
    {
        MessageId = messageId,
        CorrelationId = "corr-1",
        EventId = EventId,
        SessionId = SessionId,
        To = Endpoint,
        From = PublisherEndpoint,
        OriginatingFrom = PublisherEndpoint,
        OriginatingMessageId = Constants.Self,
        ParentMessageId = Constants.Self,
        RetryCount = 0,
        EventTypeId = "OrderPlaced",
        MessageType = MessageType.EventRequest,
        MessageContent = new MessageContent
        {
            EventContent = new EventContent { EventTypeId = "OrderPlaced", EventJson = "{\"orderId\":\"ORD-1\"}" },
        },
    };

    private static Message CreateSkipRequest(string messageId, string parentMessageId) => new()
    {
        MessageId = messageId,
        CorrelationId = parentMessageId,
        EventId = EventId,
        SessionId = SessionId,
        To = Endpoint,
        From = Constants.ManagerId,
        OriginatingFrom = Constants.ManagerId,
        OriginatingMessageId = "req-1",
        ParentMessageId = parentMessageId,
        EventTypeId = "OrderPlaced",
        MessageType = MessageType.SkipRequest,
        MessageContent = new MessageContent(),
    };

    private static Message CreateResubmissionRequest(string messageId, string parentMessageId) => new()
    {
        MessageId = messageId,
        CorrelationId = "corr-1",
        EventId = EventId,
        SessionId = SessionId,
        To = Endpoint,
        From = Constants.ManagerId,
        OriginatingFrom = Constants.ManagerId,
        OriginatingMessageId = "req-1",
        ParentMessageId = parentMessageId,
        EventTypeId = "OrderPlaced",
        MessageType = MessageType.ResubmissionRequest,
        MessageContent = new MessageContent
        {
            EventContent = new EventContent { EventTypeId = "OrderPlaced", EventJson = "{\"orderId\":\"ORD-1\"}" },
        },
    };

    private static Message CloneWithRetryCount(IMessage source, int retryCount) => new()
    {
        To = source.To,
        CorrelationId = source.CorrelationId,
        SessionId = source.SessionId,
        EventId = source.EventId,
        OriginatingMessageId = source.OriginatingMessageId,
        ParentMessageId = source.ParentMessageId,
        RetryCount = retryCount,
        OriginatingFrom = source.OriginatingFrom,
        EventTypeId = source.EventTypeId,
        MessageType = source.MessageType,
        MessageContent = source.MessageContent,
        InboxMessageId = source.InboxMessageId,
    };

    private sealed class Harness(
        StrictMessageHandler subscriber,
        ResolverService resolver,
        InMemoryMessageStore store,
        RecordingSender sender,
        SnapshotServiceBusSession session,
        Func<int> getHandlerCalls)
    {
        public InMemoryMessageStore Store { get; } = store;
        public RecordingSender Sender { get; } = sender;
        public SnapshotServiceBusSession Session { get; } = session;
        public int HandlerCalls => getHandlerCalls();

        public SessionState ReadSessionState() => Session.ReadSnapshot();

        public async Task<DeliveryOutcome> DeliverToSubscriber(IMessage message, string brokerMessageId)
        {
            var received = ToReceivedMessage(message, brokerMessageId);
            Session.ResetDeliveryFlags();
            var context = new MessageContext(new NimBus.ServiceBus.ServiceBusMessage(received), Session);
            await subscriber.Handle(context);
            return new DeliveryOutcome(Session.WasCompleted, Session.WasAbandoned, Session.WasDeadLettered);
        }

        public async Task<DeliveryOutcome> DeliverScheduledRetryToSubscriber(IMessage scheduledRetry, string brokerMessageId)
        {
            // Apply the endpoint subscription's 'retry' rule action:
            // SET user.To = '{Endpoint}'; SET user.From = 'Retry'
            var received = ToReceivedMessage(
                scheduledRetry,
                brokerMessageId,
                toOverride: Endpoint,
                fromOverride: Constants.RetryId);
            Session.ResetDeliveryFlags();
            var context = new MessageContext(new NimBus.ServiceBus.ServiceBusMessage(received), Session);
            await subscriber.Handle(context);
            return new DeliveryOutcome(Session.WasCompleted, Session.WasAbandoned, Session.WasDeadLettered);
        }

        public async Task DeliverFromEndpointToResolver(IMessage response, string brokerMessageId)
        {
            // Apply the endpoint topic's 'from-{Endpoint}' Resolver fan-out rule action:
            // SET user.From = '{Endpoint}'; SET user.NimBusSource = '{Endpoint}'
            var received = ToReceivedMessage(
                response,
                brokerMessageId,
                fromOverride: Endpoint,
                nimBusSource: Endpoint);
            var resolverSession = new SnapshotServiceBusSession();
            var context = new MessageContext(new NimBus.ServiceBus.ServiceBusMessage(received), resolverSession);
            await resolver.Handle(context);
            Assert.IsTrue(resolverSession.WasCompleted, "Resolver should complete every handled response.");
        }

        public async Task DeliverToResolver(IMessage request, string fromOverride, string brokerMessageId)
        {
            // Apply the endpoint topic's 'to-{Endpoint}' Resolver fan-out rule action:
            // SET user.NimBusSource = '{Endpoint}'
            var received = ToReceivedMessage(
                request,
                brokerMessageId,
                fromOverride: fromOverride,
                nimBusSource: Endpoint);
            var resolverSession = new SnapshotServiceBusSession();
            var context = new MessageContext(new NimBus.ServiceBus.ServiceBusMessage(received), resolverSession);
            await resolver.Handle(context);
            Assert.IsTrue(resolverSession.WasCompleted, "Resolver should complete every handled request.");
        }

        private static ServiceBusReceivedMessage ToReceivedMessage(
            IMessage message,
            string brokerMessageId,
            string? toOverride = null,
            string? fromOverride = null,
            string? nimBusSource = null)
        {
            var sbOutgoing = MessageHelper.ToServiceBusMessage(message);
            var props = sbOutgoing.ApplicationProperties.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

            if (toOverride is not null)
                props[nameof(UserPropertyName.To)] = toOverride;
            if (fromOverride is not null)
                props[nameof(UserPropertyName.From)] = fromOverride;
            if (nimBusSource is not null)
                props[nameof(UserPropertyName.NimBusSource)] = nimBusSource;

            return ServiceBusModelFactory.ServiceBusReceivedMessage(
                body: sbOutgoing.Body,
                messageId: brokerMessageId,
                sessionId: sbOutgoing.SessionId,
                correlationId: sbOutgoing.CorrelationId,
                replyTo: sbOutgoing.ReplyTo,
                replyToSessionId: sbOutgoing.ReplyToSessionId,
                properties: props,
                enqueuedTime: DateTimeOffset.UtcNow);
        }
    }

    private sealed record DeliveryOutcome(bool WasCompleted, bool WasAbandoned, bool WasDeadLettered);

    /// <summary>
    /// Persists <see cref="SessionState"/> as serialized <see cref="BinaryData"/> snapshots,
    /// mirroring Azure Service Bus so uncommitted in-memory mutations never leak across deliveries.
    /// </summary>
    private sealed class SnapshotServiceBusSession : IServiceBusSession
    {
        private BinaryData? _persistedState;

        public Exception? DeadLetterException { get; set; }
        public bool WasCompleted { get; private set; }
        public bool WasAbandoned { get; private set; }
        public bool WasDeadLettered { get; private set; }

        public void ResetDeliveryFlags()
        {
            WasCompleted = false;
            WasAbandoned = false;
            WasDeadLettered = false;
        }

        public SessionState ReadSnapshot() => SessionState.FromBinaryData(_persistedState);

        public Task CompleteAsync(IServiceBusMessage message, CancellationToken cancellationToken = default)
        {
            WasCompleted = true;
            return Task.CompletedTask;
        }

        public Task DeadLetterAsync(IServiceBusMessage message, string reason, string? v, CancellationToken cancellationToken = default)
        {
            if (DeadLetterException is not null)
                throw DeadLetterException;

            WasDeadLettered = true;
            return Task.CompletedTask;
        }

        public Task AbandonAsync(IServiceBusMessage message, CancellationToken cancellationToken = default)
        {
            WasAbandoned = true;
            return Task.CompletedTask;
        }

        public Task SetStateAsync(SessionState sessionState, CancellationToken cancellationToken = default)
        {
            _persistedState = sessionState.ToBinaryData();
            return Task.CompletedTask;
        }

        public Task<SessionState> GetStateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(SessionState.FromBinaryData(_persistedState));

        public Task SendScheduledMessageAsync(Azure.Messaging.ServiceBus.ServiceBusMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class DelegateEventContextHandler(Func<IMessageContext, Task> handle) : IEventContextHandler
    {
        public Task Handle(IMessageContext context, CancellationToken cancellationToken = default) => handle(context);
    }

    private sealed class RecordingSender : ISender
    {
        private readonly List<IMessage> _pending = [];

        public Task Send(IMessage message, int messageEnqueueDelay = 0, CancellationToken cancellationToken = default)
        {
            _pending.Add(message);
            return Task.CompletedTask;
        }

        public Task Send(IEnumerable<IMessage> messages, int messageEnqueueDelay = 0, CancellationToken cancellationToken = default)
        {
            _pending.AddRange(messages);
            return Task.CompletedTask;
        }

        public Task<long> ScheduleMessage(IMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default)
        {
            _pending.Add(message);
            return Task.FromResult(1L);
        }

        public Task CancelScheduledMessage(long sequenceNumber, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public IMessage DequeueSingle(MessageType type)
        {
            var match = _pending.Single(m => m.MessageType == type);
            _pending.Remove(match);
            return match;
        }
    }
}
