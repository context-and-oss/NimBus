#pragma warning disable CA1707, CA2007
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore.Abstractions;

namespace NimBus.MessageStore.CosmosDb.Tests;

/// <summary>
/// Non-terminal writes of a guarded message type go through the read + ETag replace
/// path instead of the unconditional upsert. The conformance suite proves the rule's outcomes
/// against a live emulator; these tests prove the wire mechanics — which calls are made, with
/// which preconditions, and how 404 / 409 / 412 are handled.
/// </summary>
[TestClass]
public sealed class CosmosDbClientGuardedWriteTests
{
    private const string EndpointId = "endpoint-1";
    private const string EventId = "event-1";
    private const string SessionId = "session-1";
    private const string RowId = $"{EventId}_{SessionId}";

    [TestMethod]
    public async Task A_stale_request_copy_is_refused_without_writing()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueRead(RowId, "Completed", Row(MessageType.ResolutionResponse, "rsp-1", parentMessageId: "req-1"), "etag-1", deleted: true);
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadPendingMessage(EventId, SessionId, EndpointId, Row(MessageType.EventRequest, "req-late"));

        Assert.IsFalse(applied);
        Assert.AreEqual(0, container.UpsertedItems.Count, "a refused write must not touch the row");
        Assert.AreEqual(0, container.CreatedItems.Count);
    }

    [TestMethod]
    public async Task A_request_stage_replace_carries_the_read_ETag()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueRead(RowId, "Pending", Row(MessageType.EventRequest, "req-1"), "etag-7");
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadPendingMessage(EventId, SessionId, EndpointId, Row(MessageType.EventRequest, "req-2"));

        Assert.IsTrue(applied);
        var options = container.CapturedRequestOptions.Single();
        Assert.IsNotNull(options);
        Assert.AreEqual("etag-7", options.IfMatchEtag, "the replace must be conditional on the row it was evaluated against");
        Assert.AreEqual(false, options.EnableContentResponseOnWrite);
        Assert.AreEqual("req-2", container.SingleUpsertedDocument()["event"]!["LastMessageId"]!.ToString());
    }

    [TestMethod]
    public async Task A_missing_row_is_created()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueReadFailure(RecordingCosmosContainerAdapter.NotFound());
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadPendingMessage(EventId, SessionId, EndpointId, Row(MessageType.EventRequest, "req-1"));

        Assert.IsTrue(applied);
        Assert.AreEqual(1, container.CreatedItems.Count, "the first projection of an event is a create, not a replace");
        Assert.AreEqual(0, container.UpsertedItems.Count);
    }

    [TestMethod]
    public async Task A_conflicting_create_is_re_read()
    {
        // Two instances racing the first write: the loser's create conflicts and it must
        // re-evaluate against the row that won, not give up.
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueReadFailure(RecordingCosmosContainerAdapter.NotFound());
        container.EnqueueRead(RowId, "Pending", Row(MessageType.EventRequest, "req-1"), "etag-1");
        container.ScriptedCreateFailures.Enqueue(RecordingCosmosContainerAdapter.Conflict());
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadPendingMessage(EventId, SessionId, EndpointId, Row(MessageType.EventRequest, "req-1"));

        Assert.IsTrue(applied);
        Assert.AreEqual(2, container.ReadCount);
        Assert.AreEqual("etag-1", container.CapturedRequestOptions.Single()!.IfMatchEtag);
    }

    [TestMethod]
    public async Task A_lost_ETag_race_is_re_read_and_retried()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueRead(RowId, "Pending", Row(MessageType.EventRequest, "req-1"), "etag-1");
        container.EnqueueRead(RowId, "Pending", Row(MessageType.EventRequest, "req-1"), "etag-2");
        container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadPendingMessage(EventId, SessionId, EndpointId, Row(MessageType.EventRequest, "req-2"));

        Assert.IsTrue(applied);
        Assert.AreEqual(2, container.ReadCount);
        Assert.AreEqual("etag-2", container.CapturedRequestOptions.Last()!.IfMatchEtag);
    }

    [TestMethod]
    public async Task Three_lost_races_are_reported_as_transient()
    {
        // A lost compare-and-swap is a transient failure, not a refusal: the Resolver must
        // reschedule and re-evaluate rather than silently drop the outcome.
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        for (var i = 0; i < 3; i++)
        {
            container.EnqueueRead(RowId, "Pending", Row(MessageType.EventRequest, "req-1"), $"etag-{i}");
            container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
        }

        var client = new CosmosDbClient(adapter);

        await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => client.UploadPendingMessage(EventId, SessionId, EndpointId, Row(MessageType.EventRequest, "req-2")));
        Assert.AreEqual(3, container.ReadCount);
    }

    [TestMethod]
    public async Task An_unparseable_row_status_fails_closed()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueUnparseableRead(RowId, Row(MessageType.EventRequest, "req-1"), "etag-1");
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadPendingMessage(EventId, SessionId, EndpointId, Row(MessageType.EventRequest, "req-2"));

        Assert.IsFalse(applied, "an unreadable row must never be treated as still in flight");
        Assert.AreEqual(0, container.UpsertedItems.Count);
    }

    [TestMethod]
    public async Task An_unguarded_write_still_upserts_without_reading()
    {
        // CLI and test seeds carry MessageType.Unknown.
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadPendingMessage(EventId, SessionId, EndpointId, Row(MessageType.Unknown, "seed-1"));

        Assert.IsTrue(applied);
        Assert.AreEqual(0, container.ReadCount, "the unguarded path must not pay for a point read");
        Assert.AreEqual(1, container.UpsertedItems.Count);
    }

    [TestMethod]
    public async Task A_guarded_deferral_takes_the_same_path()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueRead(RowId, "Completed", Row(MessageType.ResolutionResponse, "rsp-1"), "etag-1", deleted: true);
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadDeferredMessage(EventId, SessionId, EndpointId, Row(MessageType.DeferralResponse, "def-late"));

        Assert.IsFalse(applied);
        Assert.AreEqual(1, container.ReadCount);
        Assert.AreEqual(0, container.UpsertedItems.Count);
    }

    [TestMethod]
    public async Task A_repeated_terminal_response_is_refused_without_writing()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueRead(RowId, "Completed", Row(MessageType.ResolutionResponse, "rsp-2", parentMessageId: "retry-2"), "etag-1",
            deleted: true, appliedTerminalMessageIds: ["err-1", "rsp-2"]);
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadFailedMessage(EventId, SessionId, EndpointId,
            Row(MessageType.ErrorResponse, "err-1", parentMessageId: "req-1"));

        Assert.IsFalse(applied, "a late copy of an applied ErrorResponse must be refused");
        Assert.AreEqual(1, container.ReadCount);
        Assert.AreEqual(0, container.UpsertedItems.Count, "a refused write must not touch the row");
    }

    [TestMethod]
    public async Task A_repeated_dead_letter_response_is_refused_without_writing()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueRead(RowId, "Completed", Row(MessageType.ResolutionResponse, "rsp-2", parentMessageId: "rs-2"), "etag-1",
            deleted: true, appliedTerminalMessageIds: ["dlq-1", "rsp-2"]);
        var client = new CosmosDbClient(adapter);

        var deadLetter = Row(MessageType.ErrorResponse, "dlq-1", parentMessageId: "req-1");
        deadLetter.DeadLetterReason = "PermanentFailure";
        deadLetter.DeadLetterErrorDescription = "Permanent failure";

        var applied = await client.UploadDeadletteredMessage(EventId, SessionId, EndpointId, deadLetter);

        Assert.IsFalse(applied, "a late copy of an applied dead-letter ErrorResponse must be refused");
        Assert.AreEqual(1, container.ReadCount);
        Assert.AreEqual(0, container.UpsertedItems.Count, "a refused dead-letter write must not touch the row");
    }

    [TestMethod]
    public async Task A_first_dead_letter_response_is_created_with_its_id_and_unresolved_shape()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueReadFailure(RecordingCosmosContainerAdapter.NotFound());
        var client = new CosmosDbClient(adapter);

        var deadLetter = Row(MessageType.ErrorResponse, "dlq-1", parentMessageId: "req-1");
        deadLetter.DeadLetterReason = "PermanentFailure";
        deadLetter.DeadLetterErrorDescription = "Permanent failure";

        var applied = await client.UploadDeadletteredMessage(EventId, SessionId, EndpointId, deadLetter);

        Assert.IsTrue(applied);
        var created = Newtonsoft.Json.Linq.JObject.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(container.CreatedItems.Single()));
        Assert.AreEqual("DeadLettered", created["status"]!.ToString());
        Assert.AreEqual(false, created["deleted"]!.ToObject<bool>(), "a DeadLettered row must stay visible (not soft-deleted)");
        Assert.AreEqual(-1, created["ttl"]!.ToObject<int>());
        CollectionAssert.AreEqual(new[] { "dlq-1" }, created["appliedTerminalMessageIds"]!.ToObject<string[]>());
    }

    [TestMethod]
    public async Task An_unguarded_dead_letter_seed_still_upserts_without_reading()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadDeadletteredMessage(EventId, SessionId, EndpointId, Row(MessageType.Unknown, "seed-dlq-1"));

        Assert.IsTrue(applied);
        Assert.AreEqual(0, container.ReadCount, "an unguarded MessageType.Unknown seed must not pay for a point read");
        Assert.AreEqual(1, container.UpsertedItems.Count);
    }

    [TestMethod]
    public async Task A_genuine_later_dead_letter_replaces_an_earlier_settled_row_and_appends_its_id()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueRead(RowId, "Completed", Row(MessageType.ResolutionResponse, "rsp-2", parentMessageId: "rs-2"), "etag-4",
            deleted: true, appliedTerminalMessageIds: ["dlq-1", "rsp-2"]);
        var client = new CosmosDbClient(adapter);

        var laterDeadLetter = Row(MessageType.ErrorResponse, "dlq-3", parentMessageId: "rs-3");
        laterDeadLetter.DeadLetterReason = "PermanentFailure";
        laterDeadLetter.DeadLetterErrorDescription = "Permanent failure";

        var applied = await client.UploadDeadletteredMessage(EventId, SessionId, EndpointId, laterDeadLetter);

        Assert.IsTrue(applied);
        Assert.AreEqual("etag-4", container.CapturedRequestOptions.Single()!.IfMatchEtag);
        var document = container.SingleUpsertedDocument();
        Assert.AreEqual("DeadLettered", document["status"]!.ToString());
        Assert.AreEqual(false, document["deleted"]!.ToObject<bool>());
        Assert.AreEqual(-1, document["ttl"]!.ToObject<int>());
        CollectionAssert.AreEqual(new[] { "dlq-1", "rsp-2", "dlq-3" },
            document["appliedTerminalMessageIds"]!.ToObject<string[]>());
    }

    [TestMethod]
    public async Task A_dead_letter_copy_still_applies_over_a_legacy_row_without_recorded_ids()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueRead(RowId, "Completed", Row(MessageType.ResolutionResponse, "rsp-2", parentMessageId: "rs-2"), "etag-5",
            deleted: true, appliedTerminalMessageIds: null);
        var client = new CosmosDbClient(adapter);

        var legacyDeadLetter = Row(MessageType.ErrorResponse, "dlq-1", parentMessageId: "req-1");
        legacyDeadLetter.DeadLetterReason = "PermanentFailure";
        legacyDeadLetter.DeadLetterErrorDescription = "Permanent failure";

        var applied = await client.UploadDeadletteredMessage(EventId, SessionId, EndpointId, legacyDeadLetter);

        Assert.IsTrue(applied, "a legacy Cosmos row without recorded dead-letter ids cannot recognize an earlier copy");
        Assert.AreEqual("etag-5", container.CapturedRequestOptions.Single()!.IfMatchEtag);
        CollectionAssert.AreEqual(new[] { "dlq-1" },
            container.SingleUpsertedDocument()["appliedTerminalMessageIds"]!.ToObject<string[]>());
    }

    [TestMethod]
    public async Task A_dead_letter_response_without_a_last_message_id_still_upserts_without_reading()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        var client = new CosmosDbClient(adapter);

        var deadLetter = Row(MessageType.ErrorResponse, string.Empty, parentMessageId: "req-1");
        deadLetter.LastMessageId = null;
        deadLetter.DeadLetterReason = "PermanentFailure";
        deadLetter.DeadLetterErrorDescription = "Permanent failure";

        var applied = await client.UploadDeadletteredMessage(EventId, SessionId, EndpointId, deadLetter);

        Assert.IsTrue(applied);
        Assert.AreEqual(0, container.ReadCount, "a dead-letter write without a LastMessageId retains the unguarded upsert path");
        Assert.AreEqual(1, container.UpsertedItems.Count);
    }

    [TestMethod]
    public async Task A_conflicting_dead_letter_write_re_reads_and_retries_with_the_new_ETag()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueRead(RowId, "Pending", Row(MessageType.EventRequest, "req-1"), "etag-1");
        container.EnqueueRead(RowId, "Pending", Row(MessageType.EventRequest, "req-1"), "etag-2");
        container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
        var client = new CosmosDbClient(adapter);

        var deadLetter = Row(MessageType.ErrorResponse, "dlq-1", parentMessageId: "req-1");
        deadLetter.DeadLetterReason = "PermanentFailure";
        deadLetter.DeadLetterErrorDescription = "Permanent failure";

        var applied = await client.UploadDeadletteredMessage(EventId, SessionId, EndpointId, deadLetter);

        Assert.IsTrue(applied);
        Assert.AreEqual(2, container.ReadCount);
        Assert.AreEqual("etag-2", container.CapturedRequestOptions.Last()!.IfMatchEtag);
        CollectionAssert.AreEqual(new[] { "dlq-1" },
            container.SingleUpsertedDocument()["appliedTerminalMessageIds"]!.ToObject<string[]>());
    }

    [TestMethod]
    public async Task A_terminal_response_replace_carries_the_ETag_and_appends_its_id()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueRead(RowId, "Failed", Row(MessageType.ErrorResponse, "err-1", parentMessageId: "req-1"), "etag-3",
            appliedTerminalMessageIds: ["err-1"]);
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadCompletedMessage(EventId, SessionId, EndpointId,
            Row(MessageType.ResolutionResponse, "rsp-2", parentMessageId: "retry-2"));

        Assert.IsTrue(applied);
        Assert.AreEqual("etag-3", container.CapturedRequestOptions.Single()!.IfMatchEtag);
        var document = container.SingleUpsertedDocument();
        CollectionAssert.AreEqual(new[] { "err-1", "rsp-2" },
            document["appliedTerminalMessageIds"]!.ToObject<string[]>());
        Assert.AreEqual(true, document["deleted"]!.ToObject<bool>(), "a Completed row keeps the settled shape");
    }

    [TestMethod]
    public async Task A_first_terminal_response_is_created_with_its_id()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueReadFailure(RecordingCosmosContainerAdapter.NotFound());
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadFailedMessage(EventId, SessionId, EndpointId,
            Row(MessageType.ErrorResponse, "err-1", parentMessageId: "req-1"));

        Assert.IsTrue(applied);
        var created = Newtonsoft.Json.Linq.JObject.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(container.CreatedItems.Single()));
        CollectionAssert.AreEqual(new[] { "err-1" }, created["appliedTerminalMessageIds"]!.ToObject<string[]>());
    }

    [TestMethod]
    public async Task A_guarded_non_terminal_write_keeps_the_applied_ids()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        container.EnqueueRead(RowId, "Failed", Row(MessageType.ErrorResponse, "err-1", parentMessageId: "req-1"), "etag-1",
            appliedTerminalMessageIds: ["err-1"]);
        var client = new CosmosDbClient(adapter);

        var applied = await client.UploadPendingMessage(EventId, SessionId, EndpointId,
            Row(MessageType.ResubmissionRequest, "rs-2", parentMessageId: "err-1"));

        Assert.IsTrue(applied);
        CollectionAssert.AreEqual(new[] { "err-1" },
            container.SingleUpsertedDocument()["appliedTerminalMessageIds"]!.ToObject<string[]>());
    }

    [TestMethod]
    [DataRow("rsp-retry-1")]
    [DataRow(null)]
    public async Task An_automatic_retry_resolution_over_operator_Skipped_is_refused_without_writing(string? incomingMessageId)
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        var skipped = Row(MessageType.SkipResponse, "skip-1", parentMessageId: "skip-req-1");
        skipped.Reason = "Skipped by operator";
        container.EnqueueRead(RowId, "Skipped", skipped, "etag-1", deleted: true, appliedTerminalMessageIds: ["skip-1"]);
        var client = new CosmosDbClient(adapter);

        var retryResolution = Row(MessageType.ResolutionResponse, incomingMessageId!, parentMessageId: "retry-1");
        retryResolution.LastMessageId = incomingMessageId;
        retryResolution.RetryCount = 1;
        retryResolution.OriginatingFrom = Constants.RetryId;

        var applied = await client.UploadCompletedMessage(EventId, SessionId, EndpointId, retryResolution);

        Assert.IsFalse(applied);
        Assert.AreEqual(1, container.ReadCount);
        Assert.AreEqual(0, container.UpsertedItems.Count, "a refused automatic retry resolution must not touch the row");
    }

    [TestMethod]
    public async Task An_automatic_retry_resolution_over_DuplicateDetected_Skipped_writes_settled_shape()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(EndpointId);
        var dupSkip = Row(MessageType.SkipResponse, "dup-1", parentMessageId: "req-1");
        dupSkip.Reason = NimBus.Core.Inbox.InboxMiddleware.DuplicateReason;
        container.EnqueueRead(RowId, "Skipped", dupSkip, "etag-2", deleted: true, appliedTerminalMessageIds: ["dup-1"]);
        var client = new CosmosDbClient(adapter);

        var retryResolution = Row(MessageType.ResolutionResponse, "rsp-retry-1", parentMessageId: "retry-1");
        retryResolution.RetryCount = 1;
        retryResolution.OriginatingFrom = Constants.RetryId;

        var applied = await client.UploadCompletedMessage(EventId, SessionId, EndpointId, retryResolution);

        Assert.IsTrue(applied);
        Assert.AreEqual("etag-2", container.CapturedRequestOptions.Single()!.IfMatchEtag);
        var document = container.SingleUpsertedDocument();
        Assert.AreEqual("Completed", document["status"]!.ToString());
        Assert.AreEqual(true, document["deleted"]!.ToObject<bool>());
        Assert.AreEqual(60 * 60 * 24 * 30, document["ttl"]!.ToObject<int>());
    }

    private static UnresolvedEvent Row(MessageType messageType, string lastMessageId, string? parentMessageId = null) => new()
    {
        EventId = EventId,
        SessionId = SessionId,
        EndpointId = EndpointId,
        EventTypeId = "OrderPlaced",
        MessageType = messageType,
        LastMessageId = lastMessageId,
        ParentMessageId = parentMessageId,
    };
}
