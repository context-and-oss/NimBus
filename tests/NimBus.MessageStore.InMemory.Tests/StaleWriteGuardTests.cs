#pragma warning disable CA1707, CA2007
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;

namespace NimBus.MessageStore.InMemory.Tests;

/// <summary>
/// One case per row of the stale-write guard's decision table. The conformance suite pins that every
/// provider applies the same rule; these tests pin the rule itself.
/// </summary>
[TestClass]
public class StaleWriteGuardTests
{
    private static UnresolvedEvent Row(
        ResolutionStatus status,
        MessageType messageType,
        string lastMessageId = "m-1",
        string? parentMessageId = null) => new()
        {
            ResolutionStatus = status,
            MessageType = messageType,
            LastMessageId = lastMessageId,
            ParentMessageId = parentMessageId,
        };

    [TestMethod]
    [DataRow(ResolutionStatus.Completed, true)]
    [DataRow(ResolutionStatus.Skipped, true)]
    [DataRow(ResolutionStatus.Failed, true)]
    [DataRow(ResolutionStatus.DeadLettered, true)]
    [DataRow(ResolutionStatus.Unsupported, true)]
    [DataRow(ResolutionStatus.Pending, false)]
    [DataRow(ResolutionStatus.Deferred, false)]
    [DataRow(ResolutionStatus.Published, false)]
    [DataRow(ResolutionStatus.TooManyRequests, false)]
    public void IsTerminal_matches_the_settled_statuses(ResolutionStatus status, bool expected)
    {
        Assert.AreEqual(expected, StaleWriteGuard.IsTerminal(status));
    }

    [TestMethod]
    [DataRow(MessageType.EventRequest, true)]
    [DataRow(MessageType.DeferralResponse, true)]
    [DataRow(MessageType.Unknown, true)]
    [DataRow(MessageType.ResubmissionRequest, false)]
    [DataRow(MessageType.PendingHandoffResponse, false)]
    [DataRow(MessageType.ResolutionResponse, false)]
    public void IsRequestStage_is_lenient_about_Unknown(MessageType type, bool expected)
    {
        Assert.AreEqual(expected, StaleWriteGuard.IsRequestStage(type));
    }

    [TestMethod]
    [DataRow(MessageType.ResubmissionRequest, true)]
    [DataRow(MessageType.SkipRequest, true)]
    [DataRow(MessageType.RetryRequest, true)]
    [DataRow(MessageType.ContinuationRequest, true)]
    [DataRow(MessageType.HandoffCompletedRequest, true)]
    [DataRow(MessageType.HandoffFailedRequest, true)]
    [DataRow(MessageType.EventRequest, false)]
    [DataRow(MessageType.PendingHandoffResponse, false)]
    [DataRow(MessageType.ProcessDeferredRequest, false)]
    public void IsControlRequest_covers_operator_and_manager_intent(MessageType type, bool expected)
    {
        Assert.AreEqual(expected, StaleWriteGuard.IsControlRequest(type));
    }

    [TestMethod]
    public void IsGuarded_exempts_terminal_writes_and_unguarded_types()
    {
        // Terminal writes never read the row first.
        Assert.IsFalse(StaleWriteGuard.IsGuarded(ResolutionStatus.Completed, MessageType.ResolutionResponse));
        Assert.IsFalse(StaleWriteGuard.IsGuarded(ResolutionStatus.Failed, MessageType.ErrorResponse));

        // Nor do CLI and test seeds, which carry no message type.
        Assert.IsFalse(StaleWriteGuard.IsGuarded(ResolutionStatus.Pending, MessageType.Unknown));

        Assert.IsTrue(StaleWriteGuard.IsGuarded(ResolutionStatus.Pending, MessageType.EventRequest));
        Assert.IsTrue(StaleWriteGuard.IsGuarded(ResolutionStatus.Deferred, MessageType.DeferralResponse));
        Assert.IsTrue(StaleWriteGuard.IsGuarded(ResolutionStatus.Pending, MessageType.PendingHandoffResponse));
        Assert.IsTrue(StaleWriteGuard.IsGuarded(ResolutionStatus.Pending, MessageType.ResubmissionRequest));
    }

    [TestMethod]
    public void Allows_an_absent_row()
    {
        Assert.IsTrue(StaleWriteGuard.Allows(
            ResolutionStatus.Pending, Row(ResolutionStatus.Pending, MessageType.EventRequest), current: null));
    }

