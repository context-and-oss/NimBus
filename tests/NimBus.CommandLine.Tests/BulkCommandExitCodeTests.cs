#pragma warning disable CA1707, CA2007
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using NimBus.CommandLine.Models;
using NimBus.Core.Messages;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// A bulk <c>nb</c> command that fails on some items keeps going with the rest, prints an
/// "N of M failed" summary and exits 2, so a script can tell a partial failure from success.
/// Before, <c>container skip</c> caught every failure and exited 0, and the other commands either
/// stopped at the first failure or ignored a store that reported nothing changed.
/// </summary>
[DoNotParallelize]
[TestClass]
public sealed class BulkCommandExitCodeTests
{
    private const string Endpoint = "Crm";

    [TestCleanup]
    public void ResetInteractivity() => Confirmation.IsInteractive = () => false;

    [TestMethod]
    public async Task Outcome_exits_0_when_every_item_succeeds_and_2_when_any_fails()
    {
        var outcome = new BulkOutcome("items");
        await outcome.RunAsync("first", () => Task.CompletedTask);
        await outcome.RunAsync("second", () => Task.FromResult(true));
        Assert.AreEqual(ExitCodes.Success, outcome.ExitCode);

        await outcome.RunAsync("third", () => Task.FromException(new InvalidOperationException("boom")));
        await outcome.RunAsync("fourth", () => Task.FromResult(false));
        await outcome.RunAsync("fifth", () => Task.CompletedTask);

        Assert.AreEqual(3, outcome.Succeeded);
        Assert.AreEqual(2, outcome.Failed);
        Assert.AreEqual(5, outcome.Attempted);
        Assert.AreEqual(ExitCodes.PartialFailure, outcome.ExitCode);
    }

