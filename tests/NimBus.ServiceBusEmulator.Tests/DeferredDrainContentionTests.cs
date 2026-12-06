#pragma warning disable CA1707, CA2007

using System.Collections.Concurrent;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Logging;
using NimBus.Core.Messages;
using NimBus.SDK.Hosting;
using NimBus.ServiceBus;
using NimBus.ServiceBus.Provisioning;

namespace NimBus.ServiceBusEmulator.Tests;

/// <summary>
/// A drain trigger that finds its <c>Deferred</c> session locked by another receiver
/// (<c>SessionCannotBeLocked</c>) must not be read as "nothing parked". Runs the real
/// <see cref="DeferredMessageProcessorHostedService"/> and <see cref="DeferredMessageProcessor"/>
/// against the emulator: the drain is retried by a scheduled trigger and replays the parked
/// messages once the other receiver lets go, with no further message published by the test.
/// </summary>
[TestClass]
public sealed class DeferredDrainContentionTests
{
    private const string SessionId = "order-42";

    [TestMethod]
    [Timeout(150_000)]
    public async Task Drain_of_a_session_held_elsewhere_is_retried_and_replays_after_release()
    {
        await using var emulator = await EmulatorProcess.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var endpoint = $"drain-{Guid.NewGuid():N}";
        var admin = new ServiceBusAdministrationClient(emulator.ConnectionString);
        await admin.CreateTopicAsync(endpoint, timeout.Token);
        await CreateSubscriptionAsync(admin, endpoint, endpoint, requiresSession: true, TopologyDescriptor.ToFilter(endpoint), timeout.Token);
        await CreateSubscriptionAsync(admin, endpoint, TopologyDescriptor.DeferredSubscription(isEmulator: true), timeout.Token);
        await CreateSubscriptionAsync(admin, endpoint, TopologyDescriptor.DeferredProcessorSubscription(), timeout.Token);

        await using var client = new ServiceBusClient(emulator.ConnectionString);
        await using var topic = client.CreateSender(endpoint);

        // Two messages parked behind a failure, in the order the endpoint parks them.
        await topic.SendMessagesAsync(new[] { Parked("E1", 1), Parked("E2", 2) }, timeout.Token);

        // Receiver A, a drain on another replica, holds the Deferred session.
        var holder = await client.AcceptSessionAsync(endpoint, Constants.DeferredSubscriptionName, SessionId, cancellationToken: timeout.Token);

        var logger = new RecordingLogger();
        await using var drain = new SignallingProcessor(new DeferredMessageProcessor(client, null, logger));
        var host = new DeferredMessageProcessorHostedService(
            client,
            drain,
            new DeferredMessageProcessorHostedServiceOptions(endpoint, Constants.DeferredProcessorId, MaxConcurrentCalls: 1),
            logger.For<DeferredMessageProcessorHostedService>());
        await host.StartAsync(timeout.Token);
        try
        {
            // The one trigger this test publishes.
            await topic.SendMessageAsync(Trigger(), timeout.Token);

            // While A holds the session: nothing replayed, the trigger not dead-lettered, no Error.
            Assert.AreEqual(DeferredDrainOutcome.RetryScheduled, await drain.NextOutcome(timeout.Token));
            await using (var deadLetters = client.CreateReceiver(endpoint, Constants.DeferredProcessorId, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter }))
            {
                Assert.AreEqual(0, (await deadLetters.PeekMessagesAsync(10, cancellationToken: timeout.Token)).Count);
            }

            await using (var endpointReceiver = client.CreateReceiver(endpoint, endpoint))
            {
                Assert.AreEqual(0, (await endpointReceiver.PeekMessagesAsync(10, cancellationToken: timeout.Token)).Count, "Nothing is replayed while A holds the session.");
            }

            Assert.AreEqual(0, logger.Entries.Count(e => e.Level >= LogLevel.Error));

            // A releases the session; a retry trigger, not a new message, replays what is parked.
            await holder.DisposeAsync();
            var released = DateTimeOffset.UtcNow;

            await using var replays = await client.AcceptSessionAsync(endpoint, endpoint, SessionId, cancellationToken: timeout.Token);
            var received = new List<ServiceBusReceivedMessage>();
            while (received.Count < 2 && DateTimeOffset.UtcNow - released < TimeSpan.FromSeconds(60))
            {
                received.AddRange(await replays.ReceiveMessagesAsync(2 - received.Count, TimeSpan.FromSeconds(5), timeout.Token));
            }

            var elapsed = DateTimeOffset.UtcNow - released;
            Assert.AreEqual(2, received.Count, $"Replays received within {elapsed}: {received.Count}.");
            Assert.IsTrue(elapsed <= TimeSpan.FromSeconds(60), $"Replayed {elapsed} after release.");
            CollectionAssert.AreEqual(
                new object[] { 1, 2 },
                received.Select(m => m.ApplicationProperties[nameof(UserPropertyName.DeferralSequence)]).ToArray());
            CollectionAssert.AreEqual(
                new object[] { "E1", "E2" },
                received.Select(m => m.ApplicationProperties[nameof(UserPropertyName.EventId)]).ToArray());
            Assert.AreEqual(0, logger.Entries.Count(e => e.Level >= LogLevel.Error),
                string.Join(Environment.NewLine, logger.Entries.Select(e => e.Message)));
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
            host.Dispose();
        }

