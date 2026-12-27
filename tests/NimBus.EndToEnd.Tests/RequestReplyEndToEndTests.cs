#pragma warning disable CA1707, CA2007
using System.Diagnostics.CodeAnalysis;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Events;
using NimBus.Core.Extensions;
using NimBus.Core.Inbox;
using NimBus.Core.Messages;
using NimBus.Core.Outbox;
using NimBus.EndToEnd.Tests.Infrastructure;
using NimBus.SDK.EventHandlers;
using NimBus.ServiceBus;
using NimBus.Testing;
using Newtonsoft.Json;
using SbMessage = NimBus.ServiceBus.ServiceBusMessage;

namespace NimBus.EndToEnd.Tests;

[TestClass]
public sealed class RequestReplyEndToEndTests
{
    [SessionKey(nameof(AccountId))]
    private sealed class CreditCheckRequest : Event
    {
        public string AccountId { get; set; } = "acc-1";
    }

    private sealed class CreditCheckResult
    {
        public string AccountId { get; set; } = null!;
        public bool Approved { get; set; }
    }

    private sealed class ApprovingHandler : IRequestHandler<CreditCheckRequest, CreditCheckResult>
    {
        public int Invocations { get; private set; }

        public Task<CreditCheckResult> Handle(CreditCheckRequest request, CancellationToken cancellationToken = default)
        {
            Invocations++;
            return Task.FromResult(new CreditCheckResult { AccountId = request.AccountId, Approved = true });
        }
    }

    private sealed class FailingHandler : IRequestHandler<CreditCheckRequest, CreditCheckResult>
    {
        public Task<CreditCheckResult> Handle(CreditCheckRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("credit system down");
    }

    private static async Task<Message> PublishRequestAsync(EndToEndFixture fixture, string messageId)
    {
        await fixture.Publisher.Publish(new CreditCheckRequest(), "acc-1", "corr-e2e", messageId);
        var message = (Message)fixture.PublishBus.SentMessages[^1];
        message.ReplyTo = "RequesterEndpoint";
        message.ReplyToSessionId = "reply-session-e2e";
        return message;
    }

    [TestMethod]
    public async Task Request_RoundTrip_SendsReplyAndResolvesNormally()
    {
        var fixture = new EndToEndFixture();
        var handler = new ApprovingHandler();
        fixture.RegisterRequestHandler<CreditCheckRequest, CreditCheckResult>(() => handler);

        await PublishRequestAsync(fixture, "req-e2e-1");
        var results = await fixture.DeliverAllWithResults();

        Assert.IsNull(results.Single().Exception);
        Assert.IsTrue(results.Single().Session.WasCompleted);
        Assert.AreEqual(1, handler.Invocations);

        var reply = fixture.ReplyDispatcher.SentReplies.Single();
        Assert.AreEqual("RequesterEndpoint", reply.ReplyTo);
        Assert.AreEqual("reply-session-e2e", reply.ReplySessionId);
        Assert.AreEqual("corr-e2e", reply.CorrelationId);
        Assert.IsFalse(reply.IsError);
        var payload = JsonConvert.DeserializeObject<CreditCheckResult>(reply.PayloadJson!)!;
        Assert.IsTrue(payload.Approved);
        Assert.AreEqual("acc-1", payload.AccountId);

        // The request is a normal EventRequest: it still resolves through the Resolver path.
        Assert.IsTrue(fixture.ResponseBus.SentMessages.Any(m => m.MessageType == MessageType.ResolutionResponse));
    }

