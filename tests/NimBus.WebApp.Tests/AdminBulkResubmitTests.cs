#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using NimBus.Core;
using NimBus.Core.Messages;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Operations;
using CoreConstants = NimBus.Core.Messages.Constants;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Regression and behaviour tests for <see cref="AdminService.BulkResubmitFailedAsync"/>:
/// collects all eligible events before mutating (P7a), routes each item through
/// <see cref="IOperatorCommands"/> for optimistic concurrency, payload fallback, and auditing,
/// and sends <see cref="MessageType.ResubmissionRequest"/> to the endpoint topic.
/// </summary>
[TestClass]
public sealed class AdminBulkResubmitTests
{
    private const string Endpoint = "Crm";

    [TestMethod]
    public async Task Bulk_resubmit_across_multiple_pages_processes_all_eligible_events()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var expected = new List<string>();
        var eligibleAt = DateTime.UtcNow.AddMinutes(-30);
        for (var i = 0; i < 35; i++)
        {
            var eventId = $"evt-{i:D2}";
            expected.Add(eventId);
            await harness.SeedFailedAsync(eventId, updatedAt: eligibleAt.AddSeconds(-i), payload: $"{{\"n\":{i}}}");
        }

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(35, result.Processed, string.Join("; ", result.Errors ?? new List<string>()));
        Assert.AreEqual(35, result.Succeeded);
        Assert.AreEqual(0, result.Failed);
        CollectionAssert.AreEquivalent(expected, harness.Manager.Resubmitted.ToArray());
        Assert.AreEqual(35, harness.Audit.Required.Count(type => type == MessageAuditType.Resubmit),
            "Each resubmitted event records its own Resubmit audit row.");
    }

    [TestMethod]
    public async Task Bulk_resubmit_resolves_payload_from_event_history_for_failed_handoff_and_cloud_event()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var oldTime = DateTime.UtcNow.AddMinutes(-30);

        // Failed handoff: ErrorResponse has no EventContent and no EventTypeId; original EventRequest carries both.
        await harness.SeedFailedWithoutErrorPayloadAsync(
            "evt-handoff",
            updatedAt: oldTime,
            historyMessage: new MessageEntity
            {
                EventId = "evt-handoff",
                MessageId = "req-evt-handoff",
                SessionId = "sess-evt-handoff",
                MessageType = MessageType.EventRequest,
                EventTypeId = "Handoff.OrderCreated",
                EnqueuedTimeUtc = oldTime.AddMinutes(-1),
                From = "Publisher",
                To = Endpoint,
                OriginatingMessageId = "req-evt-handoff",
                MessageContent = new MessageContent
                {
                    EventContent = new EventContent { EventTypeId = "Handoff.OrderCreated", EventJson = "{\"order\":1}" },
                },
            });

        // CloudEvent: ErrorResponse has no EventContent; PendingHandoffResponse carries the validated JSON.
        await harness.SeedFailedWithoutErrorPayloadAsync(
            "evt-cloud",
            updatedAt: oldTime,
            historyMessage: new MessageEntity
            {
                EventId = "evt-cloud",
                MessageId = "parked-evt-cloud",
                SessionId = "sess-evt-cloud",
                MessageType = MessageType.PendingHandoffResponse,
                EventTypeId = "Cloud.InvoiceIssued",
                EnqueuedTimeUtc = oldTime.AddMinutes(-1),
                From = Endpoint,
                To = "Resolver",
                OriginatingMessageId = "req-evt-cloud",
                MessageContent = new MessageContent
                {
                    EventContent = new EventContent { EventTypeId = "Cloud.InvoiceIssued", EventJson = "{\"invoice\":2}" },
                },
            });

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(2, result.Succeeded, string.Join("; ", result.Errors ?? new List<string>()));
        Assert.AreEqual(0, result.Failed);

        var handoffCall = harness.Manager.Requests.Single(r => r.EventId == "evt-handoff");
        Assert.AreEqual("Handoff.OrderCreated", handoffCall.EventTypeId);
        Assert.AreEqual("{\"order\":1}", handoffCall.EventJson);

        var cloudCall = harness.Manager.Requests.Single(r => r.EventId == "evt-cloud");
        Assert.AreEqual("Cloud.InvoiceIssued", cloudCall.EventTypeId);
        Assert.AreEqual("{\"invoice\":2}", cloudCall.EventJson);
    }

    [TestMethod]
    public async Task Bulk_resubmit_publishes_manager_resubmission_request_to_endpoint_topic()
    {
        var bus = new BulkSkipHarness.RecordingServiceBusClient();
        var harness = BulkResubmitHarness.Create(Endpoint, sendThrough: new ManagerClient(bus));
        await harness.SeedFailedAsync("evt-wire", updatedAt: DateTime.UtcNow.AddMinutes(-20), payload: "{\"id\":42}", eventTypeId: "Order.Placed");

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(1, result.Succeeded, string.Join("; ", result.Errors ?? new List<string>()));
        Assert.AreEqual(Endpoint, bus.LastSenderEntityPath);
        var sent = bus.Sender.SentMessages.Single();
        Assert.AreEqual("sess-evt-wire", sent.SessionId);
        Assert.AreEqual(nameof(MessageType.ResubmissionRequest), sent.ApplicationProperties["MessageType"]);
        Assert.AreEqual("evt-wire", sent.ApplicationProperties["EventId"]);
        Assert.AreEqual(Endpoint, sent.ApplicationProperties["To"]);
        Assert.AreEqual(CoreConstants.ManagerId, sent.ApplicationProperties["From"]);
        Assert.AreEqual("term-evt-wire", sent.ApplicationProperties["ParentMessageId"]);

        var content = JsonConvert.DeserializeObject<MessageContent>(sent.Body.ToString());
        Assert.IsNotNull(content?.EventContent);
        Assert.AreEqual("Order.Placed", content.EventContent.EventTypeId);
        Assert.AreEqual("{\"id\":42}", content.EventContent.EventJson);
    }

    [TestMethod]
    public async Task Bulk_resubmit_leaves_recent_failures_and_other_statuses_untouched()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        await harness.SeedFailedAsync("evt-eligible", updatedAt: DateTime.UtcNow.AddMinutes(-25));
        await harness.SeedFailedAsync("evt-too-new", updatedAt: DateTime.UtcNow.AddMinutes(-2));
        var completed = await OperatorCommandTestRows.SeedFailedRowAsync(
            harness.Store, Endpoint, "evt-completed", "sess-evt-completed", "term-evt-completed", ResolutionStatus.Completed);
        completed.UpdatedAt = DateTime.UtcNow.AddMinutes(-25);
        var deadLettered = await OperatorCommandTestRows.SeedFailedRowAsync(
            harness.Store, Endpoint, "evt-dead", "sess-evt-dead", "term-evt-dead", ResolutionStatus.DeadLettered);
        deadLettered.UpdatedAt = DateTime.UtcNow.AddMinutes(-25);

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(1, result.Processed, string.Join("; ", result.Errors ?? new List<string>()));
        Assert.AreEqual(1, result.Succeeded);
        CollectionAssert.AreEqual(new[] { "evt-eligible" }, harness.ResubmitCalls.ToArray());
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, "evt-too-new"))!.ResolutionStatus);
        Assert.AreEqual(0, harness.Store.FilterSearches,
            "Selection reads Failed rows through GetFailedEventsAcrossEndpoints, which excludes archived rows on every provider.");
    }

    [TestMethod]
    public async Task Bulk_resubmit_reads_every_selection_page_before_the_first_lookup()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var eligibleAt = DateTime.UtcNow.AddMinutes(-30);
        for (var i = 0; i < 45; i++)
            await harness.SeedFailedAsync($"evt-{i:D2}", updatedAt: eligibleAt.AddSeconds(-i));

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(45, result.Succeeded, string.Join("; ", result.Errors ?? new List<string>()));
        var timeline = harness.Timeline.ToList();
        var pages = timeline.Count(entry => entry == "page");
        Assert.IsTrue(pages >= 3, $"45 rows at 20 per page take at least 3 pages, read {pages}.");
        var firstLookup = timeline.FindIndex(entry => entry.StartsWith("lookup:", StringComparison.Ordinal));
        Assert.AreEqual(pages, firstLookup, "Every selection page is read before the first row is looked up.");
    }

    [TestMethod]
    public async Task Bulk_resubmit_reports_a_row_completed_before_its_turn_as_changed_and_does_not_archive_it()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var oldTime = DateTime.UtcNow.AddMinutes(-25);
        await harness.SeedFailedAsync("evt-ok", updatedAt: oldTime);
        await harness.SeedFailedAsync("evt-completed", updatedAt: oldTime);

        harness.OnBeforeLookup = async eventId =>
        {
            if (eventId == "evt-completed")
            {
                // The success is a new response with its own id, recorded in history first.
                await harness.Store.StoreMessage(new MessageEntity
                {
                    EventId = "evt-completed",
                    MessageId = "rsp-evt-completed",
                    SessionId = "sess-evt-completed",
                    MessageType = MessageType.ResolutionResponse,
                    EnqueuedTimeUtc = DateTime.UtcNow,
                    EventTypeId = "Demo.Type",
                    From = Endpoint,
                    To = "Resolver",
                    OriginatingMessageId = "req-evt-completed",
                    MessageContent = new MessageContent(),
                });
                await OperatorCommandTestRows.SeedFailedRowAsync(
                    harness.Store, Endpoint, "evt-completed", "sess-evt-completed",
                    "rsp-evt-completed", ResolutionStatus.Completed);
            }
        };

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(2, result.Processed);
        Assert.AreEqual(1, result.Succeeded);
        Assert.AreEqual(1, result.Failed);
        CollectionAssert.AreEqual(new[] { "evt-completed: changed since selection" }, result.Errors!.ToArray());
        CollectionAssert.AreEqual(new[] { "evt-ok" }, harness.ResubmitCalls.ToArray(),
            "A changed row is not handed to the coordinator.");
        CollectionAssert.AreEqual(new[] { "evt-ok" }, harness.Manager.Resubmitted.ToArray());
        Assert.AreEqual(ResolutionStatus.Completed, (await harness.Store.GetEvent(Endpoint, "evt-completed"))!.ResolutionStatus,
            "The newer outcome stays visible: the bulk path does not archive it.");
    }

    [TestMethod]
    public async Task Bulk_resubmit_reports_rows_retried_or_removed_since_selection_as_changed()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var oldTime = DateTime.UtcNow.AddMinutes(-25);
        await harness.SeedFailedAsync("evt-ok", updatedAt: oldTime);
        await harness.SeedFailedAsync("evt-retried", updatedAt: oldTime);
        await harness.SeedFailedAsync("evt-removed", updatedAt: oldTime);

        harness.OnBeforeLookup = async eventId =>
        {
            if (eventId == "evt-retried")
                await harness.SeedFailedAsync("evt-retried", updatedAt: oldTime.AddMinutes(1), messageId: "term-evt-retried-2");
            else if (eventId == "evt-removed")
                await harness.Store.RemoveMessage("evt-removed", "sess-evt-removed", Endpoint);
        };

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(3, result.Processed);
        Assert.AreEqual(1, result.Succeeded);
        Assert.AreEqual(2, result.Failed);
        CollectionAssert.AreEquivalent(
            new[] { "evt-retried: changed since selection", "evt-removed: changed since selection" },
            result.Errors!.ToArray());
        CollectionAssert.AreEqual(new[] { "evt-ok" }, harness.ResubmitCalls.ToArray());
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, "evt-retried"))!.ResolutionStatus,
            "The retried row is neither resubmitted nor archived.");
    }

    [TestMethod]
    public async Task Bulk_resubmit_reports_a_stale_coordinator_result_as_changed()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var oldTime = DateTime.UtcNow.AddMinutes(-25);
        await harness.SeedFailedAsync("evt-ok", updatedAt: oldTime);
        await harness.SeedFailedAsync("evt-raced", updatedAt: oldTime);
        harness.ResubmitOverride = target => Task.FromResult(target.EventId == "evt-raced"
            ? new OperatorCommandResult(OperatorCommandStatus.Stale)
            : new OperatorCommandResult(OperatorCommandStatus.Accepted));

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(1, result.Succeeded);
        Assert.AreEqual(1, result.Failed);
        CollectionAssert.AreEqual(new[] { "evt-raced: changed since selection" }, result.Errors!.ToArray());
    }

    [TestMethod]
    public async Task Bulk_resubmit_passes_the_selection_version_and_never_calls_the_manager_or_archives_itself()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var oldTime = DateTime.UtcNow.AddMinutes(-25);
        await harness.SeedFailedAsync("evt-a", updatedAt: oldTime);
        await harness.SeedFailedAsync("evt-b", updatedAt: oldTime.AddSeconds(-1));
        var selected = (await harness.Store.GetFailedEventsAcrossEndpoints(new EventFilter(), new[] { Endpoint }, null, 50))
            .Events.Select(OperatorMessageVersion.From).ToList();

        // A coordinator that accepts without sending or archiving: anything sent or archived
        // would have come from BulkResubmitFailedAsync itself.
        harness.ResubmitOverride = _ => Task.FromResult(new OperatorCommandResult(OperatorCommandStatus.Accepted));

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(2, result.Succeeded);
        CollectionAssert.AreEquivalent(new[] { "evt-a", "evt-b" }, harness.ResubmitCalls.ToArray());
        CollectionAssert.AreEquivalent(selected, harness.ResubmitVersions.ToArray());
        Assert.AreEqual(0, harness.Manager.Resubmitted.Count, "The manager client is called only by the coordinator.");
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, "evt-a"))!.ResolutionStatus,
            "Only the coordinator archives.");
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, "evt-b"))!.ResolutionStatus);
    }

    [TestMethod]
    public async Task Bulk_resubmit_audits_each_row_before_its_command_is_sent()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var oldTime = DateTime.UtcNow.AddMinutes(-25);
        for (var i = 0; i < 7; i++)
            await harness.SeedFailedAsync($"evt-{i}", updatedAt: oldTime.AddSeconds(-i));

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(7, result.Succeeded, string.Join("; ", result.Errors ?? new List<string>()));
        var timeline = harness.Timeline.ToList();
        for (var i = 0; i < 7; i++)
        {
            var eventId = $"evt-{i}";
            var audit = timeline.IndexOf($"audit:{eventId}");
            var send = timeline.IndexOf($"send:{eventId}");
            Assert.IsTrue(audit >= 0 && send > audit, $"{eventId}: audit at {audit}, send at {send}.");
            Assert.IsTrue(harness.Audit.Rows.Any(row => row.Type == MessageAuditType.Resubmit && row.EventId == eventId && row.EndpointId == Endpoint));
        }
    }

    [TestMethod]
    public async Task Bulk_resubmit_starts_no_row_after_cancellation_and_finishes_the_rows_in_flight()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var oldTime = DateTime.UtcNow.AddMinutes(-25);
        for (var i = 0; i < 20; i++)
            await harness.SeedFailedAsync($"evt-{i:D2}", updatedAt: oldTime.AddSeconds(-i));

        using var request = new System.Threading.CancellationTokenSource();
        string? cancelledIn = null;
        harness.OnBeforeLookup = async eventId =>
        {
            if (Interlocked.CompareExchange(ref cancelledIn, eventId, null) == null)
                await request.CancelAsync();
        };

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint, request.Token);

        Assert.IsTrue(result.Processed is > 0 and < 20, $"Processed {result.Processed}.");
        Assert.AreEqual(result.Processed, result.Succeeded + result.Failed);
        Assert.AreEqual(result.Processed, harness.Timeline.Count(entry => entry.StartsWith("lookup:", StringComparison.Ordinal)),
            "Only rows started before the cancellation are looked up.");
        Assert.AreEqual(result.Processed, result.Succeeded, string.Join("; ", result.Errors ?? new List<string>()));
        CollectionAssert.Contains(harness.Manager.Resubmitted.ToArray(), cancelledIn,
            "The row in flight when the request was cancelled runs to completion.");
    }

    [TestMethod]
    public async Task Bulk_resubmit_stops_starting_rows_as_soon_as_the_request_is_cancelled()
    {
        // CancelAsync marks the request token cancelled at once but runs its callbacks later, on
        // the thread pool, and the linked source that gates the rows is cancelled by one of those
        // callbacks. The callback registered here runs first (callbacks run newest first) and
        // holds the thread until the run returns, which is the slow-runner timing that let every
        // row start in CI. Rows must stop on the request token itself.
        var harness = BulkResubmitHarness.Create(Endpoint);
        var oldTime = DateTime.UtcNow.AddMinutes(-25);
        for (var i = 0; i < 20; i++)
            await harness.SeedFailedAsync($"evt-{i:D2}", updatedAt: oldTime.AddSeconds(-i));

        using var request = new System.Threading.CancellationTokenSource();
        using var runReturned = new ManualResetEventSlim();
        string? cancelledIn = null;
        harness.OnBeforeLookup = eventId =>
        {
            if (Interlocked.CompareExchange(ref cancelledIn, eventId, null) == null)
            {
                request.Token.Register(() => runReturned.Wait(TimeSpan.FromSeconds(10)));
                _ = request.CancelAsync();
            }

            return Task.CompletedTask;
        };

        NimBus.WebApp.ManagementApi.BulkOperationResult result;
        try
        {
            result = await harness.Sut.BulkResubmitFailedAsync(Endpoint, request.Token);
        }
        finally
        {
            runReturned.Set();
        }

        Assert.IsTrue(result.Processed is > 0 and <= 5, $"Processed {result.Processed}: only the rows already started may finish.");
        Assert.AreEqual(result.Processed, harness.Timeline.Count(entry => entry.StartsWith("lookup:", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Bulk_resubmit_cancelled_before_any_row_starts_processes_nothing()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        await harness.SeedFailedAsync("evt-0", updatedAt: DateTime.UtcNow.AddMinutes(-25));

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint, new System.Threading.CancellationToken(canceled: true));

        Assert.AreEqual(0, result.Processed);
        Assert.AreEqual(0, result.Succeeded);
        Assert.AreEqual(0, result.Failed);
        Assert.AreEqual(0, harness.ResubmitCalls.Count);
    }

    [TestMethod]
    public async Task Bulk_resubmit_reports_a_row_without_event_content_and_sends_nothing()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var oldTime = DateTime.UtcNow.AddMinutes(-25);
        await harness.SeedFailedAsync("evt-ok", updatedAt: oldTime);
        await harness.SeedFailedWithoutErrorPayloadAsync("evt-empty", oldTime, historyMessage: new MessageEntity
        {
            EventId = "evt-empty",
            MessageId = "req-evt-empty",
            SessionId = "sess-evt-empty",
            MessageType = MessageType.EventRequest,
            EnqueuedTimeUtc = oldTime.AddMinutes(-1),
            From = "Publisher",
            To = Endpoint,
            MessageContent = new MessageContent(),
        });

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(1, result.Succeeded);
        Assert.AreEqual(1, result.Failed);
        CollectionAssert.AreEqual(new[] { "evt-empty: no event content" }, result.Errors!.ToArray());
        CollectionAssert.AreEqual(new[] { "evt-ok" }, harness.ResubmitCalls.ToArray());
    }

    [TestMethod]
    public async Task Bulk_resubmit_stops_and_sends_nothing_when_the_audit_log_is_unavailable()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var oldTime = DateTime.UtcNow.AddMinutes(-25);
        for (var i = 0; i < 8; i++)
            await harness.SeedFailedAsync($"evt-{i}", updatedAt: oldTime);
        harness.Audit.FailRequired = true;

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(0, result.Succeeded);
        Assert.AreEqual(0, harness.Manager.Resubmitted.Count);
        Assert.AreEqual(1, result.Errors!.Count, "The run stops at the first refusal rather than failing every row the same way.");
        StringAssert.Contains(result.Errors[0], "audit log is unavailable", StringComparison.Ordinal);
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, "evt-0"))!.ResolutionStatus);
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, "evt-7"))!.ResolutionStatus);
    }

    [TestMethod]
    public async Task Bulk_resubmit_stops_and_sends_nothing_when_forbidden()
    {
        var harness = BulkResubmitHarness.Create(Endpoint, allowRole: false);
        var oldTime = DateTime.UtcNow.AddMinutes(-25);
        for (var i = 0; i < 6; i++)
            await harness.SeedFailedAsync($"evt-{i}", updatedAt: oldTime);

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(0, result.Succeeded);
        Assert.AreEqual(0, harness.Manager.Resubmitted.Count);
        Assert.AreEqual(1, result.Errors!.Count, "A Forbidden refusal stops the batch once.");
        StringAssert.Contains(result.Errors[0], "Contributor", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Bulk_resubmit_reports_single_row_failures_and_continues()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var oldTime = DateTime.UtcNow.AddMinutes(-25);
        await harness.SeedFailedAsync("evt-send-fail", updatedAt: oldTime);
        await harness.SeedFailedAsync("evt-lookup-fail", updatedAt: oldTime);
        await harness.SeedFailedAsync("evt-ok", updatedAt: oldTime);
        harness.Manager.FailFor.Add("evt-send-fail");
        harness.FailLookupFor.Add("evt-lookup-fail");

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(3, result.Processed);
        Assert.AreEqual(1, result.Succeeded);
        Assert.AreEqual(2, result.Failed);
        Assert.AreEqual("evt-ok", harness.Manager.Resubmitted.Single());
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, "evt-send-fail"))!.ResolutionStatus,
            "A resubmit that was never sent releases its claim.");
        Assert.IsNull(await harness.Store.GetEvent(Endpoint, "evt-ok"),
            "An accepted resubmit archives its row.");
    }
}

