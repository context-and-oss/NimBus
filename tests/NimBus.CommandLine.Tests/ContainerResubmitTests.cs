#pragma warning disable CA1707, CA2007
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Azure.Messaging.ServiceBus;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using NimBus.Core.Messages;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Regression and behaviour tests for <c>nb container resubmit</c>: handles payload-stripped
/// search projections, routes <see cref="MessageType.ResubmissionRequest"/> to the endpoint
/// topic via <see cref="ManagerClient"/>, falls back to event history for failed hand-offs and
/// CloudEvents, archives rows via <see cref="IMessageTrackingStore.ArchiveFailedEvent"/>, and
/// preserves partial-failure exit code semantics.
/// </summary>
[DoNotParallelize]
[TestClass]
public sealed class ContainerResubmitTests
{
    private const string Endpoint = "Crm";

    [TestMethod]
    public async Task Resubmit_succeeds_when_search_results_have_stripped_payloads()
    {
        var store = ResubmitStoreDouble.Create();
        store.SeedFailed("evt-1", updatedMinutesAgo: 30, errorPayload: "{\"ok\":1}", stripSearchPayload: true);
        store.SeedFailed("evt-2", updatedMinutesAgo: 30, errorPayload: "{\"ok\":2}", stripSearchPayload: true);
        var manager = new RecordingManagerClient();

        var outcome = await Container.UpdateMessagesAndResubmit(manager, store.Store, Endpoint, ResolutionStatus.Failed);

        Assert.AreEqual(2, outcome.Succeeded);
        Assert.AreEqual(0, outcome.Failed);
        Assert.AreEqual(ExitCodes.Success, outcome.ExitCode);
        Assert.AreSequenceEqual(
            new[]
            {
                new ResubmitCall("evt-1", "sess-evt-1", "term-evt-1", Endpoint, "Demo.Type", "{\"ok\":1}"),
                new ResubmitCall("evt-2", "sess-evt-2", "term-evt-2", Endpoint, "Demo.Type", "{\"ok\":2}"),
            },
            manager.Calls.OrderBy(c => c.EventId, StringComparer.Ordinal));
        Assert.AreSequenceEqual(new[] { "evt-1", "evt-2" }, store.Archived.OrderBy(id => id, StringComparer.Ordinal));
    }

    [TestMethod]
    public async Task Resubmit_sends_to_endpoint_topic_with_manager_sender_and_archives_without_uploading()
    {
        var store = ResubmitStoreDouble.Create();
        store.SeedFailed("evt-wire", updatedMinutesAgo: 25, errorPayload: "{\"amount\":99}", eventTypeId: "Order.Created", stripSearchPayload: true);
        var bus = new RecordingServiceBusClient();
        await using var manager = new ManagerClient(bus);

        var outcome = await Container.UpdateMessagesAndResubmit(manager, store.Store, Endpoint, ResolutionStatus.Failed);

        Assert.AreEqual(1, outcome.Succeeded);
        Assert.AreEqual(0, outcome.Failed);
        Assert.AreEqual(ExitCodes.Success, outcome.ExitCode);
        Assert.AreEqual(Endpoint, bus.LastSenderEntityPath, "ResubmissionRequest must be sent to the endpoint topic, not Manager.");

        var sent = Assert.ContainsSingle(bus.Sender.SentMessages);
        Assert.AreEqual("sess-evt-wire", sent.SessionId);
        Assert.AreEqual(nameof(MessageType.ResubmissionRequest), sent.ApplicationProperties["MessageType"]);
        Assert.AreEqual("evt-wire", sent.ApplicationProperties["EventId"]);
        Assert.AreEqual(Endpoint, sent.ApplicationProperties["To"]);
        Assert.AreEqual(Constants.ManagerId, sent.ApplicationProperties["From"]);
        Assert.AreEqual("term-evt-wire", sent.ApplicationProperties["ParentMessageId"]);

        var content = JsonConvert.DeserializeObject<MessageContent>(sent.Body.ToString());
        Assert.IsNotNull(content?.EventContent);
        Assert.AreEqual("Order.Created", content.EventContent.EventTypeId);
        Assert.AreEqual("{\"amount\":99}", content.EventContent.EventJson);

        Assert.AreSequenceEqual(new[] { "evt-wire" }, store.Archived);
    }