    [TestMethod]
    public async Task FailingHandler_SendsErrorReplyAndTakesNormalFailurePath()
    {
        var fixture = new EndToEndFixture();
        fixture.RegisterRequestHandler<CreditCheckRequest, CreditCheckResult>(() => new FailingHandler());

        await PublishRequestAsync(fixture, "req-e2e-err");
        var results = await fixture.DeliverAllWithResults();

        var reply = fixture.ReplyDispatcher.SentReplies.Single();
        Assert.IsTrue(reply.IsError);
        Assert.AreEqual(typeof(InvalidOperationException).FullName, reply.ErrorType);
        Assert.AreEqual("credit system down", reply.ErrorText);

        // The failure still drives the normal error path (session blocked / error response).
        Assert.IsTrue(fixture.ResponseBus.SentMessages.Any(m => m.MessageType == MessageType.ErrorResponse));
        Assert.IsFalse(results.Single().Session.WasCompleted && fixture.ResponseBus.SentMessages.Count == 0);
    }

    [TestMethod]
    public async Task PlainPublishedRequest_NoReplyTo_RunsHandlerWithoutReply()
    {
        var fixture = new EndToEndFixture();
        var handler = new ApprovingHandler();
        fixture.RegisterRequestHandler<CreditCheckRequest, CreditCheckResult>(() => handler);

        await fixture.Publisher.Publish(new CreditCheckRequest(), "acc-1", "corr-plain", "req-plain-1");
        await fixture.DeliverAll();

        Assert.AreEqual(1, handler.Invocations);
        Assert.AreEqual(0, fixture.ReplyDispatcher.SentReplies.Count);
    }

    [TestMethod]
    public async Task InboxDuplicateRequest_SkipsHandlerAndSendsNoSecondReply()
    {
        var store = new InMemoryInboxStore();
        var notifier = new MessageLifecycleNotifier(Array.Empty<Core.Extensions.IMessageLifecycleObserver>());
        var fixture = EndToEndFixture.CreateWithHandlerDecorator(
            inner => new InboxMiddleware(inner, store, notifier),
            notifier);
        var handler = new ApprovingHandler();
        fixture.RegisterRequestHandler<CreditCheckRequest, CreditCheckResult>(() => handler);

        var message = await PublishRequestAsync(fixture, "req-e2e-dup");
        await fixture.DeliverAll();
        Assert.AreEqual(1, handler.Invocations);
        Assert.AreEqual(1, fixture.ReplyDispatcher.SentReplies.Count);

        // Redeliver the same message (same broker MessageId): the inbox skips the
        // handler, so no second reply is sent — the requester of a duplicate times
        // out. This documents the at-most-one-reply contract.
        await fixture.PublishBus.Send(message);
        await fixture.DeliverAll();

        Assert.AreEqual(1, handler.Invocations, "Duplicate must not re-execute the request handler.");
        Assert.AreEqual(1, fixture.ReplyDispatcher.SentReplies.Count, "Duplicate must not produce a second reply.");
    }

    [TestMethod]
    public async Task DeferredRequest_ReplayedAfterUnblock_SendsReplyToOriginalRequester()
    {
        var handler = new ApprovingHandler();
        var harness = new DeferredRequestHarness(() => handler);

        // 1. An earlier event fails and blocks the session.
        await harness.BlockSessionWithFailedEventAsync("evt-blocker", "acc-1");
        Assert.AreEqual("evt-blocker", harness.Session.CurrentState.BlockedByEventId);

        // 2. A CreditCheckRequest arrives on the blocked session with ReplyTo coordinates and is parked.
        var request = CreateWireRequest("evt-req-1", "msg-req-1", "acc-1", "corr-def-1", "RequesterEndpoint", "reply-session-def-1");
        await harness.DeliverToSubscriberAsync(request);
        Assert.AreEqual(0, handler.Invocations, "Request must defer while the session is blocked.");
        Assert.AreEqual(0, harness.ReplyDispatcher.SentReplies.Count);
        Assert.AreEqual(1, harness.ParkedMessages.Count, "Request must be parked on the Deferred subscription.");

        // 3. Operator skips the blocker -> session unblocks and triggers deferred drain.
        await harness.SkipBlockingEventAsync("evt-blocker", "acc-1");
        Assert.IsNull(harness.Session.CurrentState.BlockedByEventId);

        // 4. Real DeferredMessageProcessor replays the parked message to the endpoint.
        var replayed = await harness.DrainDeferredAsync("acc-1");
        Assert.AreEqual(1, replayed.Count);

        // 5. Subscriber handles the replayed request -> handler runs and replies to original requester.
        await harness.DeliverToSubscriberAsync(replayed.Single());

        Assert.AreEqual(1, handler.Invocations, "Replayed request must execute the handler once.");
        Assert.AreEqual(1, harness.ReplyDispatcher.SentReplies.Count, "Replayed request must reply to the original requester.");
        var reply = harness.ReplyDispatcher.SentReplies.Single();
        Assert.AreEqual("RequesterEndpoint", reply.ReplyTo);
        Assert.AreEqual("reply-session-def-1", reply.ReplySessionId);
        Assert.AreEqual("corr-def-1", reply.CorrelationId);
        Assert.IsFalse(reply.IsError);
        var payload = JsonConvert.DeserializeObject<CreditCheckResult>(reply.PayloadJson!)!;
        Assert.IsTrue(payload.Approved);
        Assert.AreEqual("acc-1", payload.AccountId);
    }

