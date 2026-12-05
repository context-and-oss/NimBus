#pragma warning disable CA1707, CA2007

using Azure.Messaging.ServiceBus;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.ServiceBus;
using NimBus.ServiceBus.Provisioning;
using NimBus.ServiceBusEmulator.Broker;
using System.Diagnostics.CodeAnalysis;

namespace NimBus.ServiceBusEmulator.Tests;

/// <summary>
/// Security finding M1 end to end on the in-process broker, loaded with the topology
/// <see cref="TopologyDescriptor"/> provisions (forwarding included): the Resolver fan-out
/// stamps a source the sender cannot set, replies travel through the responder's own topic,
/// and a worker that can send only to its own topic cannot forge another endpoint's outcomes
/// or deliver a Manager command to it.
/// </summary>
[TestClass]
public sealed class SourceStampForwardingTests
{
    private const string X = nameof(M1X);
    private const string Billing = nameof(M1Billing);
    private const string Lonely = nameof(M1Lonely);
    private const string Resolver = Constants.ResolverId;

    public sealed class M1XProduced : Event;

    public sealed class M1BillingProduced : Event;

    public sealed class M1LonelyProduced : Event;

    // X and Billing each consume an event type the other produces.
    public sealed class M1X : Endpoint
    {
        public M1X()
        {
            Produces<M1XProduced>();
            Consumes<M1BillingProduced>();
        }
    }

    public sealed class M1Billing : Endpoint
    {
        public M1Billing()
        {
            Produces<M1BillingProduced>();
            Consumes<M1XProduced>();
        }
    }

    // No forwarder to or from anyone: nobody can reply to it.
    public sealed class M1Lonely : Endpoint
    {
        public M1Lonely() => Produces<M1LonelyProduced>();
    }

    private sealed class M1Platform : NimBus.Core.Platform
    {
        public M1Platform()
        {
            AddEndpoint(new M1X());
            AddEndpoint(new M1Billing());
            AddEndpoint(new M1Lonely());
        }
    }

    // ── Stamping ───────────────────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(X)]
    [DataRow(Resolver)]
    public void A_forged_source_is_overwritten_with_the_topic_owner(string to)
    {
        var broker = BuildBroker();

        Send(broker, X, new() { ["To"] = to, ["From"] = Billing, ["NimBusSource"] = Billing, ["MessageType"] = nameof(MessageType.ErrorResponse) });

        var atResolver = Assert.ContainsSingle(DeliveriesIn(broker, Resolver));
        Assert.AreEqual(X, atResolver.Message.ApplicationProperties["NimBusSource"]);
    }

    // ── Reply forwarding ───────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task A_reply_sent_through_the_responders_topic_reaches_the_requesters_reply_subscription()
    {
        var broker = BuildBroker();

        // X requested; Billing handled it and replies through its own topic.
        var sent = await DispatchReplyAsync(new ReplyMessage(X, "reply-session-7")
        {
            ResponderEndpoint = Billing,
            CorrelationId = "corr-7",
            PayloadJson = "{\"approved\":true}",
        });
        Assert.AreEqual(Billing, sent.Topic, "The responder sends only to its own topic.");
        Publish(broker, sent.Topic, sent.Message);

        var delivery = Assert.ContainsSingle(AllDeliveries(broker));
        Assert.AreEqual((X, "M1X-reply"), (delivery.Topic, delivery.Subscription));
        Assert.AreEqual("reply-session-7", delivery.Message.SessionId);
        Assert.AreEqual("corr-7", delivery.Message.CorrelationId);
        Assert.AreEqual("{\"approved\":true}", System.Text.Encoding.UTF8.GetString(delivery.Message.Body.Span));
        Assert.AreEqual(Billing, delivery.Message.ApplicationProperties["From"]);
        Assert.AreEqual(ReplyConstants.StatusSuccess, delivery.Message.ApplicationProperties[ReplyConstants.ReplyStatusProperty]);
    }

