#pragma warning disable CA1707, CA2007
using Azure.Messaging.ServiceBus;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;

namespace NimBus.ServiceBus.Tests;

/// <summary>
/// Replies travel through the responder's own topic and are forwarded to the requester by the
/// <c>{requester}-reply</c> forwarder, so a worker needs Send on its own topic only. The wire
/// shape the requester's reply subscription matches is unchanged.
/// </summary>
[TestClass]
public sealed class ReplyDispatcherTests
{
    [TestMethod]
    public async Task SendReplyAsync_SendsToTheResponderTopicWithTheUnchangedWireShape()
    {
        var client = new RecordingServiceBusClient();
        await using var dispatcher = new ReplyDispatcher(client);

        await dispatcher.SendReplyAsync(new ReplyMessage("P", "reply-session-1")
        {
            ResponderEndpoint = "C",
            CorrelationId = "correlation-1",
            PayloadJson = "{\"ok\":true}",
        });

        Assert.AreEqual("C", client.LastSenderEntityPath, "The reply goes to the responder's own topic, not P's.");
        var sent = Assert.ContainsSingle(client.Sender.SentMessages);
        Assert.AreEqual("P-reply", sent.ApplicationProperties["To"]);
        Assert.AreEqual("reply-session-1", sent.SessionId);
        Assert.AreEqual("correlation-1", sent.CorrelationId);
        Assert.AreEqual(ReplyConstants.ReplyTimeToLive, sent.TimeToLive);
        Assert.AreEqual(ReplyConstants.StatusSuccess, sent.ApplicationProperties[ReplyConstants.ReplyStatusProperty]);
        Assert.IsFalse(sent.ApplicationProperties.ContainsKey(ReplyConstants.ErrorTypeProperty));
        Assert.AreEqual("{\"ok\":true}", sent.Body.ToString());
    }

    [TestMethod]
    public async Task SendReplyAsync_ErrorReply_KeepsTheErrorPropertiesOnTheResponderTopic()
    {
        var client = new RecordingServiceBusClient();
        await using var dispatcher = new ReplyDispatcher(client);

        await dispatcher.SendReplyAsync(new ReplyMessage("P", "reply-session-2")
        {
            ResponderEndpoint = "C",
            CorrelationId = "correlation-2",
            IsError = true,
            ErrorType = "System.InvalidOperationException",
            ErrorText = "boom",
        });

        Assert.AreEqual("C", client.LastSenderEntityPath);
        var sent = Assert.ContainsSingle(client.Sender.SentMessages);
        Assert.AreEqual("P-reply", sent.ApplicationProperties["To"]);
        Assert.AreEqual(ReplyConstants.StatusError, sent.ApplicationProperties[ReplyConstants.ReplyStatusProperty]);
        Assert.AreEqual("System.InvalidOperationException", sent.ApplicationProperties[ReplyConstants.ErrorTypeProperty]);
        Assert.AreEqual("boom", sent.ApplicationProperties[ReplyConstants.ErrorTextProperty]);
        Assert.AreEqual(ReplyConstants.ReplyTimeToLive, sent.TimeToLive);
    }

    [TestMethod]
    public async Task SendReplyAsync_WithoutAResponderOnTheReply_UsesTheDispatcherEndpoint()
    {
        var client = new RecordingServiceBusClient();
        await using var dispatcher = new ReplyDispatcher(client, "C");

        await dispatcher.SendReplyAsync(new ReplyMessage("P", "reply-session-3"));

        Assert.AreEqual("C", client.LastSenderEntityPath);
    }

    [TestMethod]
    public async Task SendReplyAsync_TheReplyResponderWinsOverTheDispatcherEndpoint()
    {
        // A process hosting several endpoints replies through the endpoint that took the request.
        var client = new RecordingServiceBusClient();
        await using var dispatcher = new ReplyDispatcher(client, "C");

        await dispatcher.SendReplyAsync(new ReplyMessage("P", "reply-session-4") { ResponderEndpoint = "D" });

        Assert.AreEqual("D", client.LastSenderEntityPath);
    }

    [TestMethod]
    public void MessageContext_ReadsTheStampedSource()
    {
        var stamped = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: new BinaryData("{}"),
            properties: new Dictionary<string, object> { ["NimBusSource"] = "X" });
        var unstamped = ServiceBusModelFactory.ServiceBusReceivedMessage(body: new BinaryData("{}"));

        Assert.AreEqual("X", new MessageContext(new ServiceBusMessage(stamped), new InertServiceBusSession()).NimBusSource);
        Assert.IsNull(new MessageContext(new ServiceBusMessage(unstamped), new InertServiceBusSession()).NimBusSource);
    }
}