    [TestMethod]
    public async Task DeferredRequest_HandlerFailsOnReplay_SendsErrorReplyToOriginalRequester()
    {
        var harness = new DeferredRequestHarness(() => new FailingHandler());

        await harness.BlockSessionWithFailedEventAsync("evt-blocker-err", "acc-1");
        var request = CreateWireRequest("evt-req-err", "msg-req-err", "acc-1", "corr-def-err", "RequesterEndpoint", "reply-session-err");
        await harness.DeliverToSubscriberAsync(request);
        await harness.SkipBlockingEventAsync("evt-blocker-err", "acc-1");

        var replayed = await harness.DrainDeferredAsync("acc-1");
        await harness.DeliverToSubscriberAsync(replayed.Single());

        Assert.AreEqual(1, harness.ReplyDispatcher.SentReplies.Count, "Failed replayed request must still send an error reply.");
        var reply = harness.ReplyDispatcher.SentReplies.Single();
        Assert.IsTrue(reply.IsError);
        Assert.AreEqual("RequesterEndpoint", reply.ReplyTo);
        Assert.AreEqual("reply-session-err", reply.ReplySessionId);
        Assert.AreEqual("corr-def-err", reply.CorrelationId);
        Assert.AreEqual(typeof(InvalidOperationException).FullName, reply.ErrorType);
        Assert.AreEqual("credit system down", reply.ErrorText);
    }

    [TestMethod]
    public async Task DeferredRequest_PublishedThroughOutbox_PreservesReplyAddressThroughParkAndReplay()
    {
        var handler = new ApprovingHandler();
        var harness = new DeferredRequestHarness(() => handler);

        // Round-trip the request through OutboxSender serialization -> deserialization,
        // matching OutboxDispatcher's MessageHelper.ToServiceBusMessage path.
        var outbox = new CapturingOutbox();
        var outboxSender = new OutboxSender(outbox);
        var original = new Message
        {
            MessageId = "msg-outbox-req",
            EventId = "evt-outbox-req",
            SessionId = "acc-1",
            CorrelationId = "corr-outbox",
            To = DeferredRequestHarness.EndpointId,
            From = "RequesterEndpoint",
            OriginatingFrom = "RequesterEndpoint",
            OriginatingMessageId = Constants.Self,
            ParentMessageId = Constants.Self,
            EventTypeId = nameof(CreditCheckRequest),
            MessageType = MessageType.EventRequest,
            ReplyTo = "RequesterEndpoint",
            ReplyToSessionId = "reply-session-outbox",
            MessageContent = new MessageContent
            {
                EventContent = new EventContent
                {
                    EventTypeId = nameof(CreditCheckRequest),
                    EventJson = JsonConvert.SerializeObject(new CreditCheckRequest { AccountId = "acc-1" }),
                },
            },
        };
        await outboxSender.Send(original);
        var dispatched = JsonConvert.DeserializeObject<Message>(outbox.Stored.Single().Payload, Constants.CreateSafeJsonSettings())!;
        var wireMessage = MessageHelper.ToServiceBusMessage(dispatched);

        await harness.BlockSessionWithFailedEventAsync("evt-blocker-outbox", "acc-1");
        await harness.DeliverToSubscriberAsync(wireMessage);
        await harness.SkipBlockingEventAsync("evt-blocker-outbox", "acc-1");

        var replayed = await harness.DrainDeferredAsync("acc-1");
        await harness.DeliverToSubscriberAsync(replayed.Single());

        Assert.AreEqual(1, handler.Invocations);
        var reply = harness.ReplyDispatcher.SentReplies.Single();
        Assert.AreEqual("RequesterEndpoint", reply.ReplyTo);
        Assert.AreEqual("reply-session-outbox", reply.ReplySessionId);
        Assert.AreEqual("corr-outbox", reply.CorrelationId);
    }

