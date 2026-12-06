#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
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
    public async Task Bulk_resubmit_skips_recent_events_and_rows_that_changed_mid_run()
    {
        var harness = BulkResubmitHarness.Create(Endpoint);
        var oldTime = DateTime.UtcNow.AddMinutes(-25);

        await harness.SeedFailedAsync("evt-eligible", updatedAt: oldTime);
        await harness.SeedFailedAsync("evt-too-new", updatedAt: DateTime.UtcNow.AddMinutes(-2));
        await harness.SeedFailedAsync("evt-resolved-mid-run", updatedAt: oldTime);
        await harness.SeedFailedAsync("evt-retried-mid-run", updatedAt: oldTime);

        harness.OnBeforeLookup = async eventId =>
        {
            if (eventId == "evt-resolved-mid-run")
            {
                // The success is a new response with its own id, recorded in history first.
                await harness.Store.StoreMessage(new MessageEntity
                {
                    EventId = "evt-resolved-mid-run",
                    MessageId = "rsp-evt-resolved-mid-run",
                    SessionId = "sess-evt-resolved-mid-run",
                    MessageType = MessageType.ResolutionResponse,
                    EnqueuedTimeUtc = DateTime.UtcNow,
                    EventTypeId = "Demo.Type",
                    From = Endpoint,
                    To = "Resolver",
                    OriginatingMessageId = "req-evt-resolved-mid-run",
                    MessageContent = new MessageContent(),
                });
                await OperatorCommandTestRows.SeedFailedRowAsync(
                    harness.Store, Endpoint, "evt-resolved-mid-run", "sess-evt-resolved-mid-run",
                    "rsp-evt-resolved-mid-run", ResolutionStatus.Completed);
            }
            else if (eventId == "evt-retried-mid-run")
            {
                await harness.SeedFailedAsync("evt-retried-mid-run", updatedAt: DateTime.UtcNow, messageId: "term-evt-retried-mid-run-2");
            }
        };

        var result = await harness.Sut.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(1, result.Processed, string.Join("; ", result.Errors ?? new List<string>()));
        Assert.AreEqual(1, result.Succeeded);
        Assert.AreEqual(0, result.Failed);
        CollectionAssert.AreEqual(new[] { "evt-eligible" }, harness.Manager.Resubmitted.ToArray());
        Assert.IsNotNull(await harness.Store.GetEvent(Endpoint, "evt-too-new"));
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

    private BulkResubmitHarness(string endpoint, InMemoryMessageStore store, IPlatform platform, IManagerClient? sendThrough, bool allowRole)
    {
        _endpoint = endpoint;
        Store = store;
        Manager = new RecordingResubmitManagerClient(sendThrough);
        Audit = new BulkSkipHarness.RecordingAudit();
        var coordinator = new OperatorCommandCoordinator(
            store,
            Manager,
            new ConfigurableAuthorization(allowRole),
            Audit,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            platform,
            NullLogger<OperatorCommandCoordinator>.Instance);
        _commands = new InterceptingCommands(coordinator, FailLookupFor);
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

    public InMemoryMessageStore Store { get; }

    public RecordingResubmitManagerClient Manager { get; }

    public BulkSkipHarness.RecordingAudit Audit { get; }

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
        new(endpoint, new InMemoryMessageStore(), new SingleEndpointPlatform(), sendThrough, allowRole);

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

    internal sealed class RecordingResubmitManagerClient(IManagerClient? sendThrough) : IManagerClient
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
            Requests.Enqueue(new ResubmitCall(errorResponse.EventId, errorResponse.SessionId, errorResponse.MessageId, endpoint, eventTypeId, eventJson));
        }

        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId) =>
            throw new AssertFailedException("Bulk resubmit must not skip.");
    }

    private sealed class InterceptingCommands(IOperatorCommands inner, HashSet<string> failFor) : IOperatorCommands
    {
        public Func<string, Task>? OnBeforeLookup { get; set; }

        public Task<OperatorTargetLookup> FindByMessageAsync(string eventId, string messageId) =>
            inner.FindByMessageAsync(eventId, messageId);

        public async Task<OperatorTargetLookup> FindCurrentAsync(string endpointId, string eventId)
        {
            if (OnBeforeLookup != null)
                await OnBeforeLookup(eventId);
            if (failFor.Contains(eventId))
                throw new InvalidOperationException("Store unavailable");
            return await inner.FindCurrentAsync(endpointId, eventId);
        }

        public Task<string> ResolveEventTypeIdAsync(OperatorCommandTarget target) => inner.ResolveEventTypeIdAsync(target);

        public Task<OperatorCommandResult> ResubmitAsync(OperatorCommandTarget target, OperatorCommandContext context) =>
            inner.ResubmitAsync(target, context);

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