internal sealed class BulkResubmitHarness
{
    private readonly string _endpoint;
    private readonly InterceptingCommands _commands;

    private BulkResubmitHarness(string endpoint, IPlatform platform, IManagerClient? sendThrough, bool allowRole)
    {
        _endpoint = endpoint;
        Store = new SelectionRecordingStore(Timeline);
        var store = Store;
        Manager = new RecordingResubmitManagerClient(sendThrough, Timeline);
        Audit = new TimelineAudit(Timeline);
        var coordinator = new OperatorCommandCoordinator(
            store,
            Manager,
            new ConfigurableAuthorization(allowRole),
            Audit,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            platform,
            NullLogger<OperatorCommandCoordinator>.Instance);
        _commands = new InterceptingCommands(coordinator, FailLookupFor, Timeline);
        Sut = new AdminService(
            platform: platform,
            messageStore: store,
            capabilities: null!,
            sbAdmin: null!,
            sbClient: null!,
            managerClient: Manager,
            subscriptionAdmin: null!,
            logger: NullLogger<AdminService>.Instance,
            rawCosmosClient: null,
            operatorCommands: _commands);
    }

    /// <summary>Selection pages, lookups, audit rows and sends, in the order they happened.</summary>
    public ConcurrentQueue<string> Timeline { get; } = new();