    [TestMethod]
    public async Task Resubmit_falls_back_to_event_history_when_error_response_lacks_event_content()
    {
        var store = ResubmitStoreDouble.Create();
        var oldTime = DateTime.UtcNow.AddMinutes(-30);

        store.SeedFailed("evt-handoff", updatedMinutesAgo: 30, errorPayload: null, eventTypeId: string.Empty, stripSearchPayload: true, history:
        [
            new MessageEntity
            {
                EventId = "evt-handoff",
                MessageId = "req-handoff",
                SessionId = "sess-evt-handoff",
                MessageType = MessageType.EventRequest,
                EventTypeId = "Handoff.Type",
                EnqueuedTimeUtc = oldTime.AddMinutes(-2),
                MessageContent = new MessageContent { EventContent = new EventContent { EventTypeId = "Handoff.Type", EventJson = "{\"from\":\"request\"}" } },
            },
        ]);

        store.SeedFailed("evt-cloud", updatedMinutesAgo: 30, errorPayload: null, eventTypeId: string.Empty, stripSearchPayload: true, history:
        [
            new MessageEntity
            {
                EventId = "evt-cloud",
                MessageId = "parked-cloud",
                SessionId = "sess-evt-cloud",
                MessageType = MessageType.PendingHandoffResponse,
                EventTypeId = "Cloud.Type",
                EnqueuedTimeUtc = oldTime.AddMinutes(-1),
                MessageContent = new MessageContent { EventContent = new EventContent { EventTypeId = "Cloud.Type", EventJson = "{\"from\":\"handoff\"}" } },
            },
        ]);

        var manager = new RecordingManagerClient();

        var outcome = await Container.UpdateMessagesAndResubmit(manager, store.Store, Endpoint, ResolutionStatus.Failed);

        Assert.AreEqual(2, outcome.Succeeded);
        Assert.AreEqual(0, outcome.Failed);
        Assert.AreEqual(ExitCodes.Success, outcome.ExitCode);

        var handoff = manager.Calls.Single(c => c.EventId == "evt-handoff");
        Assert.AreEqual("Handoff.Type", handoff.EventTypeId);
        Assert.AreEqual("{\"from\":\"request\"}", handoff.EventJson);

        var cloud = manager.Calls.Single(c => c.EventId == "evt-cloud");
        Assert.AreEqual("Cloud.Type", cloud.EventTypeId);
        Assert.AreEqual("{\"from\":\"handoff\"}", cloud.EventJson);
    }

    [TestMethod]
    public async Task Resubmit_keeps_events_newer_than_ten_minutes_and_exits_zero()
    {
        var store = ResubmitStoreDouble.Create();
        store.SeedFailed("evt-new", updatedMinutesAgo: 2, errorPayload: "{\"new\":true}");
        var manager = new RecordingManagerClient();

        var outcome = await Container.UpdateMessagesAndResubmit(manager, store.Store, Endpoint, ResolutionStatus.Failed);

        Assert.AreEqual(0, outcome.Attempted);
        Assert.AreEqual(1, outcome.Kept);
        Assert.AreEqual(ExitCodes.Success, outcome.ExitCode);
        Assert.IsEmpty(manager.Calls);
        Assert.IsEmpty(store.Archived);
    }