        await admin.DeleteTopicAsync(endpoint, CancellationToken.None);
    }

    private static Task CreateSubscriptionAsync(ServiceBusAdministrationClient admin, string topic, ExpectedSubscription subscription, CancellationToken cancellationToken) =>
        CreateSubscriptionAsync(admin, topic, subscription.Name, subscription.RequiresSession, subscription.Rules.Single().Filter, cancellationToken);

    private static Task CreateSubscriptionAsync(ServiceBusAdministrationClient admin, string topic, string name, bool requiresSession, string filter, CancellationToken cancellationToken) =>
        admin.CreateSubscriptionAsync(
            new CreateSubscriptionOptions(topic, name) { RequiresSession = requiresSession },
            new CreateRuleOptions("$Default", new SqlRuleFilter(filter)),
            cancellationToken);

    private static Azure.Messaging.ServiceBus.ServiceBusMessage Parked(string eventId, int deferralSequence) =>
        new(BinaryData.FromString("{}"))
        {
            MessageId = eventId,
            SessionId = SessionId,
            ApplicationProperties =
            {
                [nameof(UserPropertyName.To)] = Constants.DeferredSubscriptionName,
                [nameof(UserPropertyName.OriginalSessionId)] = SessionId,
                [nameof(UserPropertyName.DeferralSequence)] = deferralSequence,
                [nameof(UserPropertyName.MessageType)] = nameof(MessageType.EventRequest),
                [nameof(UserPropertyName.EventId)] = eventId,
            },
        };

    private static Azure.Messaging.ServiceBus.ServiceBusMessage Trigger() =>
        MessageHelper.ToServiceBusMessage(new Message
        {
            To = Constants.DeferredProcessorId,
            SessionId = SessionId,
            MessageType = MessageType.ProcessDeferredRequest,
            MessageContent = new MessageContent(),
            CorrelationId = Guid.NewGuid().ToString(),
        });

    /// <summary>Forwards to the real processor and reports each drain's outcome.</summary>
    private sealed class SignallingProcessor(DeferredMessageProcessor inner) : IDeferredMessageProcessor, IAsyncDisposable
    {
        private readonly System.Threading.Channels.Channel<DeferredDrainOutcome> _outcomes =
            System.Threading.Channels.Channel.CreateUnbounded<DeferredDrainOutcome>();

        public Task ProcessDeferredMessagesAsync(string sessionId, string topicName, CancellationToken cancellationToken = default) =>
            inner.ProcessDeferredMessagesAsync(sessionId, topicName, cancellationToken);

        public async Task<DeferredDrainOutcome> DrainDeferredSessionAsync(string sessionId, string topicName, int contendedRetries, CancellationToken cancellationToken = default)
        {
            var outcome = await inner.DrainDeferredSessionAsync(sessionId, topicName, contendedRetries, cancellationToken);
            _outcomes.Writer.TryWrite(outcome);
            return outcome;
        }

        public async Task<DeferredDrainOutcome> NextOutcome(CancellationToken cancellationToken) =>
            await _outcomes.Reader.ReadAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed record LogEntry(LogLevel Level, string Message);

    private class RecordingLogger : ILogger
    {
        private readonly ConcurrentQueue<LogEntry> _entries;

        public RecordingLogger()
            : this(new ConcurrentQueue<LogEntry>())
        {
        }

        protected RecordingLogger(ConcurrentQueue<LogEntry> entries) => _entries = entries;

        public IReadOnlyList<LogEntry> Entries => _entries.ToList();

        public ILogger<T> For<T>() => new Typed<T>(_entries);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue(new LogEntry(logLevel, formatter(state, exception)));

        private sealed class Typed<T>(ConcurrentQueue<LogEntry> entries) : RecordingLogger(entries), ILogger<T>;
    }
}