    [TestMethod]
    public async Task A_reply_to_an_endpoint_without_a_reply_forwarder_on_the_responders_topic_arrives_nowhere()
    {
        var broker = BuildBroker();

        var sent = await DispatchReplyAsync(new ReplyMessage(Lonely, "reply-session-8") { ResponderEndpoint = Billing });
        Publish(broker, sent.Topic, sent.Message);

        Assert.IsEmpty(AllDeliveries(broker));
    }

    // ── A worker holding Send on its own topic only (X) cannot forge ───────────────────

    [TestMethod]
    public void Forged_outcome_for_another_endpoint_reaches_the_Resolver_as_the_sender()
    {
        var broker = BuildBroker();

        Send(broker, X, new()
        {
            ["To"] = Resolver,
            ["From"] = Billing,
            ["NimBusSource"] = Billing,
            ["MessageType"] = nameof(MessageType.ErrorResponse),
        });

        var atResolver = Assert.ContainsSingle(DeliveriesIn(broker, Resolver));
        Assert.AreEqual(X, atResolver.Message.ApplicationProperties["From"]);
        Assert.AreEqual(X, atResolver.Message.ApplicationProperties["NimBusSource"]);
        AssertNoForeignSenderIn(broker);
    }

    [TestMethod]
    [DataRow(MessageType.SkipRequest)]
    [DataRow(MessageType.ResubmissionRequest)]
    [DataRow(MessageType.HandoffCompletedRequest)]
    [DataRow(MessageType.HandoffFailedRequest)]
    public void Manager_command_addressed_to_another_endpoint_reaches_nothing(MessageType messageType)
    {
        var broker = BuildBroker();

        Send(broker, X, new() { ["To"] = Billing, ["From"] = "Manager", ["MessageType"] = messageType.ToString() });

        Assert.IsEmpty(DeliveriesIn(broker, Billing));
        Assert.IsEmpty(DeliveriesIn(broker, Resolver));
        AssertNoForeignSenderIn(broker);
    }

    [TestMethod]
    public void Manager_command_addressed_to_a_reply_subscription_lands_only_there_as_the_sender()
    {
        var broker = BuildBroker();

        Send(broker, X, new() { ["To"] = "M1Billing-reply", ["From"] = "Manager", ["MessageType"] = nameof(MessageType.SkipRequest) });

        AssertOnlyInBillingReply(broker);
    }

    [TestMethod]
    public void Event_addressed_to_a_reply_subscription_is_not_re_forwarded()
    {
        var broker = BuildBroker();

        Send(broker, X, new()
        {
            ["To"] = "M1Billing-reply",
            ["MessageType"] = nameof(MessageType.EventRequest),
            ["EventTypeId"] = nameof(M1BillingProduced),
        });

        AssertOnlyInBillingReply(broker);
    }

    private static void AssertOnlyInBillingReply(BrokerNamespace broker)
    {
        var delivery = Assert.ContainsSingle(AllDeliveries(broker));
        Assert.AreEqual((Billing, "M1Billing-reply"), (delivery.Topic, delivery.Subscription));
        Assert.AreEqual(X, delivery.Message.ApplicationProperties["From"]);
        // Billing's endpoint subscription, the Resolver, and X's topic (where Billing's event
        // forwarder points) receive nothing.
        AssertNoForeignSenderIn(broker);
    }

    private static void AssertNoForeignSenderIn(BrokerNamespace broker)
    {
        foreach (var message in broker.Peek(Billing, Billing, 0, 100, sessionId: null))
        {
            Assert.AreEqual(X, message.ApplicationProperties.TryGetValue("From", out var from) ? from : null);
        }
    }

    // ── Broker ─────────────────────────────────────────────────────────────────────────

