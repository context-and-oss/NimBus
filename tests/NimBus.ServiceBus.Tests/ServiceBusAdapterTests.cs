#pragma warning disable CA1707, CA2007
using Azure.Messaging.ServiceBus;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using NimBus.Core.Messages;
using NimBus.ServiceBus;
using NimBus.Testing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NimBus.ServiceBus.Tests;

[TestClass]
public class ServiceBusAdapterTests
{
    [TestMethod]
    public async Task Handle_WithMessageAndSessionActions_BuildsContextAndInvokesHandler()
    {
        var handler = new RecordingMessageHandler();
        var sut = new ServiceBusAdapter(handler, new RecordingServiceBusClient(), "orders/subscription-a");
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(messageId: "message-1", sessionId: "session-1");

        await sut.Handle(message, ServiceBusTestDoubles.CreateMessageActions(), ServiceBusTestDoubles.CreateSessionActions());

        Assert.AreEqual(1, handler.CallCount);
        Assert.IsNotNull(handler.LastContext);
        Assert.AreEqual("session-1", handler.LastContext.SessionId);
    }

    [TestMethod]
    public async Task Handle_WithMessageAndSessionActions_CompletesAHandledMessage()
    {
        var bus = new InMemoryMessageBus();
        var eventHandler = new CountingEventContextHandler();
        var messageHandler = new StrictMessageHandler(eventHandler, new ResponseService(bus), NullLogger.Instance);
        var sut = new ServiceBusAdapter(messageHandler, new RecordingServiceBusClient(), "orders/subscription-a");
        var message = CreateValidEventRequest();
        var messageActions = new SettlementRecordingMessageActions();

        await sut.Handle(message, messageActions, new StateCapableSessionActions());

        Assert.AreEqual(1, eventHandler.HandleCalls);
        Assert.HasCount(1, bus.SentMessages);
        Assert.AreEqual(MessageType.ResolutionResponse, bus.SentMessages[0].MessageType);
        Assert.IsNull(bus.SentMessages[0].DeadLetterReason);
        Assert.AreSame(message, messageActions.Completed.Single());
        Assert.IsEmpty(messageActions.DeadLettered);
    }

    // The handler succeeded and its outcome was sent, but neither settlement call reaches the
    // broker: the resolver hears about the failure and the delivery ends without an exception.
    [TestMethod]
    public async Task Handle_WhenEverySettlementFails_ReportsTheDeadLetterAndDoesNotThrow()
    {
        var bus = new InMemoryMessageBus();
        var eventHandler = new CountingEventContextHandler();
        var messageHandler = new StrictMessageHandler(eventHandler, new ResponseService(bus), NullLogger.Instance);
        var sut = new ServiceBusAdapter(messageHandler, new RecordingServiceBusClient(), "orders/subscription-a");
        var messageActions = new SettlementRecordingMessageActions { SettlementException = new InvalidOperationException("cannot settle") };

        await sut.Handle(CreateValidEventRequest(), messageActions, new StateCapableSessionActions());

        Assert.AreEqual(1, eventHandler.HandleCalls);
        Assert.HasCount(1, messageActions.Completed);
        Assert.HasCount(1, messageActions.DeadLettered);
        Assert.HasCount(2, bus.SentMessages);
        Assert.AreEqual(MessageType.ResolutionResponse, bus.SentMessages[0].MessageType);
        Assert.IsNull(bus.SentMessages[0].DeadLetterReason);
        Assert.AreEqual(MessageType.ErrorResponse, bus.SentMessages[1].MessageType);
        Assert.AreEqual("Failed to handle message.", bus.SentMessages[1].DeadLetterReason);
    }

    [TestMethod]
    public async Task Handle_WithSessionReceiver_BuildsContextAndInvokesHandler()
    {
        var handler = new RecordingMessageHandler();
        var sut = new ServiceBusAdapter(handler);
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(messageId: "message-1", sessionId: "session-1");

        await sut.Handle(message, new RecordingServiceBusSessionReceiver());

        Assert.AreEqual(1, handler.CallCount);
        Assert.IsNotNull(handler.LastContext);
        Assert.AreEqual("session-1", handler.LastContext.SessionId);
    }

    [TestMethod]
    public async Task Handle_WhenHandlerThrows_PropagatesException()
    {
        var sut = new ServiceBusAdapter(new ThrowingMessageHandler());
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(messageId: "message-1", sessionId: "session-1");

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            sut.Handle(message, new RecordingServiceBusSessionReceiver()));

        Assert.AreEqual("boom", exception.Message);
    }

    private static ServiceBusReceivedMessage CreateValidEventRequest()
    {
        var content = new MessageContent { EventContent = new EventContent { EventTypeId = "OrderPlaced", EventJson = "{}" } };

        return ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString(JsonConvert.SerializeObject(content)),
            messageId: "msg-1",
            sessionId: "session-1",
            properties: new Dictionary<string, object>
            {
                { "EventId", "event-1" },
                { "To", "orders" },
                { "From", "StorefrontEndpoint" },
                { "MessageType", "EventRequest" },
                { "OriginatingMessageId", "self" },
                { "ParentMessageId", "self" },
                { "OriginatingFrom", "StorefrontEndpoint" },
                { "EventTypeId", "OrderPlaced" },
                { "RetryCount", 0 },
            });
    }

    private sealed class CountingEventContextHandler : IEventContextHandler
    {
        public int HandleCalls { get; private set; }

        public Task Handle(IMessageContext context, CancellationToken cancellationToken = default)
        {
            HandleCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingMessageHandler : IMessageHandler
    {
        public int CallCount { get; private set; }
        public IMessageContext? LastContext { get; private set; }

        public Task Handle(IMessageContext messageContext, System.Threading.CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastContext = messageContext;
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingMessageHandler : IMessageHandler
    {
        public Task Handle(IMessageContext messageContext, System.Threading.CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("boom");
    }
}