    public SelectionRecordingStore Store { get; }

    public RecordingResubmitManagerClient Manager { get; }

    public TimelineAudit Audit { get; }

    /// <summary>Event ids <see cref="IOperatorCommands.ResubmitAsync"/> was called for.</summary>
    public ConcurrentQueue<string> ResubmitCalls => _commands.ResubmitCalls;

    /// <summary>The target versions <see cref="IOperatorCommands.ResubmitAsync"/> was called with.</summary>
    public ConcurrentQueue<OperatorMessageVersion> ResubmitVersions => _commands.ResubmitVersions;

    /// <summary>When set, answers <see cref="IOperatorCommands.ResubmitAsync"/> instead of the coordinator.</summary>
    public Func<OperatorCommandTarget, Task<OperatorCommandResult>>? ResubmitOverride
    {
        get => _commands.ResubmitOverride;
        set => _commands.ResubmitOverride = value;
    }

    public AdminService Sut { get; }

    public HashSet<string> FailLookupFor { get; } = new(StringComparer.Ordinal);

    public Func<string, Task>? OnBeforeLookup
    {
        get => _commands.OnBeforeLookup;
        set => _commands.OnBeforeLookup = value;
    }

    public static BulkResubmitHarness Create(
        string endpoint,
        IManagerClient? sendThrough = null,
        bool allowRole = true) =>
        new(endpoint, new SingleEndpointPlatform(), sendThrough, allowRole);