    [TestMethod]
    public void Allows_every_terminal_write_over_any_row()
    {
        var row = Row(ResolutionStatus.Completed, MessageType.ResolutionResponse);

        Assert.IsTrue(StaleWriteGuard.Allows(
            ResolutionStatus.Failed, Row(ResolutionStatus.Failed, MessageType.ErrorResponse), row));
    }

    [TestMethod]
    public void Allows_an_unguarded_message_type_over_any_row()
    {
        var row = Row(ResolutionStatus.Completed, MessageType.ResolutionResponse);

        Assert.IsTrue(StaleWriteGuard.Allows(
            ResolutionStatus.Pending, Row(ResolutionStatus.Pending, MessageType.Unknown), row));
    }

    [TestMethod]
    public void Refuses_a_write_the_row_already_answers()
    {
        // ResponseService stamps a response's ParentMessageId with the message it answers, so a
        // row naming this message as its parent already holds this message's outcome.
        var row = Row(ResolutionStatus.Completed, MessageType.ResolutionResponse, "rsp-1", parentMessageId: "rs-1");
        var rescheduled = Row(ResolutionStatus.Pending, MessageType.ResubmissionRequest, "rs-1");

        Assert.IsFalse(StaleWriteGuard.Allows(ResolutionStatus.Pending, rescheduled, row));
    }

    [TestMethod]
    public void The_ancestor_check_ignores_empty_ids()
    {
        // Original requests arrive with ParentMessageId = "self"; first writes must be unaffected,
        // and an empty id on either side must never be read as a match.
        var emptyParent = Row(ResolutionStatus.Pending, MessageType.EventRequest, "req-1", parentMessageId: "");
        Assert.IsTrue(StaleWriteGuard.Allows(
            ResolutionStatus.Pending, Row(ResolutionStatus.Pending, MessageType.EventRequest, ""), emptyParent));

        var selfParent = Row(ResolutionStatus.Pending, MessageType.EventRequest, "req-1", parentMessageId: "self");
        Assert.IsTrue(StaleWriteGuard.Allows(
            ResolutionStatus.Pending, Row(ResolutionStatus.Pending, MessageType.EventRequest, "req-2"), selfParent));
    }

    [TestMethod]
    [DataRow(MessageType.EventRequest)]
    [DataRow(MessageType.DeferralResponse)]
    public void A_request_stage_write_refreshes_a_request_stage_row(MessageType incoming)
    {
        foreach (var rowType in new[] { MessageType.EventRequest, MessageType.DeferralResponse, MessageType.Unknown })
        {
            foreach (var rowStatus in new[] { ResolutionStatus.Pending, ResolutionStatus.Deferred })
            {
                Assert.IsTrue(
                    StaleWriteGuard.Allows(
                        ResolutionStatus.Pending,
                        Row(ResolutionStatus.Pending, incoming, "m-2"),
                        Row(rowStatus, rowType)),
                    $"{incoming} over {rowStatus}/{rowType}");
            }
        }
    }

    [TestMethod]
    [DataRow(ResolutionStatus.Completed)]
    [DataRow(ResolutionStatus.Skipped)]
    [DataRow(ResolutionStatus.Failed)]
    [DataRow(ResolutionStatus.DeadLettered)]
    [DataRow(ResolutionStatus.Unsupported)]
    public void A_request_stage_write_is_refused_over_a_terminal_row(ResolutionStatus settled)
    {
        Assert.IsFalse(StaleWriteGuard.Allows(
            ResolutionStatus.Pending,
            Row(ResolutionStatus.Pending, MessageType.EventRequest, "m-2"),
            Row(settled, MessageType.ResolutionResponse)));

        Assert.IsFalse(StaleWriteGuard.Allows(
            ResolutionStatus.Deferred,
            Row(ResolutionStatus.Deferred, MessageType.DeferralResponse, "m-2"),
            Row(settled, MessageType.ResolutionResponse)));
    }

    [TestMethod]
    [DataRow(MessageType.ResubmissionRequest)]
    [DataRow(MessageType.SkipRequest)]
    [DataRow(MessageType.HandoffCompletedRequest)]
    [DataRow(MessageType.HandoffFailedRequest)]
    [DataRow(MessageType.PendingHandoffResponse)]
    public void A_request_stage_write_is_refused_over_a_non_request_stage_Pending_row(MessageType rowType)
    {
        Assert.IsFalse(StaleWriteGuard.Allows(
            ResolutionStatus.Pending,
            Row(ResolutionStatus.Pending, MessageType.EventRequest, "m-2"),
            Row(ResolutionStatus.Pending, rowType)));
    }