    [TestMethod]
    public async Task Outcome_summary_reads_N_of_M_failed()
    {
        var outcome = new BulkOutcome("deletions");
        await outcome.RunAsync("a", () => Task.CompletedTask);
        await outcome.RunAsync("b", () => Task.FromException(new InvalidOperationException("boom")));
        outcome.Keep();

        var output = CaptureOut(outcome.WriteSummary);

        StringAssert.Contains(output, "1 of 2 deletions failed.", StringComparison.Ordinal);
        StringAssert.Contains(output, "1 left unchanged.", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Resubmit_carries_on_past_failures_and_exits_non_zero()
    {
        var store = EventStore.Create();
        store.Seed("ok", ResolutionStatus.Failed, updatedMinutesAgo: 60);
        store.Seed("archive-fails", ResolutionStatus.Failed, updatedMinutesAgo: 60);
        store.Seed("send-fails", ResolutionStatus.Failed, updatedMinutesAgo: 60);
        store.Seed("too-new", ResolutionStatus.Failed, updatedMinutesAgo: 1);
        store.ArchiveThrowsFor = "archive-fails";
        var manager = new RecordingResubmitManagerClient { FailFor = "send-fails" };

        var outcome = await Container.UpdateMessagesAndResubmit(
            manager,
            store.Store,
            Endpoint,
            ResolutionStatus.Failed);

        Assert.AreSequenceEqual(new[] { "ok", "archive-fails" }, manager.Resubmitted);
        Assert.AreSequenceEqual(new[] { "ok" }, store.Archived);
        Assert.AreEqual(1, outcome.Succeeded);
        Assert.AreEqual(2, outcome.Failed);
        Assert.AreEqual(1, outcome.Kept, "An event updated in the last ten minutes is left, not failed.");
        Assert.AreEqual(ExitCodes.PartialFailure, outcome.ExitCode);
    }

    [TestMethod]
    public async Task Session_delete_store_cleanup_carries_on_past_a_failed_row()
    {
        var store = EventStore.Create();
        store.Seed("evt-1", ResolutionStatus.Failed, sessionId: "s-1");
        store.Seed("evt-2", ResolutionStatus.Completed, sessionId: "s-1");
        store.Seed("evt-3", ResolutionStatus.Completed, sessionId: "s-1");
        store.Seed("other-session", ResolutionStatus.Completed, sessionId: "s-2");
        store.RemoveThrowsFor = "evt-1";
        var outcome = new BulkOutcome("session items");

        await NimBus.CommandLine.Endpoint.RemoveMessagesFromStore(store.Store, "s-1", Endpoint, outcome);

        Assert.AreSequenceEqual(new[] { "evt-2", "evt-3" }, store.Removed);
        Assert.AreEqual(1, outcome.Failed);
        Assert.AreEqual(ExitCodes.PartialFailure, outcome.ExitCode);
    }

    [TestMethod]
    public async Task Remove_deprecated_deletes_every_item_it_can_and_exits_non_zero()
    {
        var admin = new RecordingAdministrationClient { FailRule = "old-rule-1" };
        var topic = new TopicDto
        {
            Name = "crm",
            Subscriptions =
            [
                new SubscriptionDto
                {
                    Name = "crm",
                    TopicName = "crm",
                    Rules =
                    [
                        new RuleDto { Name = "old-rule-1", SubscriptionName = "crm", IsDeprecated = true },
                        new RuleDto { Name = "kept-rule", SubscriptionName = "crm" },
                        new RuleDto { Name = "old-rule-2", SubscriptionName = "crm", IsDeprecated = true },
                    ],
                },
                new SubscriptionDto { Name = "old-sub-1", TopicName = "crm", Rules = [], IsDeprecated = true },
                new SubscriptionDto { Name = "old-sub-2", TopicName = "crm", Rules = [], IsDeprecated = true },
            ],
        };

        var outcome = await NimBus.CommandLine.Endpoint.DeleteDeprecated(admin, "crm", topic);

        Assert.AreSequenceEqual(new[] { "rule crm/old-rule-2", "subscription old-sub-1", "subscription old-sub-2" }, admin.Deleted);
        Assert.AreEqual(3, outcome.Succeeded);
        Assert.AreEqual(1, outcome.Failed);
        Assert.AreEqual(ExitCodes.PartialFailure, outcome.ExitCode);
    }

    [TestMethod]
    public async Task Purge_with_yes_runs_without_a_prompt_counts_failures_and_exits_non_zero()
    {
        // Non-interactive: a prompt would throw, so this also proves --yes skips it.
        Confirmation.IsInteractive = () => false;
        var client = new PurgeServiceBusClient();
        client.Peekable.Add(Message(1, "s-1", ServiceBusMessageState.Deferred));
        client.Peekable.Add(Message(2, "s-1", ServiceBusMessageState.Deferred));
        client.Peekable.Add(Message(3, "s-2", ServiceBusMessageState.Active));
        client.Peekable.Add(Message(4, "s-3", ServiceBusMessageState.Deferred));
        client.Peekable.Add(Message(5, "s-3", ServiceBusMessageState.Deferred));
        client.FailCompleteFor.Add(1);
        client.FailAcceptFor.Add("s-3");

        var exitCode = await NimBus.CommandLine.Endpoint.PurgeSubscription(client, "crm", "crm", [], before: null, assumeYes: true);

        Assert.AreEqual(ExitCodes.PartialFailure, exitCode);
        Assert.AreSequenceEqual(new long[] { 2, 3 }, client.Completed.Order().ToArray(),
            "A failed completion and a session that can't be accepted don't stop the other messages.");
    }

    [TestMethod]
    public async Task Purge_exits_0_when_every_message_is_removed()
    {
        var client = new PurgeServiceBusClient();
        client.Peekable.Add(Message(1, "s-1", ServiceBusMessageState.Deferred));
        client.Peekable.Add(Message(2, "s-2", ServiceBusMessageState.Active));

        var exitCode = await NimBus.CommandLine.Endpoint.PurgeSubscription(client, "crm", "crm", [], before: null, assumeYes: true);

        Assert.AreEqual(ExitCodes.Success, exitCode);
        Assert.AreSequenceEqual(new long[] { 1, 2 }, client.Completed.Order().ToArray());
    }

    [TestMethod]
    public async Task Purge_without_yes_refuses_a_prompt_it_cannot_ask()
    {
        Confirmation.IsInteractive = () => false;
        var client = new PurgeServiceBusClient();
        client.Peekable.Add(Message(1, "s-1", ServiceBusMessageState.Deferred));

        var error = await Assert.ThrowsAsync<CommandException>(
            () => NimBus.CommandLine.Endpoint.PurgeSubscription(client, "crm", "crm", [], before: null, assumeYes: false));

        StringAssert.Contains(error.Message, "--yes", StringComparison.Ordinal);
        Assert.IsEmpty(client.Completed);
    }

    private static ServiceBusReceivedMessage Message(long sequenceNumber, string sessionId, ServiceBusMessageState state) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            messageId: $"m-{sequenceNumber}",
            sessionId: sessionId,
            sequenceNumber: sequenceNumber,
            enqueuedTime: DateTimeOffset.UtcNow.AddHours(-1),
            serviceBusMessageState: state);

    private static string CaptureOut(Action action)
    {
        var original = Console.Out;
        using var writer = new StringWriter();
        Console.SetOut(writer);
        try
        {
            Spectre.Console.AnsiConsole.Console = Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings
            {
                Out = new Spectre.Console.AnsiConsoleOutput(writer),
                Ansi = Spectre.Console.AnsiSupport.No,
                ColorSystem = Spectre.Console.ColorSystemSupport.NoColors,
            });
            action();
        }
        finally
        {
            Console.SetOut(original);
            Spectre.Console.AnsiConsole.Console = Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings());
        }