    public async Task SeedFailedAsync(
        string eventId,
        DateTime updatedAt,
        string payload = "{\"ok\":true}",
        string eventTypeId = "Demo.Type",
        string? messageId = null)
    {
        // A later failure of the same event is a new ErrorResponse with its own id.
        messageId ??= "term-" + eventId;
        var sessionId = "sess-" + eventId;
        await Store.StoreMessage(new MessageEntity
        {
            EventId = eventId,
            MessageId = messageId,
            SessionId = sessionId,
            MessageType = MessageType.ErrorResponse,
            EnqueuedTimeUtc = updatedAt,
            EventTypeId = eventTypeId,
            From = _endpoint,
            To = "Resolver",
            OriginatingMessageId = "req-" + eventId,
            MessageContent = new MessageContent
            {
                EventContent = new EventContent { EventTypeId = eventTypeId, EventJson = payload },
            },
        });
        var row = await OperatorCommandTestRows.SeedFailedRowAsync(Store, _endpoint, eventId, sessionId, messageId, ResolutionStatus.Failed);
        row.UpdatedAt = updatedAt;
    }

    public async Task SeedFailedWithoutErrorPayloadAsync(
        string eventId,
        DateTime updatedAt,
        MessageEntity historyMessage)
    {
        var messageId = "term-" + eventId;
        var sessionId = "sess-" + eventId;
        await Store.StoreMessage(historyMessage);
        await Store.StoreMessage(new MessageEntity
        {
            EventId = eventId,
            MessageId = messageId,
            SessionId = sessionId,
            MessageType = MessageType.ErrorResponse,
            EnqueuedTimeUtc = updatedAt,
            EventTypeId = string.Empty,
            From = _endpoint,
            To = "Resolver",
            OriginatingMessageId = "req-" + eventId,
            MessageContent = new MessageContent(),
        });
        var row = await OperatorCommandTestRows.SeedFailedRowAsync(Store, _endpoint, eventId, sessionId, messageId, ResolutionStatus.Failed);
        row.UpdatedAt = updatedAt;
    }