    [TestMethod]
    public async Task DeferredRequest_ParkedWithoutReplyAddress_ReplaysWithoutSendingReply()
    {
        // Mirrors a message parked by a 6.0.0 subscriber (no ReplyTo/ReplyToSessionId on the
        // deferred copy) and replayed by a 6.0.1 DeferredMessageProcessor.
        var handler = new ApprovingHandler();
        var harness = new DeferredRequestHarness(() => handler);

        await harness.BlockSessionWithFailedEventAsync("evt-blocker-legacy", "acc-1");
        var requestWithoutReply = CreateWireRequest("evt-req-legacy", "msg-req-legacy", "acc-1", "corr-legacy", replyTo: null, replyToSessionId: null);
        await harness.DeliverToSubscriberAsync(requestWithoutReply);
        await harness.SkipBlockingEventAsync("evt-blocker-legacy", "acc-1");

        var replayed = await harness.DrainDeferredAsync("acc-1");
        await harness.DeliverToSubscriberAsync(replayed.Single());

        Assert.AreEqual(1, handler.Invocations);
        Assert.AreEqual(0, harness.ReplyDispatcher.SentReplies.Count);
    }

    [TestMethod]
    public async Task DeferredRequest_SecondDeferral_PreservesReplyAddress()
    {
        var handler = new ApprovingHandler();
        var harness = new DeferredRequestHarness(() => handler);

        // 1. First blocker fails; a second failing event and the request both park behind it.
        await harness.BlockSessionWithFailedEventAsync("evt-blocker-1", "acc-1");
        await harness.DeliverBlockingEventAsync("evt-blocker-2", "acc-1");
        var request = CreateWireRequest("evt-req-redefer", "msg-req-redefer", "acc-1", "corr-redefer", "RequesterEndpoint", "reply-session-redefer");
        await harness.DeliverToSubscriberAsync(request);
        await harness.SkipBlockingEventAsync("evt-blocker-1", "acc-1");

        // 2. Drain 1 replays blocker-2 first; it fails and re-blocks the session before the request replay runs.
        var firstReplay = await harness.DrainDeferredAsync("acc-1");
        Assert.AreEqual(2, firstReplay.Count);

        await harness.DeliverToSubscriberAsync(firstReplay[0]); // blocker-2 fails and blocks session
        await harness.DeliverToSubscriberAsync(firstReplay[1]); // request hits blocker-2 and parks a second time
        Assert.AreEqual(0, handler.Invocations, "Re-deferred request must not execute while second blocker holds the session.");

        // 3. Second blocker skipped -> second drain replays the re-parked copy with its original reply address.
        await harness.SkipBlockingEventAsync("evt-blocker-2", "acc-1");
        var secondReplay = await harness.DrainDeferredAsync("acc-1");
        Assert.AreEqual(1, secondReplay.Count);

        await harness.DeliverToSubscriberAsync(secondReplay.Single());

        Assert.AreEqual(1, handler.Invocations);
        Assert.AreEqual(1, harness.ReplyDispatcher.SentReplies.Count);
        var reply = harness.ReplyDispatcher.SentReplies.Single();
        Assert.AreEqual("RequesterEndpoint", reply.ReplyTo);
        Assert.AreEqual("reply-session-redefer", reply.ReplySessionId);
        Assert.AreEqual("corr-redefer", reply.CorrelationId);
        Assert.IsFalse(reply.IsError);
    }

