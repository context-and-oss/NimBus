#pragma warning disable CA1707, CA1515, CA2007
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Diagnostics;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.Resolver.Services;
using NimBus.Testing.Conformance;
using static NimBus.Resolver.Tests.ResolverTestMessages;
using FakeCosmosDbClient = NimBus.Resolver.Tests.ResolverServiceTests.FakeCosmosDbClient;
using RecordingAlertNotifier = NimBus.Resolver.Tests.ResolverAlertTests.RecordingAlertNotifier;

namespace NimBus.Resolver.Tests;

/// <summary>
/// A terminal response the store refuses (a late copy of an older attempt's response) is kept in
/// history, settled normally, counted under <c>nimbus.resolver.outcome_ignored</c> and never alerts.
/// The store-side rule is described in <c>docs/storage-providers.md</c>.
/// </summary>
[TestClass]
public class ResolverLateTerminalResponseTests
{
    private const string OutcomeIgnored = "nimbus.resolver.outcome_ignored";

    private static FakeMessageContext Response(MessageType type, string endpoint, string messageId, string parentMessageId)
    {
        var message = CreateMessageContext(type, to: Constants.ResolverId, from: endpoint,
            messageId: messageId, parentMessageId: parentMessageId);
        if (type == MessageType.ErrorResponse)
        {
            message.MessageContent.ErrorContent = new ErrorContent { ErrorText = "Handler threw" };
        }

        return message;
    }

    private static long IgnoredFor(ResolverTelemetryCapture telemetry, string endpoint) =>
        telemetry.Measurements
            .Where(m => m.Name == OutcomeIgnored
                && m.Tags.TryGetValue(MessagingAttributes.NimBusEndpoint, out var tag)
                && Equals(tag, endpoint))
            .Sum(m => m.Value);

    [TestMethod]
    public async Task A_refused_terminal_write_keeps_history_completes_counts_and_does_not_alert()
    {
        const string endpoint = "LateTerminalRefusedEndpoint";
        using var telemetry = ResolverTelemetryCapture.Start();
        var alerts = new RecordingAlertNotifier();
        var store = new FakeCosmosDbClient { FailedUploadResult = false };
        var service = new ResolverService(store, alertNotifier: alerts);
        var message = Response(MessageType.ErrorResponse, endpoint, "err-1", "req-1");

        await service.Handle(message);

        Assert.AreEqual("err-1", store.StoredMessages.Single().MessageId, "the copy is kept in message history");
        Assert.AreEqual(1, store.FailedUploads.Count);
        Assert.AreEqual(1, message.CompletedCalls);
        Assert.AreEqual(0, message.DeadLetterCalls);
        Assert.AreEqual(0, message.ScheduleRedeliveryCalls);
        Assert.AreEqual(0, alerts.Contexts.Count, "a refused write must not alert");
        Assert.AreEqual(1, IgnoredFor(telemetry, endpoint));
    }

    [TestMethod]
    public async Task A_late_error_copy_after_a_retried_success_is_ignored_end_to_end()
    {
        const string endpoint = "LateTerminalEndToEndEndpoint";
        using var telemetry = ResolverTelemetryCapture.Start();
        var alerts = new RecordingAlertNotifier();
        var store = new InMemoryMessageStore();
        var service = new ResolverService(store, alertNotifier: alerts);

        // R1 fails: applied, alerts.
        await service.Handle(Response(MessageType.ErrorResponse, endpoint, "err-1", "req-1"));
        Assert.AreEqual(1, alerts.Contexts.Count, "an applied failure still alerts");
        Assert.AreEqual(ResolutionStatus.Failed, alerts.Contexts.Single().Status);

        // The policy retry R2 succeeds.
        await service.Handle(Response(MessageType.ResolutionResponse, endpoint, "rsp-2", "retry-2"));

        // A copy of R1's ErrorResponse (same MessageId) arrives late.
        var lateCopy = Response(MessageType.ErrorResponse, endpoint, "err-1", "req-1");
        await service.Handle(lateCopy);

        var row = await store.GetEvent(endpoint, "event-1");
        Assert.AreEqual(ResolutionStatus.Completed, row!.ResolutionStatus);
        Assert.AreEqual("rsp-2", row.LastMessageId);
        Assert.AreEqual(1, alerts.Contexts.Count, "the late copy must not alert");
        Assert.AreEqual(1, lateCopy.CompletedCalls);
        Assert.AreEqual(0, lateCopy.DeadLetterCalls);
        Assert.AreEqual(0, lateCopy.ScheduleRedeliveryCalls);
        Assert.IsNotNull(await store.GetMessage("event-1", "err-1"), "the copy is in message history");
        Assert.AreEqual(1, IgnoredFor(telemetry, endpoint));
    }
}