    [TestMethod]
    public async Task Resubmit_collects_across_multiple_pages_before_archiving()
    {
        var store = ResubmitStoreDouble.Create(pageSizeOverride: 2);
        for (var i = 0; i < 5; i++)
            store.SeedFailed($"evt-{i}", updatedMinutesAgo: 30, errorPayload: $"{{\"i\":{i}}}", stripSearchPayload: true);
        var manager = new RecordingManagerClient();

        var outcome = await Container.UpdateMessagesAndResubmit(manager, store.Store, Endpoint, ResolutionStatus.Failed);

        Assert.AreEqual(5, outcome.Succeeded);
        Assert.AreEqual(0, outcome.Failed);
        Assert.AreEqual(ExitCodes.Success, outcome.ExitCode);
        Assert.AreEqual(5, store.Archived.Count);
    }

    [TestMethod]
    public async Task Resubmit_continues_past_per_item_errors_and_exits_partial_failure()
    {
        var store = ResubmitStoreDouble.Create();
        store.SeedFailed("evt-missing-msg", updatedMinutesAgo: 30, errorPayload: "{}", omitFailedMessage: true);
        store.SeedFailed("evt-no-payload", updatedMinutesAgo: 30, errorPayload: null);
        store.SeedFailed("evt-send-fail", updatedMinutesAgo: 30, errorPayload: "{\"fail\":true}");
        store.SeedFailed("evt-ok", updatedMinutesAgo: 30, errorPayload: "{\"ok\":true}");
        var manager = new RecordingManagerClient { FailFor = "evt-send-fail" };

        var outcome = await Container.UpdateMessagesAndResubmit(manager, store.Store, Endpoint, ResolutionStatus.Failed);

        Assert.AreEqual(1, outcome.Succeeded);
        Assert.AreEqual(3, outcome.Failed);
        Assert.AreEqual(ExitCodes.PartialFailure, outcome.ExitCode);
        Assert.AreEqual("evt-ok", Assert.ContainsSingle(manager.Calls).EventId);
        Assert.AreSequenceEqual(new[] { "evt-ok" }, store.Archived);
    }

    private sealed record ResubmitCall(string EventId, string SessionId, string MessageId, string Endpoint, string EventTypeId, string EventJson);

    private sealed class RecordingManagerClient : IManagerClient
    {
        public List<ResubmitCall> Calls { get; } = new();