    [TestMethod]
    public async Task DeferredRequests_TwoInSameSessionWithDifferentReplySessions_EachRepliesToOwnCaller()
    {
        var handler = new ApprovingHandler();
        var harness = new DeferredRequestHarness(() => handler);

        await harness.BlockSessionWithFailedEventAsync("evt-blocker-two", "acc-1");
        var req1 = CreateWireRequest("evt-req-1", "msg-req-1", "acc-1", "corr-1", "RequesterA", "reply-session-A");
        var req2 = CreateWireRequest("evt-req-2", "msg-req-2", "acc-1", "corr-2", "RequesterB", "reply-session-B");
        await harness.DeliverToSubscriberAsync(req1);
        await harness.DeliverToSubscriberAsync(req2);
        await harness.SkipBlockingEventAsync("evt-blocker-two", "acc-1");

        var replayed = await harness.DrainDeferredAsync("acc-1");
        Assert.AreEqual(2, replayed.Count);

        foreach (var msg in replayed)
            await harness.DeliverToSubscriberAsync(msg);

        Assert.AreEqual(2, handler.Invocations);
        Assert.AreEqual(2, harness.ReplyDispatcher.SentReplies.Count);

        Assert.AreEqual("RequesterA", harness.ReplyDispatcher.SentReplies[0].ReplyTo);
        Assert.AreEqual("reply-session-A", harness.ReplyDispatcher.SentReplies[0].ReplySessionId);
        Assert.AreEqual("corr-1", harness.ReplyDispatcher.SentReplies[0].CorrelationId);

        Assert.AreEqual("RequesterB", harness.ReplyDispatcher.SentReplies[1].ReplyTo);
        Assert.AreEqual("reply-session-B", harness.ReplyDispatcher.SentReplies[1].ReplySessionId);
        Assert.AreEqual("corr-2", harness.ReplyDispatcher.SentReplies[1].CorrelationId);
    }

    [TestMethod]
    public async Task DeferredForeignEvent_WithReplyToHandledByOrdinaryEventHandler_SendsNoReply()
    {
        var ordinaryHandler = new CountingOrdinaryEventHandler();
        var harness = new DeferredRequestHarness(() => new ApprovingHandler(), () => ordinaryHandler);

        await harness.BlockSessionWithFailedEventAsync("evt-blocker-foreign", "acc-1");
        var foreignEvent = MessageHelper.ToServiceBusMessage(new Message
        {
            MessageId = "msg-foreign-1",
            EventId = "evt-foreign-1",
            SessionId = "acc-1",
            CorrelationId = "corr-foreign-1",
            To = DeferredRequestHarness.EndpointId,
            From = "ExternalSystem",
            OriginatingFrom = "ExternalSystem",
            OriginatingMessageId = Constants.Self,
            ParentMessageId = Constants.Self,
            EventTypeId = nameof(OrdinaryForeignEvent),
            MessageType = MessageType.EventRequest,
            ReplyTo = "ExternalReplyTopic",
            ReplyToSessionId = "external-reply-session",
            MessageContent = new MessageContent
            {
                EventContent = new EventContent
                {
                    EventTypeId = nameof(OrdinaryForeignEvent),
                    EventJson = JsonConvert.SerializeObject(new OrdinaryForeignEvent { AccountId = "acc-1" }),
                },
            },
        });
        await harness.DeliverToSubscriberAsync(foreignEvent);
        await harness.SkipBlockingEventAsync("evt-blocker-foreign", "acc-1");

        var replayed = await harness.DrainDeferredAsync("acc-1");
        Assert.AreEqual(1, replayed.Count);
        Assert.AreEqual("ExternalReplyTopic", replayed.Single().ReplyTo, "ReplyTo must survive replay before verifying the ordinary handler ignores it.");
        Assert.AreEqual("external-reply-session", replayed.Single().ReplyToSessionId, "ReplyToSessionId must survive replay before verifying the ordinary handler ignores it.");

        await harness.DeliverToSubscriberAsync(replayed.Single());

        Assert.AreEqual(1, ordinaryHandler.Invocations, "Ordinary event handler must execute once on replay.");
        Assert.AreEqual(0, harness.ReplyDispatcher.SentReplies.Count, "Ordinary event handler must not send a reply even when ReplyTo is present.");
    }

