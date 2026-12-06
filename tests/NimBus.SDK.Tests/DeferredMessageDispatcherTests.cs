#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.SDK.Hosting;

namespace NimBus.SDK.Tests;

/// <summary>
/// Coverage for <see cref="DeferredMessageDispatcher.ProcessAsync"/> — the
/// host-agnostic body that the Worker BackgroundService and the Azure
/// Functions trigger class both call. Centralising SessionId extraction +
/// SessionCannotBeLocked handling means these tests are the single source of
/// truth for that behaviour; the host shells just map the outcome.
/// </summary>
[TestClass]
public class DeferredMessageDispatcherTests
{
    [TestMethod]
    public async Task DeadLetter_when_session_id_missing_on_both_sources()
    {
        var processor = new RecordingProcessor();
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(); // no SessionId, no application property

        var outcome = await DeferredMessageDispatcher.ProcessAsync(message, processor, "EndpointA");

        Assert.AreEqual(DeferredMessageDispatchAction.DeadLetter, outcome.Action);
        Assert.AreEqual("No SessionId", outcome.DeadLetterReason);
        Assert.AreEqual(0, processor.Calls.Count, "Processor must not be invoked when the trigger has no session id.");
    }

    [TestMethod]
    public async Task Prefers_broker_session_id_over_application_property()
    {
        // Normal NimBus wire shape: ServiceBusMessage.SessionId is populated;
        // there is no "SessionId" application property (MessageHelper.cs:92).
        var processor = new RecordingProcessor();
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            sessionId: "broker-session",
            properties: new Dictionary<string, object> { ["SessionId"] = "app-prop-session" });

        var outcome = await DeferredMessageDispatcher.ProcessAsync(message, processor, "EndpointA");