    [TestMethod]
    [DataRow(ResolutionStatus.Completed, false)]
    [DataRow(ResolutionStatus.Skipped, false)]
    [DataRow(ResolutionStatus.Failed, true)]
    [DataRow(ResolutionStatus.DeadLettered, true)]
    [DataRow(ResolutionStatus.Unsupported, true)]
    [DataRow(ResolutionStatus.Deferred, true)]
    [DataRow(ResolutionStatus.Pending, true)]
    public void A_handoff_park_is_refused_only_over_Completed_and_Skipped(ResolutionStatus rowStatus, bool expected)
    {
        Assert.AreEqual(expected, StaleWriteGuard.Allows(
            ResolutionStatus.Pending,
            Row(ResolutionStatus.Pending, MessageType.PendingHandoffResponse, "ho-1"),
            Row(rowStatus, MessageType.ResolutionResponse)));
    }

    [TestMethod]
    [DataRow(MessageType.ResubmissionRequest)]
    [DataRow(MessageType.SkipRequest)]
    [DataRow(MessageType.RetryRequest)]
    [DataRow(MessageType.ContinuationRequest)]
    [DataRow(MessageType.HandoffCompletedRequest)]
    public void A_control_request_reopens_any_row(MessageType control)
    {
        foreach (var rowStatus in new[]
        {
            ResolutionStatus.Completed, ResolutionStatus.Skipped, ResolutionStatus.Failed,
            ResolutionStatus.DeadLettered, ResolutionStatus.Unsupported, ResolutionStatus.Pending,
            ResolutionStatus.Deferred,
        })
        {
            Assert.IsTrue(
                StaleWriteGuard.Allows(
                    ResolutionStatus.Pending,
                    Row(ResolutionStatus.Pending, control, "ctl-1"),
                    Row(rowStatus, MessageType.ResolutionResponse, parentMessageId: "req-1")),
                $"{control} over {rowStatus}");
        }
    }

    [TestMethod]
    [DataRow(ResolutionStatus.Completed, false)]
    [DataRow(ResolutionStatus.Skipped, false)]
    [DataRow(ResolutionStatus.Failed, false)]
    [DataRow(ResolutionStatus.DeadLettered, false)]
    [DataRow(ResolutionStatus.Unsupported, false)]
    [DataRow(ResolutionStatus.Pending, true)]
    [DataRow(ResolutionStatus.Deferred, true)]
    public void A_duplicate_skip_is_refused_over_every_settled_row(ResolutionStatus rowStatus, bool expected)
    {
        // The inbox answers a delivery it already processed with a SkipResponse. It records no
        // decision of its own, so it must not rewrite a settled row (a Completed replay, an
        // operator's skip); it still lands on a row that isn't settled yet.
        var duplicateSkip = Row(ResolutionStatus.Skipped, MessageType.SkipResponse, "dup-1");
        duplicateSkip.Reason = NimBus.Core.Inbox.InboxMiddleware.DuplicateReason;

        Assert.AreEqual(expected, StaleWriteGuard.Allows(
            ResolutionStatus.Skipped,
            duplicateSkip,
            Row(rowStatus, MessageType.ResolutionResponse, parentMessageId: "req-1")));
    }

    [TestMethod]
    [DataRow(ResolutionStatus.Completed, false)]
    [DataRow(ResolutionStatus.Skipped, false)]
    [DataRow(ResolutionStatus.Failed, false)]
    [DataRow(ResolutionStatus.DeadLettered, false)]
    [DataRow(ResolutionStatus.Unsupported, false)]
    [DataRow(ResolutionStatus.Pending, true)]
    [DataRow(ResolutionStatus.Deferred, true)]
    [DataRow(ResolutionStatus.Published, true)]
    [DataRow(ResolutionStatus.TooManyRequests, true)]
    public void A_handoff_failure_request_is_refused_over_every_settled_row(ResolutionStatus rowStatus, bool expected)
    {
        Assert.AreEqual(expected, StaleWriteGuard.Allows(
            ResolutionStatus.Pending,
            Row(ResolutionStatus.Pending, MessageType.HandoffFailedRequest, "hf-1"),
            Row(rowStatus, MessageType.ResolutionResponse, parentMessageId: "req-1")));
    }