        public string? FailFor { get; init; }

        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson)
        {
            if (errorResponse.EventId == FailFor)
                throw new ServiceBusException("namespace unreachable", ServiceBusFailureReason.ServiceCommunicationProblem);
            Calls.Add(new ResubmitCall(errorResponse.EventId, errorResponse.SessionId, errorResponse.MessageId, endpoint, eventTypeId, eventJson));
            return Task.CompletedTask;
        }

        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId) =>
            throw new InvalidOperationException("Resubmit must not skip.");
    }

    [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
    private sealed class RecordingServiceBusClient : ServiceBusClient
    {
        public RecordingServiceBusSender Sender { get; } = new();

        public string? LastSenderEntityPath { get; private set; }

        public override ServiceBusSender CreateSender(string queueOrTopicName)
        {
            LastSenderEntityPath = queueOrTopicName;
            return Sender;
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
    private sealed class RecordingServiceBusSender : ServiceBusSender
    {
        public List<ServiceBusMessage> SentMessages { get; } = new();

        public override Task SendMessageAsync(ServiceBusMessage message, CancellationToken cancellationToken = default)
        {
            SentMessages.Add(message);
            return Task.CompletedTask;
        }

        public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Offset-paged <see cref="IMessageTrackingStore"/> double that throws on unexpected writes
    /// (such as <see cref="IMessageTrackingStore.UploadFailedMessage"/>), so archiving while paging
    /// would skip rows and any accidental overwrite fails the test immediately.
    /// </summary>
    public class ResubmitStoreDouble : DispatchProxy
    {
        private readonly List<UnresolvedEvent> _rows = new();
        private readonly Dictionary<string, MessageEntity> _failedMessages = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<MessageEntity>> _history = new(StringComparer.Ordinal);
        private int? _pageSizeOverride;

        public IMessageTrackingStore Store { get; private set; } = null!;

        public List<string> Archived { get; } = new();

        public static ResubmitStoreDouble Create(int? pageSizeOverride = null)
        {
            var store = Create<IMessageTrackingStore, ResubmitStoreDouble>();
            var impl = (ResubmitStoreDouble)(object)store;
            impl.Store = store;
            impl._pageSizeOverride = pageSizeOverride;
            return impl;
        }

        public void SeedFailed(
            string eventId,
            int updatedMinutesAgo,
            string? errorPayload,
            string eventTypeId = "Demo.Type",
            bool stripSearchPayload = false,
            bool omitFailedMessage = false,
            List<MessageEntity>? history = null)
        {
            var sessionId = "sess-" + eventId;
            var messageId = "term-" + eventId;
            var updatedAt = DateTime.UtcNow.AddMinutes(-updatedMinutesAgo);

            _rows.Add(new UnresolvedEvent
            {
                EventId = eventId,
                SessionId = sessionId,
                EndpointId = Endpoint,
                LastMessageId = messageId,
                OriginatingMessageId = "req-" + eventId,
                EventTypeId = eventTypeId,
                MessageType = MessageType.ErrorResponse,
                ResolutionStatus = ResolutionStatus.Failed,
                UpdatedAt = updatedAt,
                MessageContent = stripSearchPayload
                    ? new MessageContent { EventContent = null }
                    : new MessageContent
                    {
                        EventContent = errorPayload is null ? null : new EventContent { EventTypeId = eventTypeId, EventJson = errorPayload },
                    },
            });

            if (!omitFailedMessage)
            {
                _failedMessages[eventId] = new MessageEntity
                {
                    EventId = eventId,
                    MessageId = messageId,
                    SessionId = sessionId,
                    OriginatingMessageId = "req-" + eventId,
                    EventTypeId = eventTypeId,
                    From = Endpoint,
                    To = "Resolver",
                    MessageType = MessageType.ErrorResponse,
                    EnqueuedTimeUtc = updatedAt,
                    MessageContent = new MessageContent
                    {
                        EventContent = errorPayload is null ? null : new EventContent { EventTypeId = eventTypeId, EventJson = errorPayload },
                    },
                };
            }

            _history[eventId] = history ?? new List<MessageEntity>();
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IMessageTrackingStore.GetEventsByFilter):
                    var filter = (EventFilter)args![0]!;
                    var token = (string?)args[1];
                    var requestedSize = (int)args[2]!;
                    var pageSize = _pageSizeOverride ?? requestedSize;
                    var offset = string.IsNullOrEmpty(token) ? 0 : int.Parse(token, System.Globalization.CultureInfo.InvariantCulture);

                    var matching = _rows
                        .Where(r => r.EndpointId == filter.EndPointId
                            && (filter.ResolutionStatus is null || filter.ResolutionStatus.Contains(r.ResolutionStatus.ToString())))
                        .ToList();
                    var page = matching.Skip(offset).Take(pageSize).ToList();
                    var nextOffset = offset + page.Count;
                    var nextToken = nextOffset < matching.Count ? nextOffset.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
                    return Task.FromResult(new SearchResponse { Events = page, ContinuationToken = nextToken });

                case nameof(IMessageTrackingStore.GetFailedMessage):
                    _failedMessages.TryGetValue((string)args![0]!, out var failed);
                    return Task.FromResult(failed);

                case nameof(IMessageTrackingStore.GetEventHistory):
                    _history.TryGetValue((string)args![0]!, out var history);
                    return Task.FromResult<IEnumerable<MessageEntity>>(history ?? new List<MessageEntity>());

                case nameof(IMessageTrackingStore.ArchiveFailedEvent):
                    var eventId = (string)args![0]!;
                    Archived.Add(eventId);
                    _rows.RemoveAll(r => r.EventId == eventId);
                    return Task.CompletedTask;

                default:
                    throw new InvalidOperationException($"Resubmit must not call {targetMethod?.Name} on the store.");
            }
        }
    }
}