    private static BrokerNamespace BuildBroker()
    {
        var platform = new M1Platform();
        var broker = new BrokerNamespace(new BrokerOptions());

        broker.CreateTopic(new TopicDefinition(Resolver));
        foreach (var endpoint in platform.Endpoints)
            broker.CreateTopic(new TopicDefinition(endpoint.Id));

        AddSubscriptions(broker, Resolver, TopologyDescriptor.ForSystemTopic(Resolver));
        foreach (var endpoint in platform.Endpoints)
            AddSubscriptions(broker, endpoint.Id, TopologyDescriptor.ForEndpointTopic(endpoint, platform));

        return broker;
    }

    private static void AddSubscriptions(BrokerNamespace broker, string topic, IEnumerable<ExpectedSubscription> subscriptions)
    {
        foreach (var subscription in subscriptions)
        {
            broker.CreateSubscription(topic, new SubscriptionDefinition(subscription.Name)
            {
                RequiresSession = subscription.RequiresSession,
                ForwardTo = subscription.ForwardTo,
            });
            if (!subscription.KeepDefaultRule)
                broker.DeleteRule(topic, subscription.Name, TopologyDescriptor.DefaultRuleName);
            foreach (var rule in subscription.Rules)
                broker.CreateRule(topic, subscription.Name, new RuleDefinition(rule.Name, rule.Filter, rule.Action));
        }
    }

    private static void Send(BrokerNamespace broker, string topic, Dictionary<string, object?> properties)
    {
        properties.TryAdd("EventId", "event-1");
        broker.Publish(topic, new BrokerMessage
        {
            MessageId = Guid.NewGuid().ToString("N"),
            SessionId = "session-1",
            Body = "{}"u8.ToArray(),
            ApplicationProperties = properties,
        });
    }

    private static void Publish(BrokerNamespace broker, string topic, Azure.Messaging.ServiceBus.ServiceBusMessage message) =>
        broker.Publish(topic, new BrokerMessage
        {
            MessageId = message.MessageId ?? Guid.NewGuid().ToString("N"),
            SessionId = message.SessionId,
            CorrelationId = message.CorrelationId,
            TimeToLive = message.TimeToLive,
            Body = message.Body.ToArray(),
            ApplicationProperties = message.ApplicationProperties.ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.Ordinal),
        });

    private static List<(string Topic, string Subscription, BrokerMessage Message)> DeliveriesIn(BrokerNamespace broker, string topic) =>
        broker.GetSubscriptions(topic)
            .Where(subscription => string.IsNullOrEmpty(subscription.ForwardTo))
            .SelectMany(subscription => broker.Peek(topic, subscription.Name, 0, 100, sessionId: null)
                .Select(message => (topic, subscription.Name, message)))
            .ToList();

    private static List<(string Topic, string Subscription, BrokerMessage Message)> AllDeliveries(BrokerNamespace broker) =>
        broker.GetTopics().SelectMany(topic => DeliveriesIn(broker, topic.Name)).ToList();

    private static async Task<(string Topic, Azure.Messaging.ServiceBus.ServiceBusMessage Message)> DispatchReplyAsync(ReplyMessage reply)
    {
        var client = new CapturingClient();
        await using (var dispatcher = new ReplyDispatcher(client))
        {
            await dispatcher.SendReplyAsync(reply);
        }

        return Assert.ContainsSingle(client.Sent);
    }

    [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
    private sealed class CapturingClient : ServiceBusClient
    {
        public List<(string Topic, Azure.Messaging.ServiceBus.ServiceBusMessage Message)> Sent { get; } = [];

        public override ServiceBusSender CreateSender(string queueOrTopicName) => new CapturingSender(this, queueOrTopicName);

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class CapturingSender(CapturingClient client, string topic) : ServiceBusSender
        {
            public override Task SendMessageAsync(Azure.Messaging.ServiceBus.ServiceBusMessage message, CancellationToken cancellationToken = default)
            {
                client.Sent.Add((topic, message));
                return Task.CompletedTask;
            }

            public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
