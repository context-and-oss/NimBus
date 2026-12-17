#pragma warning disable CA1707, CA2007
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore;

namespace NimBus.Testing.Conformance;

/// <summary>
/// Terminal responses: a copy of a terminal response the row has already applied (same
/// <c>MessageId</c>) is refused, so a late copy of an older attempt's response cannot overwrite
/// the outcome of a newer attempt, while a response to a newer attempt (a new id) still applies.
/// The rule is described in <c>docs/storage-providers.md</c>.
/// </summary>
public abstract partial class MessageTrackingStoreConformanceTests
{
    [TestMethod]
    public async Task Late_error_copy_does_not_overwrite_a_retried_success()
    {
        var store = CreateStore();
        var endpointId = Id("ep-late-error-retry");
        var eventId = Id("le-retry");

        // R1 fails, a policy retry R2 (never seen by the Resolver) succeeds.
        Assert.IsTrue(await store.UploadPendingMessage(eventId, "s1", endpointId,
            GuardedEvent(endpointId, eventId, "s1", MessageType.EventRequest, "req-1")));
        Assert.IsTrue(await store.UploadFailedMessage(eventId, "s1", endpointId,
            GuardedEvent(endpointId, eventId, "s1", MessageType.ErrorResponse, "err-1", parentMessageId: "req-1")));
        Assert.IsTrue(await store.UploadCompletedMessage(eventId, "s1", endpointId,
                GuardedEvent(endpointId, eventId, "s1", MessageType.ResolutionResponse, "rsp-2", parentMessageId: "retry-2")),
            "the response to a retry the row never saw must be applied");

        // A copy of R1's ErrorResponse (same MessageId) arrives late.
        Assert.IsFalse(await store.UploadFailedMessage(eventId, "s1", endpointId,
                GuardedEvent(endpointId, eventId, "s1", MessageType.ErrorResponse, "err-1", parentMessageId: "req-1")),
            "a late copy of an older attempt's ErrorResponse must be refused");

        var row = (await store.GetEvent(endpointId, eventId))!;
        Assert.AreEqual(ResolutionStatus.Completed, row.ResolutionStatus);
        Assert.AreEqual("rsp-2", row.LastMessageId);
        Assert.AreEqual(0, (await store.DownloadEndpointStateCount(endpointId)).FailedCount);
    }

    [TestMethod]
    public async Task Late_error_copy_does_not_overwrite_a_resubmitted_success_or_its_pending_row()
    {
        var store = CreateStore();
        var endpointId = Id("ep-late-error-resubmit");
        var eventId = Id("le-resubmit");

        Assert.IsTrue(await store.UploadPendingMessage(eventId, "s1", endpointId,
            GuardedEvent(endpointId, eventId, "s1", MessageType.EventRequest, "req-1")));
        Assert.IsTrue(await store.UploadFailedMessage(eventId, "s1", endpointId,
            GuardedEvent(endpointId, eventId, "s1", MessageType.ErrorResponse, "err-1", parentMessageId: "req-1")));
        Assert.IsTrue(await store.UploadPendingMessage(eventId, "s1", endpointId,
            GuardedEvent(endpointId, eventId, "s1", MessageType.ResubmissionRequest, "rs-2", parentMessageId: "err-1")));

        // While the resubmission is in flight the late copy must not settle the row as Failed.
        Assert.IsFalse(await store.UploadFailedMessage(eventId, "s1", endpointId,
                GuardedEvent(endpointId, eventId, "s1", MessageType.ErrorResponse, "err-1", parentMessageId: "req-1")),
            "a late copy must not settle a resubmission's Pending row");
        Assert.AreEqual(ResolutionStatus.Pending, (await store.GetEvent(endpointId, eventId))!.ResolutionStatus);

        Assert.IsTrue(await store.UploadCompletedMessage(eventId, "s1", endpointId,
            GuardedEvent(endpointId, eventId, "s1", MessageType.ResolutionResponse, "rsp-2", parentMessageId: "rs-2")));

        Assert.IsFalse(await store.UploadFailedMessage(eventId, "s1", endpointId,
                GuardedEvent(endpointId, eventId, "s1", MessageType.ErrorResponse, "err-1", parentMessageId: "req-1")),
            "a late copy must not overwrite the resubmission's success");

        var row = (await store.GetEvent(endpointId, eventId))!;
        Assert.AreEqual(ResolutionStatus.Completed, row.ResolutionStatus);
        Assert.AreEqual("rsp-2", row.LastMessageId);
    }