    public sealed record ResubmitCall(string EventId, string SessionId, string MessageId, string Endpoint, string EventTypeId, string EventJson);

    private sealed class SingleEndpointPlatform : Platform
    {
        public SingleEndpointPlatform() => AddEndpoint(new Crm());
    }

    private sealed class Crm : NimBus.Core.Endpoints.Endpoint
    {
    }

    internal sealed class SelectionRecordingStore(ConcurrentQueue<string> timeline) : InMemoryMessageStore
    {
        public int FilterSearches { get; private set; }

        public override Task<NimBus.MessageStore.States.SearchResponse> GetEventsByFilter(EventFilter filter, string continuationToken, int maxSearchItemsCount)
        {
            FilterSearches++;
            return base.GetEventsByFilter(filter, continuationToken, maxSearchItemsCount);
        }

        public override async Task<NimBus.MessageStore.States.SearchResponse> GetFailedEventsAcrossEndpoints(
            EventFilter filter, IReadOnlyCollection<string> endpointIds, string? continuationToken, int maxItemCount)
        {
            var page = await base.GetFailedEventsAcrossEndpoints(filter, endpointIds, continuationToken, maxItemCount);
            timeline.Enqueue("page");
            return page;
        }
    }

    internal sealed record AuditRow(MessageAuditType Type, string? EventId, string? EndpointId);

