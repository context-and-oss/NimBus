#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using NimBus.Core.CloudEvents;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.SDK.EventHandlers;
using NimBus.ServiceBus;
using SbMessage = NimBus.ServiceBus.ServiceBusMessage;

namespace NimBus.EndToEnd.Tests;

[TestClass]
public class DeferredEnvelopeEndToEndTests
{
    [TestMethod]
    public async Task DeferredNativeEvent_PreservesRoutingKeyThroughParkAndReplay()
    {
        var harness = new DeferredEnvelopeHarness();

        await harness.BlockSessionAsync("evt-blocker-rk", "sess-1");

        var native = MessageHelper.ToServiceBusMessage(new Message
        {
            MessageId = "msg-rk-1",
            EventId = "evt-rk-1",
            SessionId = "sess-1",
            CorrelationId = "corr-rk-1",
            To = DeferredEnvelopeHarness.EndpointId,
            From = "PublisherEndpoint",
            OriginatingFrom = "PublisherEndpoint",
            OriginatingMessageId = Constants.Self,
            ParentMessageId = Constants.Self,
            EventTypeId = nameof(SampleEnvelopeEvent),
            MessageType = MessageType.EventRequest,
            RoutingKey = "region.eu",
            MessageContent = new MessageContent
            {
                EventContent = new EventContent
                {
                    EventTypeId = nameof(SampleEnvelopeEvent),
                    EventJson = JsonConvert.SerializeObject(new SampleEnvelopeEvent { OrderId = "ord-1" }),
                },
            },
        });

        await harness.DeliverToSubscriberAsync(native);
        await harness.SkipBlockerAsync("evt-blocker-rk", "sess-1");

        var replayed = await harness.DrainDeferredAsync("sess-1");
        Assert.AreEqual(1, replayed.Count);

        await harness.DeliverToSubscriberAsync(replayed.Single());

        Assert.AreEqual(1, harness.CapturedContexts.Count);
        Assert.AreEqual("region.eu", harness.CapturedContexts.Single().RoutingKey, "RoutingKey must survive parking and replay.");
    }