        return writer.ToString();
    }

    /// <summary>
    /// An <see cref="IMessageTrackingStore"/> serving one page of rows by endpoint, status and
    /// session, with switches that make one row's write fail.
    /// </summary>
    public class EventStore : DispatchProxy
    {
        private readonly List<UnresolvedEvent> _rows = new();

        public IMessageTrackingStore Store { get; private set; } = null!;

        public List<string> Removed { get; } = new();

        public List<string> Archived { get; } = new();

        public string? ArchiveThrowsFor { get; set; }

        public string? RemoveThrowsFor { get; set; }

        public static EventStore Create()
        {
            var store = Create<IMessageTrackingStore, EventStore>();
            var recording = (EventStore)(object)store;
            recording.Store = store;
            return recording;
        }

        public void Seed(string eventId, ResolutionStatus status, string? sessionId = null, int updatedMinutesAgo = 60) =>
            _rows.Add(new UnresolvedEvent
            {
                EventId = eventId,
                SessionId = sessionId ?? "sess-" + eventId,
                EndpointId = Endpoint,
                EventTypeId = "Demo.Type",
                ResolutionStatus = status,
                UpdatedAt = DateTime.UtcNow.AddMinutes(-updatedMinutesAgo),
                MessageContent = new MessageContent { EventContent = new EventContent { EventTypeId = "Demo.Type", EventJson = "{}" } },
            });

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IMessageTrackingStore.GetEventsByFilter):
                    var filter = (EventFilter)args![0]!;
                    var page = _rows
                        .Where(row => row.EndpointId == filter.EndPointId
                            && (filter.ResolutionStatus is null || filter.ResolutionStatus.Contains(row.ResolutionStatus.ToString()))
                            && (filter.SessionId is null || row.SessionId == filter.SessionId))
                        .ToList();
                    return Task.FromResult(new SearchResponse { Events = page, ContinuationToken = null });
                case nameof(IMessageTrackingStore.GetFailedMessage):
                    var failedRow = _rows.FirstOrDefault(r => r.EventId == (string)args![0]!);
                    return Task.FromResult<MessageEntity?>(failedRow is null ? null : new MessageEntity
                    {
                        EventId = failedRow.EventId,
                        MessageId = "term-" + failedRow.EventId,
                        SessionId = failedRow.SessionId!,
                        EventTypeId = failedRow.EventTypeId!,
                        MessageType = MessageType.ErrorResponse,
                        MessageContent = failedRow.MessageContent,
                    });
                case nameof(IMessageTrackingStore.GetEventHistory):
                    return Task.FromResult<IEnumerable<MessageEntity>>(Array.Empty<MessageEntity>());
                case nameof(IMessageTrackingStore.ArchiveFailedEvent):
                    var archiveEventId = (string)args![0]!;
                    if (archiveEventId == ArchiveThrowsFor)
                        return Task.FromException(new InvalidOperationException("Cosmos DB unavailable"));
                    Archived.Add(archiveEventId);
                    return Task.CompletedTask;
                case nameof(IMessageTrackingStore.RemoveMessage):
                    var eventId = (string)args![0]!;
                    if (eventId == RemoveThrowsFor)
                        return Task.FromException<bool>(new InvalidOperationException("Cosmos DB unavailable"));
                    Removed.Add(eventId);
                    return Task.FromResult(true);
                default:
                    throw new InvalidOperationException($"Unexpected store call {targetMethod?.Name}.");
            }
        }
    }

    private sealed class RecordingResubmitManagerClient : IManagerClient
    {
        public List<string> Resubmitted { get; } = new();

        public string? FailFor { get; init; }

        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson)
        {
            if (errorResponse.EventId == FailFor)
                return Task.FromException(new ServiceBusException("namespace unreachable", ServiceBusFailureReason.ServiceCommunicationProblem));
            Resubmitted.Add(errorResponse.EventId);
            return Task.CompletedTask;
        }

        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId) =>
            throw new InvalidOperationException("Resubmit must not skip.");
    }

    private sealed class RecordingAdministrationClient : ServiceBusAdministrationClient
    {
        public List<string> Deleted { get; } = new();

        public string? FailRule { get; init; }

        public override Task<Response> DeleteRuleAsync(string topicName, string subscriptionName, string ruleName, CancellationToken cancellationToken = default)
        {
            if (ruleName == FailRule)
                throw new UnauthorizedAccessException("Manage claim required");
            Deleted.Add($"rule {subscriptionName}/{ruleName}");
            return Task.FromResult<Response>(null!);
        }

        public override Task<Response> DeleteSubscriptionAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default)
        {
            Deleted.Add($"subscription {subscriptionName}");
            return Task.FromResult<Response>(null!);
        }
    }

    [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
    private sealed class PurgeServiceBusClient : ServiceBusClient
    {
        public List<ServiceBusReceivedMessage> Peekable { get; } = new();

        public HashSet<long> FailCompleteFor { get; } = new();

        public HashSet<string> FailAcceptFor { get; } = new();

        public List<long> Completed { get; } = new();

        public override ServiceBusReceiver CreateReceiver(string topicName, string subscriptionName) => new PeekReceiver(Peekable);

        public override Task<ServiceBusSessionReceiver> AcceptSessionAsync(string topicName, string subscriptionName, string sessionId, ServiceBusSessionReceiverOptions options, CancellationToken cancellationToken)
        {
            if (FailAcceptFor.Contains(sessionId))
                throw new ServiceBusException("session lock lost", ServiceBusFailureReason.SessionCannotBeLocked);
            return Task.FromResult<ServiceBusSessionReceiver>(new SessionReceiver(this, Peekable.Where(m => m.SessionId == sessionId).ToList()));
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
    private sealed class PeekReceiver(List<ServiceBusReceivedMessage> messages) : ServiceBusReceiver
    {
        public override Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekMessagesAsync(int maxMessages, long? fromSequenceNumber = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(
                messages.Where(m => m.SequenceNumber >= (fromSequenceNumber ?? 0)).Take(maxMessages).ToList());

        public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
    private sealed class SessionReceiver(PurgeServiceBusClient client, List<ServiceBusReceivedMessage> messages) : ServiceBusSessionReceiver
    {
        private bool _activeDelivered;

        public override Task<ServiceBusReceivedMessage> ReceiveDeferredMessageAsync(long sequenceNumber, CancellationToken cancellationToken = default) =>
            Task.FromResult(messages.Single(m => m.SequenceNumber == sequenceNumber));

        public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(int maxMessages, TimeSpan? maxWaitTime = null, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<ServiceBusReceivedMessage> batch = _activeDelivered
                ? []
                : messages.Where(m => m.State == ServiceBusMessageState.Active).ToList();
            _activeDelivered = true;
            return Task.FromResult(batch);
        }

        public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
        {
            if (client.FailCompleteFor.Contains(message.SequenceNumber))
                throw new ServiceBusException("lock lost", ServiceBusFailureReason.MessageLockLost);
            client.Completed.Add(message.SequenceNumber);
            return Task.CompletedTask;
        }

        public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
