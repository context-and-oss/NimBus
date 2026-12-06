#pragma warning disable CA1707, CA2007

using System.Collections.Concurrent;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Logging.Abstractions;
using NimBus.Core;
using NimBus.Core.Messages;
using NimBus.Core.Messages.Exceptions;
using NimBus.SDK.Hosting;
using NimBus.ServiceBus;

namespace NimBus.ServiceBusEmulator.Tests;

/// <summary>
/// A message that fails with <see cref="TransientException"/> on every delivery is dead-lettered
/// by NimBus on the last delivery the subscription allows, with a dead-letter notification for
/// the Resolver, rather than by the broker with <c>MaxDeliveryCountExceeded</c> and no
/// notification. Runs the production receive path: <see cref="NimBusReceiverHostedService"/>
/// drives a <see cref="ServiceBusSessionProcessor"/> into <see cref="ServiceBusAdapter"/> and
/// <see cref="MessageHandler"/>.
/// </summary>
[TestClass]
public sealed class TransientRetriesExhaustedTests
{
    [TestMethod]
    [TestCategory("CommonFidelity")]
    // Nine abandons back off 1 + 2 + 4 + 8 + 16 + 30 * 4 = 151 seconds on the production path.
    [Timeout(300_000)]
    public async Task Transient_failure_on_every_delivery_is_dead_lettered_by_NimBus_with_a_notification()
    {
        await using var emulator = await EmulatorProcess.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(270));
        var entityName = $"exhausted-{Guid.NewGuid():N}";
        var admin = new ServiceBusAdministrationClient(emulator.ConnectionString);
        await admin.CreateTopicAsync(entityName, timeout.Token);
        await admin.CreateSubscriptionAsync(
            new CreateSubscriptionOptions(entityName, "consumer")
            {
                RequiresSession = true,
                MaxDeliveryCount = Constants.ServiceBusMaxDeliveryCount,
            },
            timeout.Token);
        await using var client = new ServiceBusClient(emulator.ConnectionString);
        await using (var sender = client.CreateSender(entityName))
        {
            await sender.SendMessageAsync(Event("E1"), timeout.Token);
        }

        var responses = new CapturingSender();
        var handler = new AlwaysTransientHandler(new ResponseService(responses));
        var adapter = new ServiceBusAdapter(handler, client, $"{entityName}/consumer");
        var receiver = new NimBusReceiverHostedService(
            client,
            adapter,
            new NimBusReceiverOptions
            {
                TopicName = entityName,
                SubscriptionName = "consumer",
                MaxConcurrentSessions = 1,
                SessionIdleTimeout = TimeSpan.FromSeconds(3),
            },
            NullLogger<NimBusReceiverHostedService>.Instance);

        ServiceBusReceivedMessage? deadLetter;
        await receiver.StartAsync(timeout.Token);
        try
        {
            await using var deadLetters = client.CreateReceiver(
                entityName, "consumer", new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
            deadLetter = null;
            while (deadLetter is null)
            {
                deadLetter = await deadLetters.ReceiveMessageAsync(TimeSpan.FromSeconds(5), timeout.Token);
            }

            await deadLetters.CompleteMessageAsync(deadLetter, CancellationToken.None);
        }
        finally
        {
            await receiver.StopAsync(CancellationToken.None);
            receiver.Dispose();
        }

        Assert.AreEqual("E1", deadLetter.MessageId);
        Assert.AreEqual(MessageHandler.TransientRetriesExhaustedReason, deadLetter.DeadLetterReason);
        Assert.AreEqual(Constants.ServiceBusMaxDeliveryCount, handler.Deliveries);

        var notification = responses.Sent.SingleOrDefault(m => m.DeadLetterReason is not null);
        Assert.IsNotNull(notification, "A dead-letter response for E1 must be published for the Resolver.");
        Assert.AreEqual("E1", notification.EventId);
        Assert.AreEqual(MessageHandler.TransientRetriesExhaustedReason, notification.DeadLetterReason);
        Assert.IsFalse(string.IsNullOrEmpty(notification.DeadLetterErrorDescription));
        await admin.DeleteTopicAsync(entityName, CancellationToken.None);
    }

    private static Azure.Messaging.ServiceBus.ServiceBusMessage Event(string eventId) =>
        new(BinaryData.FromString("{}"))
        {
            MessageId = eventId,
            SessionId = "S",
            ApplicationProperties =
            {
                [nameof(UserPropertyName.MessageType)] = nameof(MessageType.EventRequest),
                [nameof(UserPropertyName.EventId)] = eventId,
            },
        };

    private sealed class AlwaysTransientHandler(IResponseService responseService)
        : MessageHandler(NullLogger.Instance, pipeline: null, lifecycleNotifier: null, responseService)
    {
        private int _deliveries;

        public int Deliveries => Volatile.Read(ref _deliveries);

        public override Task HandleEventRequest(IMessageContext messageContext, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _deliveries);
            throw new TransientException("Simulated transient failure.");
        }
    }

    private sealed class CapturingSender : ISender
    {
        public ConcurrentQueue<IMessage> Sent { get; } = new();

        public Task Send(IMessage message, int messageEnqueueDelay = 0, CancellationToken cancellationToken = default)
        {
            Sent.Enqueue(message);
            return Task.CompletedTask;
        }

        public Task Send(IEnumerable<IMessage> messages, int messageEnqueueDelay = 0, CancellationToken cancellationToken = default)
        {
            foreach (var message in messages)
            {
                Sent.Enqueue(message);
            }

            return Task.CompletedTask;
        }

        public Task<long> ScheduleMessage(IMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CancelScheduledMessage(long sequenceNumber, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
