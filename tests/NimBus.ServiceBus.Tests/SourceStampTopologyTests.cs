#pragma warning disable CA1707, CA2007
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.ServiceBus.Provisioning;

namespace NimBus.ServiceBus.Tests;

/// <summary>
/// Security finding M1: the Resolver fan-out rules stamp a source the sender cannot set, and
/// every requester gets a reply forwarder on its responder's topic so a worker only ever needs
/// Send on its own topic.
/// </summary>
[TestClass]
public sealed class SourceStampTopologyTests
{
    public sealed class StampOrderPlaced : Event;

    public sealed class StampInvoiceIssued : Event;

    public sealed class StampAuditLogged : Event;

    public sealed class StampX : Endpoint
    {
        public StampX()
        {
            Produces<StampOrderPlaced>();
            Consumes<StampInvoiceIssued>();
        }
    }

    public sealed class StampBilling : Endpoint
    {
        public StampBilling()
        {
            Produces<StampInvoiceIssued>();
            Consumes<StampOrderPlaced>();
        }
    }

    // Produces and consumes only its own type: no forwarder to or from anyone else.
    public sealed class StampLoner : Endpoint
    {
        public StampLoner()
        {
            Produces<StampAuditLogged>();
            Consumes<StampAuditLogged>();
        }
    }

    // Produces nothing anyone consumes; only a dynamic forward ties it to Billing.
    public sealed class StampAgent : Endpoint;

    private sealed class StampPlatform : NimBus.Core.Platform
    {
        public StampPlatform()
        {
            AddEndpoint(new StampX());
            AddEndpoint(new StampBilling());
            AddEndpoint(new StampLoner());
            AddEndpoint(new StampAgent());
        }

        public override IReadOnlyList<DynamicForward> DynamicForwards { get; } =
            [new DynamicForward(nameof(StampAgent), "agent.enriched.v1", nameof(StampBilling))];
    }

    [TestMethod]
    public void ResolverFanout_StampsTheTopicOwnerAsSourceOnBothRules()
    {
        var subscription = TopologyDescriptor.ResolverFanoutSubscription("X");

        Assert.AreEqual(2, subscription.Rules.Count);

        var from = subscription.Rules.Single(rule => rule.Name == "from-X");
        Assert.AreEqual("user.To = 'Resolver'", from.Filter);
        Assert.AreEqual("SET user.From = 'X'; SET user.NimBusSource = 'X'", from.Action);

        var to = subscription.Rules.Single(rule => rule.Name == "to-X");
        Assert.AreEqual("user.To = 'X'", to.Filter);
        Assert.AreEqual("SET user.NimBusSource = 'X'", to.Action);
    }

    [TestMethod]
    public void NimBusSource_IsAUserPropertyName()
    {
        Assert.AreEqual("NimBusSource", UserPropertyName.NimBusSource.ToString());
    }

    [TestMethod]
    public void ForEndpointTopic_AddsAReplyForwarderForEveryRequesterThatForwardsToTheEndpoint()
    {
        var platform = new StampPlatform();

        var onX = ReplyForwarders(platform, nameof(StampX));
        var onBilling = ReplyForwarders(platform, nameof(StampBilling));

        // Billing produces what X consumes, so Billing's requests reach X and X replies to Billing.
        var billingReply = onX.Single();
        AssertReplyForwarder(billingReply, requester: nameof(StampBilling), responder: nameof(StampX));

        // X (event forwarder) and Agent (dynamic forward) both forward to Billing.
        Assert.AreSequenceEqual(
            new[] { "StampAgent-reply", "StampX-reply" },
            onBilling.Select(subscription => subscription.Name).ToArray());
        AssertReplyForwarder(onBilling[0], requester: nameof(StampAgent), responder: nameof(StampBilling));
        AssertReplyForwarder(onBilling[1], requester: nameof(StampX), responder: nameof(StampBilling));
    }

    [TestMethod]
    public void ForEndpointTopic_AddsNoReplyForwarderWithoutAForwarderOrTowardsItself()
    {
        var platform = new StampPlatform();

        Assert.IsEmpty(ReplyForwarders(platform, nameof(StampLoner)), "A self-consumed type is no request path.");
        Assert.IsEmpty(ReplyForwarders(platform, nameof(StampAgent)), "Nobody forwards to Agent.");
        Assert.DoesNotContain(
            subscription => subscription.Name == "StampLoner-reply",
            TopologyDescriptor.ForEndpointTopic(platform.Endpoints.Single(e => e.Id == nameof(StampX)), platform));
    }

    private static void AssertReplyForwarder(ExpectedSubscription subscription, string requester, string responder)
    {
        Assert.AreEqual($"{requester}-reply", subscription.Name);
        Assert.IsFalse(subscription.RequiresSession);
        Assert.AreEqual(requester, subscription.ForwardTo);
        var rule = Assert.ContainsSingle(subscription.Rules);
        Assert.AreEqual($"user.To = '{requester}-reply'", rule.Filter);
        Assert.AreEqual($"SET user.From = '{responder}'", rule.Action);
    }

    private static List<ExpectedSubscription> ReplyForwarders(StampPlatform platform, string endpointId)
    {
        var endpoint = platform.Endpoints.Single(e => e.Id == endpointId);
        return TopologyDescriptor.ForEndpointTopic(endpoint, platform)
            .Where(subscription => subscription.ForwardTo is not null
                && subscription.Name.EndsWith(TopologyDescriptor.ReplySubscriptionSuffix, StringComparison.Ordinal))
            .ToList();
    }
}