    [TestMethod]
    [DataRow("DuplicateDetected ")]
    [DataRow("duplicatedetected")]
    [DataRow(null)]
    public void A_skip_whose_reason_is_not_exactly_the_duplicate_reason_is_not_a_duplicate(string? reason)
    {
        var skip = Row(ResolutionStatus.Skipped, MessageType.SkipResponse, "skip-1");
        skip.Reason = reason;

        Assert.IsFalse(StaleWriteGuard.IsDuplicateSkip(skip));
    }

    [TestMethod]
    public void An_operator_skip_still_replaces_a_Completed_row()
    {
        Assert.IsTrue(StaleWriteGuard.Allows(
            ResolutionStatus.Skipped,
            Row(ResolutionStatus.Skipped, MessageType.SkipResponse, "skip-1"),
            Row(ResolutionStatus.Completed, MessageType.ResolutionResponse, parentMessageId: "req-1")));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("Skipped by operator")]
    [DataRow("InvalidOperationException: bad input Classified as Discard by TestClassifier.")]
    [DataRow("DuplicateDetected ")]
    [DataRow("duplicatedetected")]
    public void An_automatic_retry_resolution_is_refused_over_a_non_duplicate_Skipped_row(string? skipReason)
    {
        var skipped = Row(ResolutionStatus.Skipped, MessageType.SkipResponse, "skip-1", parentMessageId: "skip-req-1");
        skipped.Reason = skipReason;

        var retryResolution = Row(ResolutionStatus.Completed, MessageType.ResolutionResponse, "rsp-retry-1", parentMessageId: "retry-1");
        retryResolution.RetryCount = 1;
        retryResolution.OriginatingFrom = Constants.RetryId;

        Assert.IsFalse(StaleWriteGuard.Allows(ResolutionStatus.Completed, retryResolution, skipped));
    }

    [TestMethod]
    public void An_automatic_retry_resolution_is_allowed_over_a_DuplicateDetected_Skipped_row()
    {
        var duplicateSkip = Row(ResolutionStatus.Skipped, MessageType.SkipResponse, "dup-1", parentMessageId: "req-1");
        duplicateSkip.Reason = NimBus.Core.Inbox.InboxMiddleware.DuplicateReason;

        var retryResolution = Row(ResolutionStatus.Completed, MessageType.ResolutionResponse, "rsp-retry-1", parentMessageId: "retry-1");
        retryResolution.RetryCount = 1;
        retryResolution.OriginatingFrom = Constants.RetryId;

        Assert.IsTrue(StaleWriteGuard.Allows(ResolutionStatus.Completed, retryResolution, duplicateSkip));
    }

    [TestMethod]
    [DataRow(ResolutionStatus.Failed)]
    [DataRow(ResolutionStatus.DeadLettered)]
    [DataRow(ResolutionStatus.Completed)]
    [DataRow(ResolutionStatus.Unsupported)]
    [DataRow(ResolutionStatus.Pending)]
    [DataRow(ResolutionStatus.Deferred)]
    public void An_automatic_retry_resolution_is_allowed_over_every_status_except_Skipped(ResolutionStatus rowStatus)
    {
        var current = Row(rowStatus, MessageType.ErrorResponse, "cur-1", parentMessageId: "req-1");

        var retryResolution = Row(ResolutionStatus.Completed, MessageType.ResolutionResponse, "rsp-retry-1", parentMessageId: "retry-1");
        retryResolution.RetryCount = 1;
        retryResolution.OriginatingFrom = Constants.RetryId;

        Assert.IsTrue(StaleWriteGuard.Allows(ResolutionStatus.Completed, retryResolution, current));
    }

    [TestMethod]
    [DataRow(null, "Retry")]
    [DataRow(0, "Retry")]
    [DataRow(1, null)]
    [DataRow(1, "Manager")]
    [DataRow(1, "OrderEndpoint")]
    [DataRow(1, "Retry ")]
    [DataRow(1, "retry")]
    public void A_resolution_missing_either_automatic_retry_marker_still_applies_over_Skipped(
        int? retryCount, string? originatingFrom)
    {
        var skipped = Row(ResolutionStatus.Skipped, MessageType.SkipResponse, "skip-1", parentMessageId: "skip-req-1");
        skipped.Reason = "Skipped by operator";

        var resolution = Row(ResolutionStatus.Completed, MessageType.ResolutionResponse, "rsp-1", parentMessageId: "resub-1");
        resolution.RetryCount = retryCount;
        resolution.OriginatingFrom = originatingFrom;

        Assert.IsTrue(StaleWriteGuard.Allows(ResolutionStatus.Completed, resolution, skipped));
    }
}