    [TestMethod]
    public async Task DeferredValidBinaryCloudEvent_PreservesEnvelopeContentTypeAndAuditFieldsThroughParkAndReplay()
    {
        var harness = new DeferredEnvelopeHarness();

        await harness.BlockSessionAsync("evt-blocker-ce-bin", "sess-1");

        var expectedTime = new DateTimeOffset(2026, 12, 27, 15, 0, 0, TimeSpan.Zero);
        var ce = new CloudEvent
        {
            SpecVersion = CloudEvent.CloudEventsSpecVersion,
            Id = "ce-bin-1",
            Source = "urn:acme:orders",
            Type = nameof(SampleEnvelopeEvent),
            Subject = "orders/ord-1",
            Time = expectedTime,
            DataSchema = "https://acme.example/schemas/order/v1",
            DataContentType = "application/json; charset=utf-8",
            Extensions = { ["tenant"] = "acme-eu" },
        };

        var wire = new Azure.Messaging.ServiceBus.ServiceBusMessage(
            new BinaryData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new SampleEnvelopeEvent { OrderId = "ord-1" }))))
        {
            MessageId = "msg-ce-bin-1",
            SessionId = "sess-1",
            CorrelationId = "corr-ce-bin-1",
        };
        wire.ApplicationProperties[UserPropertyName.To.ToString()] = DeferredEnvelopeHarness.EndpointId;
        wire.ApplicationProperties[UserPropertyName.From.ToString()] = "PublisherEndpoint";
        wire.ApplicationProperties[UserPropertyName.EventId.ToString()] = "evt-ce-bin-1";
        wire.ApplicationProperties[UserPropertyName.EventTypeId.ToString()] = nameof(SampleEnvelopeEvent);
        wire.ApplicationProperties[UserPropertyName.MessageType.ToString()] = MessageType.EventRequest.ToString();
        wire.ApplicationProperties[UserPropertyName.RoutingKey.ToString()] = "region.eu";
        CloudEventsServiceBusBinding.WriteBinary(wire, ce);

        await harness.DeliverToSubscriberAsync(wire);
        await harness.SkipBlockerAsync("evt-blocker-ce-bin", "sess-1");

        var replayed = await harness.DrainDeferredAsync("sess-1");
        Assert.AreEqual(1, replayed.Count);
        Assert.AreEqual("application/json; charset=utf-8", replayed.Single().ContentType, "Binary CloudEvent ContentType must survive parking and replay.");

        await harness.DeliverToSubscriberAsync(replayed.Single());

        Assert.AreEqual(1, harness.CapturedContexts.Count);
        var seen = harness.CapturedContexts.Single();
        Assert.AreEqual("region.eu", seen.RoutingKey);

        var replayedCe = seen.CloudEvent;
        Assert.IsNotNull(replayedCe, "Replayed valid binary CloudEvent must retain its CloudEvent envelope.");
        Assert.AreEqual(CloudEvent.CloudEventsSpecVersion, replayedCe.SpecVersion);
        Assert.AreEqual("ce-bin-1", replayedCe.Id);
        Assert.AreEqual("urn:acme:orders", replayedCe.Source);
        Assert.AreEqual(nameof(SampleEnvelopeEvent), replayedCe.Type);
        Assert.AreEqual("orders/ord-1", replayedCe.Subject);
        Assert.AreEqual(expectedTime, replayedCe.Time);
        Assert.AreEqual("https://acme.example/schemas/order/v1", replayedCe.DataSchema);
        Assert.AreEqual("application/json; charset=utf-8", replayedCe.DataContentType);
        Assert.AreEqual("acme-eu", replayedCe.Extensions["tenant"]);

        var resolution = harness.ResolutionResponses.Single();
        Assert.AreEqual("ce-bin-1", resolution.ApplicationProperties[UserPropertyName.CloudEventId.ToString()]);
        Assert.AreEqual("urn:acme:orders", resolution.ApplicationProperties[UserPropertyName.CloudEventSource.ToString()]);
        Assert.AreEqual(nameof(SampleEnvelopeEvent), resolution.ApplicationProperties[UserPropertyName.CloudEventType.ToString()]);
        Assert.AreEqual("orders/ord-1", resolution.ApplicationProperties[UserPropertyName.CloudEventSubject.ToString()]);
    }

    [TestMethod]
    public async Task DeferredValidStructuredCloudEvent_PreservesEnvelopeAndAuditFieldsThroughParkAndReplay()
    {
        var harness = new DeferredEnvelopeHarness();

        await harness.BlockSessionAsync("evt-blocker-ce-struct", "sess-1");

        var expectedTime = new DateTimeOffset(2026, 12, 27, 15, 5, 0, TimeSpan.Zero);
        var ce = new CloudEvent
        {
            SpecVersion = CloudEvent.CloudEventsSpecVersion,
            Id = "ce-struct-1",
            Source = "urn:acme:orders",
            Type = nameof(SampleEnvelopeEvent),
            Subject = "orders/ord-2",
            Time = expectedTime,
            DataSchema = "https://acme.example/schemas/order/v1",
            DataContentType = "application/json; charset=utf-8",
            Extensions = { ["tenant"] = "acme-us" },
        };

        var wire = new Azure.Messaging.ServiceBus.ServiceBusMessage
        {
            MessageId = "msg-ce-struct-1",
            SessionId = "sess-1",
            CorrelationId = "corr-ce-struct-1",
        };
        var envelopeJson = CloudEventsServiceBusBinding.WriteStructured(
            wire,
            ce,
            JsonConvert.SerializeObject(new SampleEnvelopeEvent { OrderId = "ord-2" }));
        wire.Body = new BinaryData(Encoding.UTF8.GetBytes(envelopeJson));
        wire.ApplicationProperties[UserPropertyName.To.ToString()] = DeferredEnvelopeHarness.EndpointId;
        wire.ApplicationProperties[UserPropertyName.From.ToString()] = "PublisherEndpoint";
        wire.ApplicationProperties[UserPropertyName.EventId.ToString()] = "evt-ce-struct-1";
        wire.ApplicationProperties[UserPropertyName.EventTypeId.ToString()] = nameof(SampleEnvelopeEvent);
        wire.ApplicationProperties[UserPropertyName.MessageType.ToString()] = MessageType.EventRequest.ToString();

        await harness.DeliverToSubscriberAsync(wire);
        await harness.SkipBlockerAsync("evt-blocker-ce-struct", "sess-1");

        var replayed = await harness.DrainDeferredAsync("sess-1");
        Assert.AreEqual(1, replayed.Count);

        await harness.DeliverToSubscriberAsync(replayed.Single());

        Assert.AreEqual(1, harness.CapturedContexts.Count);
        var replayedCe = harness.CapturedContexts.Single().CloudEvent;
        Assert.IsNotNull(replayedCe, "Replayed valid structured CloudEvent must retain its CloudEvent envelope.");
        Assert.AreEqual(CloudEvent.CloudEventsSpecVersion, replayedCe.SpecVersion);
        Assert.AreEqual("ce-struct-1", replayedCe.Id);
        Assert.AreEqual("urn:acme:orders", replayedCe.Source);
        Assert.AreEqual(nameof(SampleEnvelopeEvent), replayedCe.Type);
        Assert.AreEqual("orders/ord-2", replayedCe.Subject);
        Assert.AreEqual(expectedTime, replayedCe.Time);
        Assert.AreEqual("https://acme.example/schemas/order/v1", replayedCe.DataSchema);
        Assert.AreEqual("application/json; charset=utf-8", replayedCe.DataContentType);
        Assert.AreEqual("acme-us", replayedCe.Extensions["tenant"]);

        var resolution = harness.ResolutionResponses.Single();
        Assert.AreEqual("ce-struct-1", resolution.ApplicationProperties[UserPropertyName.CloudEventId.ToString()]);
        Assert.AreEqual("urn:acme:orders", resolution.ApplicationProperties[UserPropertyName.CloudEventSource.ToString()]);
        Assert.AreEqual(nameof(SampleEnvelopeEvent), resolution.ApplicationProperties[UserPropertyName.CloudEventType.ToString()]);
        Assert.AreEqual("orders/ord-2", resolution.ApplicationProperties[UserPropertyName.CloudEventSubject.ToString()]);
    }

    [TestMethod]
    public async Task DeferredExternalInvalidCloudEvent_MissingTypeWithoutUserTo_ParksWithoutDeadLetteringOnMissingTo()
    {
        var harness = new DeferredEnvelopeHarness();

        await harness.BlockSessionAsync("evt-blocker-missing-type", "sess-1");

        // External binary CloudEvent with no user.To and no cloudEvents:type.
        var wire = new Azure.Messaging.ServiceBus.ServiceBusMessage(new BinaryData(Encoding.UTF8.GetBytes("{}")))
        {
            MessageId = "msg-ce-no-type",
            SessionId = "sess-1",
            ContentType = "application/json",
        };
        wire.ApplicationProperties["cloudEvents:specversion"] = "1.0";
        wire.ApplicationProperties["cloudEvents:id"] = "ce-no-type-1";
        wire.ApplicationProperties["cloudEvents:source"] = "urn:external:producer";

        await harness.DeliverToSubscriberAsync(wire);

        Assert.AreEqual(0, harness.Session.DeadLetterCalls, "Parking an external CloudEvent missing type must not throw InvalidMessageException on ResponseService.cs:340.");
        Assert.AreEqual(1, harness.ParkedMessages.Count, "External CloudEvent must be parked onto the Deferred subscription.");
        var parked = harness.ParkedMessages.Single();
        Assert.IsNull(parked.ContentType, "Invalid CloudEvent must be parked as native without ContentType (6.0.0 behavior).");
        Assert.IsFalse(parked.ApplicationProperties.Keys.Any(k => k.StartsWith(CloudEventsServiceBusBinding.CanonicalPrefix, StringComparison.Ordinal)),
            "Invalid CloudEvent must not be re-encoded with cloudEvents:* properties.");
    }

    [TestMethod]
    [DataRow(null, "ce-inv-1", "urn:acme:orders", nameof(SampleEnvelopeEvent))]
    [DataRow("0.3", "ce-inv-2", "urn:acme:orders", nameof(SampleEnvelopeEvent))]
    [DataRow("1.0", null, "urn:acme:orders", nameof(SampleEnvelopeEvent))]
    [DataRow("1.0", "ce-inv-3", null, nameof(SampleEnvelopeEvent))]
    public async Task DeferredInvalidCloudEvent_ParksAsNativeWithoutRepairingSpecVersion(
        string? specVersion,
        string? id,
        string? source,
        string type)
    {
        var harness = new DeferredEnvelopeHarness();
        await harness.BlockSessionAsync("evt-blocker-inv", "sess-1");

        var wire = new Azure.Messaging.ServiceBus.ServiceBusMessage(
            new BinaryData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new SampleEnvelopeEvent { OrderId = "ord-inv" }))))
        {
            MessageId = "msg-ce-inv",
            SessionId = "sess-1",
            ContentType = "application/json",
        };
        wire.ApplicationProperties[UserPropertyName.To.ToString()] = DeferredEnvelopeHarness.EndpointId;
        wire.ApplicationProperties[UserPropertyName.From.ToString()] = "PublisherEndpoint";
        wire.ApplicationProperties[UserPropertyName.EventId.ToString()] = "evt-ce-inv";
        wire.ApplicationProperties[UserPropertyName.EventTypeId.ToString()] = nameof(SampleEnvelopeEvent);
        wire.ApplicationProperties[UserPropertyName.MessageType.ToString()] = MessageType.EventRequest.ToString();
        if (specVersion is not null) wire.ApplicationProperties["cloudEvents:specversion"] = specVersion;
        if (id is not null) wire.ApplicationProperties["cloudEvents:id"] = id;
        if (source is not null) wire.ApplicationProperties["cloudEvents:source"] = source;
        wire.ApplicationProperties["cloudEvents:type"] = type;

        await harness.DeliverToSubscriberAsync(wire);

        Assert.AreEqual(0, harness.Session.DeadLetterCalls);
        var parked = harness.ParkedMessages.Single();
        Assert.IsNull(parked.ContentType, "Invalid CloudEvent must park as native (6.0.0 behavior).");
        Assert.IsFalse(parked.ApplicationProperties.Keys.Any(k => k.StartsWith(CloudEventsServiceBusBinding.CanonicalPrefix, StringComparison.Ordinal)),
            "Invalid CloudEvent must not emit cloudEvents:* properties or repair a missing specversion to 1.0.");
    }

    [TestMethod]
    public async Task DeferredValidStructuredCloudEvent_WithNonJsonStringData_PreservesEnvelopeWithoutThrowing()
    {
        var harness = new DeferredEnvelopeHarness();
        await harness.BlockSessionAsync("evt-blocker-str-data", "sess-1");

        var rawEnvelope = JsonConvert.SerializeObject(new
        {
            specversion = "1.0",
            id = "ce-str-data-1",
            source = "urn:acme:orders",
            type = nameof(SampleEnvelopeEvent),
            datacontenttype = "text/plain",
            data = "plain non-json payload",
        });
        var wire = new Azure.Messaging.ServiceBus.ServiceBusMessage(new BinaryData(Encoding.UTF8.GetBytes(rawEnvelope)))
        {
            MessageId = "msg-ce-str-data-1",
            SessionId = "sess-1",
            ContentType = CloudEventsServiceBusBinding.StructuredContentType,
        };
        wire.ApplicationProperties[UserPropertyName.To.ToString()] = DeferredEnvelopeHarness.EndpointId;
        wire.ApplicationProperties[UserPropertyName.From.ToString()] = "PublisherEndpoint";
        wire.ApplicationProperties[UserPropertyName.EventId.ToString()] = "evt-ce-str-data-1";
        wire.ApplicationProperties[UserPropertyName.EventTypeId.ToString()] = nameof(SampleEnvelopeEvent);
        wire.ApplicationProperties[UserPropertyName.MessageType.ToString()] = MessageType.EventRequest.ToString();

        await harness.DeliverToSubscriberAsync(wire);
        await harness.SkipBlockerAsync("evt-blocker-str-data", "sess-1");

        var replayed = await harness.DrainDeferredAsync("sess-1");
        Assert.AreEqual(1, replayed.Count);
        Assert.AreEqual("text/plain", replayed.Single().ContentType);

        await harness.DeliverToSubscriberAsync(replayed.Single());

        var replayedCe = harness.CapturedContexts.Single().CloudEvent;
        Assert.IsNotNull(replayedCe);
        Assert.AreEqual("ce-str-data-1", replayedCe.Id);
        Assert.AreEqual("text/plain", replayedCe.DataContentType);
        Assert.AreEqual("plain non-json payload", replayedCe.Data);
    }

    private sealed class SampleEnvelopeEvent : Event
    {
        public string OrderId { get; set; } = string.Empty;
    }

    private sealed class BlockingEnvelopeEvent : Event
    {
        public string OrderId { get; set; } = string.Empty;
    }

    private sealed record CapturedDelivery(string? RoutingKey, CloudEvent? CloudEvent);

    private sealed class CapturingContextHandler(List<CapturedDelivery> captured) : IEventContextHandler
    {
        public Task Handle(IMessageContext context, CancellationToken cancellationToken = default)
        {
            if (string.Equals(context.EventTypeId, nameof(BlockingEnvelopeEvent), StringComparison.Ordinal))
                throw new InvalidOperationException("blocker failed");

            captured.Add(new CapturedDelivery(context.RoutingKey, context.GetCloudEvent()));
            return Task.CompletedTask;
        }
    }

    private sealed class DeferredEnvelopeHarness
    {
        public const string EndpointId = "EnvelopeEndpoint";

        private readonly StrictMessageHandler _subscriber;
        private readonly CapturingServiceBusSender _topicSender = new();
        private readonly CloudEventReadOptions _readOptions = new() { Mode = CompatibilityMode.AutoDetect };
        private int _drainedParkedCount;

        public SnapshotServiceBusSession Session { get; } = new();
        public List<CapturedDelivery> CapturedContexts { get; } = [];

        public IReadOnlyList<Azure.Messaging.ServiceBus.ServiceBusMessage> ParkedMessages =>
            _topicSender.Sent.Where(m =>
                m.ApplicationProperties.TryGetValue(UserPropertyName.To.ToString(), out var to)
                && string.Equals(to?.ToString(), Constants.DeferredSubscriptionName, StringComparison.Ordinal)).ToList();

        public IReadOnlyList<Azure.Messaging.ServiceBus.ServiceBusMessage> ResolutionResponses =>
            _topicSender.Sent.Where(m =>
                m.ApplicationProperties.TryGetValue(UserPropertyName.MessageType.ToString(), out var mt)
                && string.Equals(mt?.ToString(), MessageType.ResolutionResponse.ToString(), StringComparison.Ordinal)).ToList();

        public DeferredEnvelopeHarness()
        {
            IEventContextHandler handler = new CloudEventValidatingContextHandler(new CapturingContextHandler(CapturedContexts));
            var responses = new ResponseService(new Sender(_topicSender));
            _subscriber = new StrictMessageHandler(handler, responses, NullLogger.Instance);
        }

        public Task BlockSessionAsync(string eventId, string sessionId)
        {
            var blocker = MessageHelper.ToServiceBusMessage(new Message
            {
                MessageId = $"msg-{eventId}",
                EventId = eventId,
                SessionId = sessionId,
                CorrelationId = $"corr-{eventId}",
                To = EndpointId,
                From = "PublisherEndpoint",
                OriginatingFrom = "PublisherEndpoint",
                OriginatingMessageId = Constants.Self,
                ParentMessageId = Constants.Self,
                EventTypeId = nameof(BlockingEnvelopeEvent),
                MessageType = MessageType.EventRequest,
                MessageContent = new MessageContent
                {
                    EventContent = new EventContent
                    {
                        EventTypeId = nameof(BlockingEnvelopeEvent),
                        EventJson = JsonConvert.SerializeObject(new BlockingEnvelopeEvent { OrderId = "blk" }),
                    },
                },
            });
            return DeliverToSubscriberAsync(blocker);
        }

        public Task SkipBlockerAsync(string eventId, string sessionId)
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
                EventTypeId = nameof(BlockingEnvelopeEvent),
                MessageType = MessageType.SkipRequest,
                MessageContent = new MessageContent(),
            });
            return DeliverToSubscriberAsync(skip);
        }

        public async Task DeliverToSubscriberAsync(Azure.Messaging.ServiceBus.ServiceBusMessage outgoing)
        {
            var received = ToReceivedMessage(outgoing);
            var context = new MessageContext(new SbMessage(received), Session, isDeferred: false, _readOptions);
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
                contentType: outgoing.ContentType,
                properties: props,
                enqueuedTime: DateTimeOffset.UtcNow);
        }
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

        public int DeadLetterCalls { get; private set; }

        public Task CompleteAsync(IServiceBusMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeadLetterAsync(IServiceBusMessage message, string reason, string? v, CancellationToken cancellationToken = default)
        {
            DeadLetterCalls++;
            return Task.CompletedTask;
        }
        public Task AbandonAsync(IServiceBusMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SessionState> GetStateAsync(CancellationToken cancellationToken = default) => Task.FromResult(SessionState.FromBinaryData(_state));
        public Task SetStateAsync(SessionState sessionState, CancellationToken cancellationToken = default) { _state = sessionState.ToBinaryData(); return Task.CompletedTask; }
        public Task SendScheduledMessageAsync(Azure.Messaging.ServiceBus.ServiceBusMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