    private static Azure.Messaging.ServiceBus.ServiceBusMessage CreateWireRequest(
        string eventId,
        string messageId,
        string sessionId,
        string correlationId,
        string? replyTo,
        string? replyToSessionId)
    {
        var msg = new Message
        {
            MessageId = messageId,
            EventId = eventId,
            SessionId = sessionId,
            CorrelationId = correlationId,
            To = DeferredRequestHarness.EndpointId,
            From = "RequesterEndpoint",
            OriginatingFrom = "RequesterEndpoint",
            OriginatingMessageId = Constants.Self,
            ParentMessageId = Constants.Self,
            EventTypeId = nameof(CreditCheckRequest),
            MessageType = MessageType.EventRequest,
            ReplyTo = replyTo,
            ReplyToSessionId = replyToSessionId,
            MessageContent = new MessageContent
            {
                EventContent = new EventContent
                {
                    EventTypeId = nameof(CreditCheckRequest),
                    EventJson = JsonConvert.SerializeObject(new CreditCheckRequest { AccountId = sessionId }),
                },
            },
        };
        return MessageHelper.ToServiceBusMessage(msg);
    }

    private sealed class BlockingEvent : Event
    {
        public string AccountId { get; set; } = "acc-1";
    }

    private sealed class OrdinaryForeignEvent : Event
    {
        public string AccountId { get; set; } = "acc-1";
    }

    private sealed class CountingOrdinaryEventHandler : IEventHandler<OrdinaryForeignEvent>
    {
        public int Invocations { get; private set; }

        public Task Handle(OrdinaryForeignEvent message, IEventHandlerContext context, CancellationToken cancellationToken = default)
        {
            Invocations++;
            return Task.CompletedTask;
        }
    }

    private sealed class AlwaysFailingBlockerHandler : IEventHandler<BlockingEvent>
    {
        public Task Handle(BlockingEvent message, IEventHandlerContext context, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("blocker failed");
    }

    private sealed class DeferredRequestHarness
    {
        public const string EndpointId = "ResponderEndpoint";

        private readonly StrictMessageHandler _subscriber;
        private readonly CapturingServiceBusSender _topicSender = new();
        private int _drainedParkedCount;

        public SnapshotServiceBusSession Session { get; } = new();
        public InMemoryReplyDispatcher ReplyDispatcher { get; } = new();
        public IReadOnlyList<Azure.Messaging.ServiceBus.ServiceBusMessage> ParkedMessages =>
            _topicSender.Sent.Where(m =>
                m.ApplicationProperties.TryGetValue(UserPropertyName.To.ToString(), out var to)
                && string.Equals(to?.ToString(), Constants.DeferredSubscriptionName, StringComparison.Ordinal)).ToList();

        public DeferredRequestHarness(
            Func<IRequestHandler<CreditCheckRequest, CreditCheckResult>> requestHandlerFactory,
            Func<IEventHandler<OrdinaryForeignEvent>>? ordinaryEventHandlerFactory = null)
        {
            var provider = new EventHandlerProvider();
            provider.RegisterHandler(() => new AlwaysFailingBlockerHandler());
            if (ordinaryEventHandlerFactory is not null)
                provider.RegisterHandler(ordinaryEventHandlerFactory);
            provider.RegisterHandler(
                nameof(CreditCheckRequest),
                () => new RequestJsonHandler<CreditCheckRequest, CreditCheckResult>(requestHandlerFactory(), ReplyDispatcher));
            var responses = new ResponseService(new Sender(_topicSender));
            _subscriber = new StrictMessageHandler(provider, responses, NullLogger.Instance);
        }