    internal sealed class TimelineAudit(ConcurrentQueue<string> timeline) : IAuditLogService
    {
        public ConcurrentQueue<MessageAuditType> Required { get; } = new();

        public ConcurrentQueue<AuditRow> Rows { get; } = new();

        public bool FailRequired { get; set; }

        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            System.Threading.CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task LogRequiredAuditAsync(MessageAuditType type, HttpContext context, string? data = null, string? eventId = null,
            string? endpointId = null, string? eventTypeId = null, System.Threading.CancellationToken cancellationToken = default)
        {
            if (FailRequired)
                throw new AuditUnavailableException("store down");
            Required.Enqueue(type);
            Rows.Enqueue(new AuditRow(type, eventId, endpointId));
            timeline.Enqueue($"audit:{eventId}");
            return Task.CompletedTask;
        }
    }

    internal sealed class RecordingResubmitManagerClient(IManagerClient? sendThrough, ConcurrentQueue<string> timeline) : IManagerClient
    {
        public ConcurrentQueue<string> Resubmitted { get; } = new();

        public ConcurrentQueue<ResubmitCall> Requests { get; } = new();

        public HashSet<string> FailFor { get; } = new(StringComparer.Ordinal);

        public async Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson)
        {
            await Task.Yield();
            if (FailFor.Contains(errorResponse.EventId))
                throw new InvalidOperationException("Service Bus unavailable");
            if (sendThrough != null)
                await sendThrough.Resubmit(errorResponse, endpoint, eventTypeId, eventJson);
            Resubmitted.Enqueue(errorResponse.EventId);
            timeline.Enqueue($"send:{errorResponse.EventId}");
            Requests.Enqueue(new ResubmitCall(errorResponse.EventId, errorResponse.SessionId, errorResponse.MessageId, endpoint, eventTypeId, eventJson));
        }

        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId) =>
            throw new AssertFailedException("Bulk resubmit must not skip.");
    }

    private sealed class InterceptingCommands(IOperatorCommands inner, HashSet<string> failFor, ConcurrentQueue<string> timeline) : IOperatorCommands
    {
        public Func<string, Task>? OnBeforeLookup { get; set; }

        public Func<OperatorCommandTarget, Task<OperatorCommandResult>>? ResubmitOverride { get; set; }

        public ConcurrentQueue<string> ResubmitCalls { get; } = new();

        public ConcurrentQueue<OperatorMessageVersion> ResubmitVersions { get; } = new();

        public Task<OperatorTargetLookup> FindByMessageAsync(string eventId, string messageId) =>
            inner.FindByMessageAsync(eventId, messageId);

        public async Task<OperatorTargetLookup> FindCurrentAsync(string endpointId, string eventId)
        {
            timeline.Enqueue($"lookup:{eventId}");
            if (OnBeforeLookup != null)
                await OnBeforeLookup(eventId);
            if (failFor.Contains(eventId))
                throw new InvalidOperationException("Store unavailable");
            return await inner.FindCurrentAsync(endpointId, eventId);
        }

        public Task<string> ResolveEventTypeIdAsync(OperatorCommandTarget target) => inner.ResolveEventTypeIdAsync(target);

        public Task<OperatorCommandResult> ResubmitAsync(OperatorCommandTarget target, OperatorCommandContext context)
        {
            ResubmitCalls.Enqueue(target.EventId);
            ResubmitVersions.Enqueue(target.Version);
            timeline.Enqueue($"resubmit:{target.EventId}");
            return ResubmitOverride != null ? ResubmitOverride(target) : inner.ResubmitAsync(target, context);
        }

        public Task<OperatorCommandResult> ResubmitWithChangesAsync(OperatorCommandTarget target, string eventTypeId,
            string eventJson, string auditData, OperatorCommandContext context) =>
            inner.ResubmitWithChangesAsync(target, eventTypeId, eventJson, auditData, context);

        public Task<OperatorCommandResult> SkipAsync(OperatorCommandTarget target, OperatorCommandContext context) =>
            inner.SkipAsync(target, context);

        public Task<OperatorCommandResult> SetReportedAsync(string endpointId, string eventId, bool reported,
            string? ticketId, OperatorCommandContext context) =>
            inner.SetReportedAsync(endpointId, eventId, reported, ticketId, context);
    }

    private sealed class ConfigurableAuthorization(bool allow) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(allow);

        public Task<bool> HasRoleFreshAsync(AccessRole required, string endpointId) => Task.FromResult(allow);

        public Task<bool> CanReadPiiAsync() => Task.FromResult(allow);

        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess { SiteRole = allow ? AccessRole.Owner : AccessRole.None });

        public string? GetCurrentUserName() => "operator";
    }
}