        Assert.AreEqual(DeferredMessageDispatchAction.Complete, outcome.Action);
        Assert.AreEqual(1, processor.Calls.Count);
        Assert.AreEqual("broker-session", processor.Calls[0].SessionId,
            "When both sources carry a value the broker-level SessionId must win — the application-property branch is tolerance only.");
    }

    [TestMethod]
    public async Task Falls_back_to_application_property_when_broker_session_id_absent()
    {
        // Tolerance path: a hand-published trigger or third-party producer
        // might write the SessionId as an application property only.
        var processor = new RecordingProcessor();
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            properties: new Dictionary<string, object> { ["SessionId"] = "app-prop-session" });

        var outcome = await DeferredMessageDispatcher.ProcessAsync(message, processor, "EndpointA");

        Assert.AreEqual(DeferredMessageDispatchAction.Complete, outcome.Action);
        Assert.AreEqual(1, processor.Calls.Count);
        Assert.AreEqual("app-prop-session", processor.Calls[0].SessionId);
    }

    [TestMethod]
    public async Task Complete_on_successful_processor_invocation()
    {
        var processor = new RecordingProcessor();
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(sessionId: "session-1");

        var outcome = await DeferredMessageDispatcher.ProcessAsync(message, processor, "EndpointA");

        Assert.AreEqual(DeferredMessageDispatchAction.Complete, outcome.Action);
        Assert.IsNull(outcome.DeadLetterReason);
        Assert.AreEqual(1, processor.Calls.Count);
        Assert.AreEqual("session-1", processor.Calls[0].SessionId);
        Assert.AreEqual("EndpointA", processor.Calls[0].TopicName);
    }

    [TestMethod]
    public async Task Complete_without_retry_when_a_legacy_processor_throws_SessionCannotBeLocked()
    {
        // A third-party processor that implements only the three-argument method has no way
        // to schedule a retry; the dispatcher keeps completing its trigger, as before.
        var processor = new RecordingProcessor
        {
            Throw = () => new ServiceBusException("locked elsewhere", ServiceBusFailureReason.SessionCannotBeLocked),
        };
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(sessionId: "session-1");

        var outcome = await DeferredMessageDispatcher.ProcessAsync(message, processor, "EndpointA");

        Assert.AreEqual(DeferredMessageDispatchAction.Complete, outcome.Action);
        Assert.IsNull(outcome.DeadLetterReason);
    }

    [TestMethod]
    [DataRow(null, 0, DisplayName = "No retry data: first attempt")]
    [DataRow(7, 7)]
    [DataRow(7L, 7)]
    [DataRow("7", 7)]
    [DataRow("not-a-number", 0)]
    [DataRow(-3, 0)]
    public async Task Passes_the_retry_count_carried_on_the_trigger(object? carried, int expected)
    {
        var processor = new RetryAwareProcessor(DeferredDrainOutcome.Drained);
        var properties = new Dictionary<string, object>();
        if (carried is not null)
            properties[DeferredDrainRetry.RetryCountPropertyName] = carried;
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(sessionId: "session-1", properties: properties);

        await DeferredMessageDispatcher.ProcessAsync(message, processor, "EndpointA");

        CollectionAssert.AreEqual(new[] { ("session-1", "EndpointA", expected) }, processor.Calls);
    }

    [TestMethod]
    public async Task Complete_when_the_processor_scheduled_a_retry()
    {
        var processor = new RetryAwareProcessor(DeferredDrainOutcome.RetryScheduled);
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(sessionId: "session-1");

        var outcome = await DeferredMessageDispatcher.ProcessAsync(message, processor, "EndpointA");

        Assert.AreEqual(DeferredMessageDispatchAction.Complete, outcome.Action);
        Assert.IsNull(outcome.DeadLetterReason);
    }

    [TestMethod]
    public async Task DeadLetter_with_DeferredSessionBusy_when_the_session_stayed_locked_through_every_retry()
    {
        var processor = new RetryAwareProcessor(DeferredDrainOutcome.SessionBusy);
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            sessionId: "session-1",
            properties: new Dictionary<string, object> { [DeferredDrainRetry.RetryCountPropertyName] = DeferredDrainRetry.MaxRetries });

        var outcome = await DeferredMessageDispatcher.ProcessAsync(message, processor, "EndpointA");

        Assert.AreEqual(DeferredMessageDispatchAction.DeadLetter, outcome.Action);
        Assert.AreEqual("DeferredSessionBusy", outcome.DeadLetterReason);
    }

    [TestMethod]
    public async Task Surfaces_other_exceptions_to_the_caller()
    {
        var processor = new RecordingProcessor
        {
            Throw = () => new InvalidOperationException("boom"),
        };
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(sessionId: "session-1");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            DeferredMessageDispatcher.ProcessAsync(message, processor, "EndpointA"));
    }

    /// <summary>A processor that implements the retry-aware drain and returns a fixed outcome.</summary>
    private sealed class RetryAwareProcessor(DeferredDrainOutcome outcome) : IDeferredMessageProcessor
    {
        public List<(string SessionId, string TopicName, int Retries)> Calls { get; } = new();

        public Task ProcessDeferredMessagesAsync(string sessionId, string topicName, CancellationToken cancellationToken = default) =>
            throw new AssertFailedException("The dispatcher must call the retry-aware drain.");

        public Task<DeferredDrainOutcome> DrainDeferredSessionAsync(string sessionId, string topicName, int contendedRetries, CancellationToken cancellationToken = default)
        {
            Calls.Add((sessionId, topicName, contendedRetries));
            return Task.FromResult(outcome);
        }
    }

    /// <summary>
    /// Recording fake for <see cref="IDeferredMessageProcessor"/> — does not exercise
    /// the real Service Bus path; we're only asserting on dispatcher behaviour.
    /// </summary>
    private sealed class RecordingProcessor : IDeferredMessageProcessor
    {
        public List<(string SessionId, string TopicName)> Calls { get; } = new();
        public Func<Exception>? Throw { get; set; }

        public Task ProcessDeferredMessagesAsync(string sessionId, string topicName, CancellationToken cancellationToken = default)
        {
            Calls.Add((sessionId, topicName));
            if (Throw is not null) throw Throw();
            return Task.CompletedTask;
        }
    }
}