        public Task BlockSessionWithFailedEventAsync(string eventId, string sessionId) =>
            DeliverBlockingEventAsync(eventId, sessionId);

        public async Task DeliverBlockingEventAsync(string eventId, string sessionId)
        {
            var blocker = MessageHelper.ToServiceBusMessage(new Message
            {
                MessageId = $"msg-{eventId}",
                EventId = eventId,
                SessionId = sessionId,
                CorrelationId = $"corr-{eventId}",
                To = EndpointId,
                From = "RequesterEndpoint",
                OriginatingFrom = "RequesterEndpoint",
                OriginatingMessageId = Constants.Self,
                ParentMessageId = Constants.Self,
                EventTypeId = nameof(BlockingEvent),
                MessageType = MessageType.EventRequest,
                MessageContent = new MessageContent
                {
                    EventContent = new EventContent { EventTypeId = nameof(BlockingEvent), EventJson = JsonConvert.SerializeObject(new BlockingEvent { AccountId = sessionId }) },
                },
            });
            await DeliverToSubscriberAsync(blocker);
        }

        public async Task SkipBlockingEventAsync(string eventId, string sessionId)
        {
            var skip = MessageHelper.ToServiceBusMessage(new Message
            {
                MessageId = $"skip-{eventId}",
                EventId = eventId,
                SessionId = sessionId,
                CorrelationId = $"corr-{eventId}",
                To = EndpointId,
                From = Constants.ManagerId,
                OriginatingFrom = Constants.ManagerId,
                OriginatingMessageId = $"msg-{eventId}",
                ParentMessageId = $"msg-{eventId}",
                EventTypeId = nameof(BlockingEvent),
                MessageType = MessageType.SkipRequest,
                MessageContent = new MessageContent(),
            });
            var triggersBefore = _topicSender.Sent.Count(IsProcessDeferredTrigger);
            await DeliverToSubscriberAsync(skip);
            var newTriggers = _topicSender.Sent.Where(IsProcessDeferredTrigger).Skip(triggersBefore).ToList();
            Assert.AreEqual(1, newTriggers.Count, "Skipping a blocker with deferred messages must emit ProcessDeferredRequest.");
            Assert.AreEqual(sessionId, newTriggers.Single().SessionId, "ProcessDeferredRequest must target the skipped blocker's session.");
        }

        private static bool IsProcessDeferredTrigger(Azure.Messaging.ServiceBus.ServiceBusMessage message) =>
            message.ApplicationProperties.TryGetValue(UserPropertyName.MessageType.ToString(), out var mt)
            && string.Equals(mt?.ToString(), MessageType.ProcessDeferredRequest.ToString(), StringComparison.Ordinal);

        public async Task DeliverToSubscriberAsync(Azure.Messaging.ServiceBus.ServiceBusMessage outgoing)
        {
            var received = ToReceivedMessage(outgoing);
            var context = new MessageContext(new SbMessage(received), Session);
            await _subscriber.Handle(context);
        }

        public async Task<IReadOnlyList<Azure.Messaging.ServiceBus.ServiceBusMessage>> DrainDeferredAsync(string sessionId)
        {
            var allParked = ParkedMessages;
            var parkedBatch = allParked.Skip(_drainedParkedCount).Select(ToReceivedMessage).ToList();
            _drainedParkedCount = allParked.Count;
            var client = new DeferredReplayServiceBusClient(parkedBatch);
            await using var processor = new DeferredMessageProcessor(client);
            await processor.ProcessDeferredMessagesAsync(sessionId, EndpointId);
            return client.Republished;
        }