    [TestMethod]
    public async Task Duplicate_terminal_response_changes_nothing()
    {
        var store = CreateStore();
        var endpointId = Id("ep-duplicate-terminal");
        var cases = new (ResolutionStatus Status, MessageType Type)[]
        {
            (ResolutionStatus.Completed, MessageType.ResolutionResponse),
            (ResolutionStatus.Failed, MessageType.ErrorResponse),
            (ResolutionStatus.Skipped, MessageType.SkipResponse),
            (ResolutionStatus.Unsupported, MessageType.UnsupportedResponse),
        };

        foreach (var (status, type) in cases)
        {
            var eventId = Id($"dt-{status}");
            var first = GuardedEvent(endpointId, eventId, "s1", type, $"t-{status}", parentMessageId: "req-1");
            first.Reason = "first";
            Assert.IsTrue(await Upload(store, status, eventId, "s1", endpointId, first), $"the first {type} must apply");

            var second = GuardedEvent(endpointId, eventId, "s1", type, $"t-{status}", parentMessageId: "req-1");
            second.Reason = "second";
            Assert.IsFalse(await Upload(store, status, eventId, "s1", endpointId, second),
                $"a second delivery of the same {type} must be refused");

            var row = (await store.GetEvent(endpointId, eventId))!;
            Assert.AreEqual(status, row.ResolutionStatus);
            Assert.AreEqual($"t-{status}", row.LastMessageId);
            Assert.AreEqual("first", row.Reason, $"the refused {type} must not have been written");
        }
    }

    [TestMethod]
    public async Task Failure_of_a_later_resubmission_is_applied()
    {
        var store = CreateStore();
        var endpointId = Id("ep-later-failure");

        // In order: Completed, the operator resubmits R3, R3 fails.
        var inOrder = Id("lf-in-order");
        Assert.IsTrue(await store.UploadCompletedMessage(inOrder, "s1", endpointId,
            GuardedEvent(endpointId, inOrder, "s1", MessageType.ResolutionResponse, "rsp-1", parentMessageId: "req-1")));
        Assert.IsTrue(await store.UploadPendingMessage(inOrder, "s1", endpointId,
            GuardedEvent(endpointId, inOrder, "s1", MessageType.ResubmissionRequest, "rs-3", parentMessageId: "rsp-1")));
        Assert.IsTrue(await store.UploadFailedMessage(inOrder, "s1", endpointId,
                GuardedEvent(endpointId, inOrder, "s1", MessageType.ErrorResponse, "err-3", parentMessageId: "rs-3")),
            "the failure of a genuine later attempt must be applied");
        Assert.AreEqual(ResolutionStatus.Failed, (await store.GetEvent(endpointId, inOrder))!.ResolutionStatus);

        // The ErrorResponse overtakes R3's own throttled Pending write: the row is still
        // Completed and has never seen R3, and the failure is still applied.
        var overtaken = Id("lf-overtaken");
        Assert.IsTrue(await store.UploadCompletedMessage(overtaken, "s1", endpointId,
            GuardedEvent(endpointId, overtaken, "s1", MessageType.ResolutionResponse, "rsp-1", parentMessageId: "req-1")));
        Assert.IsTrue(await store.UploadFailedMessage(overtaken, "s1", endpointId,
                GuardedEvent(endpointId, overtaken, "s1", MessageType.ErrorResponse, "err-3", parentMessageId: "rs-3")),
            "a response that overtakes its own request must still be applied");
        Assert.IsFalse(await store.UploadPendingMessage(overtaken, "s1", endpointId,
                GuardedEvent(endpointId, overtaken, "s1", MessageType.ResubmissionRequest, "rs-3", parentMessageId: "rsp-1")),
            "R3's late Pending write is answered by the row and refused");
        Assert.AreEqual(ResolutionStatus.Failed, (await store.GetEvent(endpointId, overtaken))!.ResolutionStatus);
    }

    [TestMethod]
    public async Task Applied_terminal_responses_are_remembered_up_to_the_bound()
    {
        // StaleWriteGuard.MaxRecordedTerminalResponses: the row remembers the latest 32 ids.
        const int bound = 32;
        var store = CreateStore();
        var endpointId = Id("ep-terminal-bound");
        var eventId = Id("tb-1");

        for (var i = 0; i <= bound; i++)
        {
            Assert.IsTrue(await store.UploadFailedMessage(eventId, "s1", endpointId,
                GuardedEvent(endpointId, eventId, "s1", MessageType.ErrorResponse, $"err-{i}", parentMessageId: $"req-{i}")));
        }

        Assert.IsFalse(await store.UploadFailedMessage(eventId, "s1", endpointId,
            GuardedEvent(endpointId, eventId, "s1", MessageType.ErrorResponse, $"err-{bound}", parentMessageId: $"req-{bound}")),
            "the newest id is remembered");
        Assert.IsFalse(await store.UploadFailedMessage(eventId, "s1", endpointId,
            GuardedEvent(endpointId, eventId, "s1", MessageType.ErrorResponse, "err-1", parentMessageId: "req-1")),
            "the oldest id inside the bound is remembered");
        Assert.IsTrue(await store.UploadFailedMessage(eventId, "s1", endpointId,
            GuardedEvent(endpointId, eventId, "s1", MessageType.ErrorResponse, "err-0", parentMessageId: "req-0")),
            "an id older than the bound is forgotten");
    }
}