        private static ServiceBusReceivedMessage ToReceivedMessage(Azure.Messaging.ServiceBus.ServiceBusMessage outgoing)
        {
            var props = new Dictionary<string, object>(outgoing.ApplicationProperties);
            return ServiceBusModelFactory.ServiceBusReceivedMessage(
                body: outgoing.Body,
                messageId: string.IsNullOrEmpty(outgoing.MessageId) ? Guid.NewGuid().ToString() : outgoing.MessageId,
                sessionId: outgoing.SessionId,
                correlationId: outgoing.CorrelationId,
                replyTo: outgoing.ReplyTo,
                replyToSessionId: outgoing.ReplyToSessionId,
                properties: props,
                enqueuedTime: DateTimeOffset.UtcNow);
        }
    }

    private sealed class CapturingOutbox : IOutbox
    {
        public List<OutboxMessage> Stored { get; } = [];
        public Task StoreAsync(OutboxMessage message, CancellationToken cancellationToken = default) { Stored.Add(message); return Task.CompletedTask; }
        public Task StoreBatchAsync(IEnumerable<OutboxMessage> messages, CancellationToken cancellationToken = default) { Stored.AddRange(messages); return Task.CompletedTask; }
        public Task<IReadOnlyList<OutboxMessage>> GetPendingAsync(int batchSize, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OutboxMessage>>(Stored);
        public Task MarkAsDispatchedAsync(string messageId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkAsDispatchedAsync(IEnumerable<string> messageIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class CapturingServiceBusSender : ServiceBusSender
    {
        public List<Azure.Messaging.ServiceBus.ServiceBusMessage> Sent { get; } = [];

        public override Task SendMessageAsync(Azure.Messaging.ServiceBus.ServiceBusMessage message, CancellationToken cancellationToken = default)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }

        public override Task SendMessagesAsync(IEnumerable<Azure.Messaging.ServiceBus.ServiceBusMessage> messages, CancellationToken cancellationToken = default)
        {
            Sent.AddRange(messages);
            return Task.CompletedTask;
        }

        [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DeferredReplayServiceBusClient(IReadOnlyList<ServiceBusReceivedMessage> batch) : ServiceBusClient
    {
        private readonly CapturingServiceBusSender _sender = new();
        private readonly BatchSessionReceiver _receiver = new(batch);

        public IReadOnlyList<Azure.Messaging.ServiceBus.ServiceBusMessage> Republished => _sender.Sent;

        public override ServiceBusSender CreateSender(string queueOrTopicName) => _sender;

        public override Task<ServiceBusSessionReceiver> AcceptSessionAsync(
            string topicName,
            string subscriptionName,
            string sessionId,
            ServiceBusSessionReceiverOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ServiceBusSessionReceiver>(_receiver);
    }

    private sealed class BatchSessionReceiver(IReadOnlyList<ServiceBusReceivedMessage> batch) : ServiceBusSessionReceiver
    {
        private bool _delivered;

        public override DateTimeOffset SessionLockedUntil => DateTimeOffset.UtcNow.AddMinutes(5);

        public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(
            int maxMessages,
            TimeSpan? maxWaitTime = null,
            CancellationToken cancellationToken = default)
        {
            if (_delivered)
                return Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(Array.Empty<ServiceBusReceivedMessage>());
            _delivered = true;
            return Task.FromResult(batch);
        }

        public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SnapshotServiceBusSession : IServiceBusSession
    {
        private BinaryData _state = new(Array.Empty<byte>());

        public SessionState CurrentState => SessionState.FromBinaryData(_state);

        public Task CompleteAsync(IServiceBusMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeadLetterAsync(IServiceBusMessage message, string reason, string? v, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AbandonAsync(IServiceBusMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SessionState> GetStateAsync(CancellationToken cancellationToken = default) => Task.FromResult(SessionState.FromBinaryData(_state));
        public Task SetStateAsync(SessionState sessionState, CancellationToken cancellationToken = default) { _state = sessionState.ToBinaryData(); return Task.CompletedTask; }
        public Task SendScheduledMessageAsync(Azure.Messaging.ServiceBus.ServiceBusMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
