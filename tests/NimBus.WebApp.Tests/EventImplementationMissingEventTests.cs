#pragma warning disable CA1707, CA2007
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.ApplicationInsights;
using NimBus.WebApp.Services.Operations;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Single-row store lookups return null for a missing row on every provider, so the
/// event endpoints must answer 404 for an unknown event instead of mapping null (500)
/// or reporting a missing endpoint container.
/// </summary>
[TestClass]
public sealed class EventImplementationMissingEventTests
{
    [TestMethod]
    public async Task Unknown_unsupported_event_is_not_found()
    {
        var sut = Create();

        var result = await sut.GetEventUnsupportedEndpointIdEventIdAsync("Crm", "missing", "session");

        var notFound = result.Result as NotFoundObjectResult;
        Assert.IsNotNull(notFound);
        Assert.AreEqual("Event not found", notFound.Value);
    }

    [TestMethod]
    public async Task Unknown_deadlettered_event_is_not_found()
    {
        var sut = Create();

        var result = await sut.GetEventDeadletterEndpointIdEventIdAsync("Crm", "missing", "session");

        var notFound = result.Result as NotFoundObjectResult;
        Assert.IsNotNull(notFound);
        Assert.AreEqual("Event not found", notFound.Value);
    }

    [TestMethod]
    public async Task Unknown_event_is_not_found()
    {
        var sut = Create();

        var result = await sut.GetEventIdAsync("missing", "Crm");

        var notFound = result.Result as NotFoundObjectResult;
        Assert.IsNotNull(notFound);
        Assert.AreEqual("Event not found", notFound.Value);
    }

    [TestMethod]
    public async Task Resubmit_of_unknown_message_is_not_found()
    {
        var sut = Create();

        var result = await sut.PostResubmitEventIdsAsync("missing", "missing-message");

        AssertMessageNotFound(result);
    }

    [TestMethod]
    public async Task Skip_of_unknown_message_is_not_found()
    {
        var sut = Create();

        var result = await sut.PostSkipEventIdsAsync("missing", "missing-message");

        AssertMessageNotFound(result);
    }

    [TestMethod]
    public async Task Resubmit_with_changes_of_unknown_message_is_not_found()
    {
        var sut = Create();

        var result = await sut.PostResubmitWithChangesEventIdsAsync(
            new ResubmitWithChanges { EventTypeId = "CrmAccountCreated", EventContent = "{}" }, "missing", "missing-message");

        AssertMessageNotFound(result);
    }

    [TestMethod]
    public async Task Skip_proceeds_when_the_originating_request_is_missing()
    {
        // An ErrorResponse without its own event type whose originating request is
        // gone: skip routes on To and does not need the event type, so it must not NRE.
        var store = new InMemoryMessageStore();
        await store.StoreMessage(new MessageEntity
        {
            EventId = "evt-1",
            MessageId = "term-1",
            SessionId = "sess-1",
            MessageType = NimBus.Core.Messages.MessageType.ErrorResponse,
            From = "Crm",
            To = "Resolver",
            OriginatingMessageId = "req-gone",
        });
        var manager = new SkipCapturingManagerClient();

        await OperatorCommandTestRows.SeedRowForMessageAsync(store, "evt-1", "term-1");
        var result = await Create(store, manager).PostSkipEventIdsAsync("evt-1", "term-1");

        Assert.IsInstanceOfType<OkResult>(result);
        Assert.AreEqual("Crm", manager.Endpoint);
        Assert.IsNull(manager.EventTypeId);
    }

    [TestMethod]
    public async Task GetEventIdAsync_attaches_endpoint_scoped_report_metadata()
    {
        var store = new InMemoryMessageStore();
        await store.UploadFailedMessage("evt-1", "sess-1", "Crm", new NimBus.MessageStore.UnresolvedEvent
        {
            EventId = "evt-1",
            SessionId = "sess-1",
            EndpointId = "Crm",
            LastMessageId = "m-1",
            EventTypeId = "OrderPlaced",
        });
        await store.SetEventReport("Crm", "evt-1", isReported: true, reportedBy: "alice", ticketId: "OPS-42");

        var response = await Create(store).GetEventIdAsync("evt-1", "Crm");

        Assert.IsNotNull(response.Value);
        Assert.IsTrue(response.Value.IsReported);
        Assert.AreEqual("OPS-42", response.Value.TicketId);
        Assert.AreEqual("alice", response.Value.ReportedBy);
        Assert.IsNotNull(response.Value.ReportedAtUtc);
    }

    [TestMethod]
    public async Task GetEventIdAsync_shows_the_request_payload_recorded_under_the_endpoint_asked_for()
    {
        // Two endpoints hold rows for one event id: an endpoint chooses the event id of what it
        // sends to its own topic. Each endpoint's detail page shows its own request payload,
        // whichever row is newer.
        var store = new InMemoryMessageStore();
        await store.UploadFailedMessage("evt-1", "sess-1", "Crm", new NimBus.MessageStore.UnresolvedEvent
        {
            EventId = "evt-1",
            SessionId = "sess-1",
            EndpointId = "Crm",
            LastMessageId = "m-1",
            EventTypeId = "OrderPlaced",
        });
        await store.StoreMessage(Request("crm-req", "crm", "{\"crm\":1}", new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc)));
        await store.StoreMessage(Request("other-req", "Other", "{\"other\":1}", new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc)));

        var response = await Create(store).GetEventIdAsync("evt-1", "Crm");

        Assert.AreEqual("{\"crm\":1}", response.Value!.MessageContent.EventContent.EventJson);
    }

    [TestMethod]
    public async Task GetEventIdAsync_shows_no_payload_recorded_only_under_another_endpoint()
    {
        var store = new InMemoryMessageStore();
        await store.UploadFailedMessage("evt-1", "sess-1", "Crm", new NimBus.MessageStore.UnresolvedEvent
        {
            EventId = "evt-1",
            SessionId = "sess-1",
            EndpointId = "Crm",
            LastMessageId = "m-1",
            EventTypeId = "OrderPlaced",
        });
        await store.StoreMessage(Request("other-req", "Other", "{\"other\":1}", new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc)));

        var response = await Create(store).GetEventIdAsync("evt-1", "Crm");

        Assert.IsNotNull(response.Value);
        Assert.AreNotEqual("{\"other\":1}", response.Value.MessageContent?.EventContent?.EventJson);
    }

    [TestMethod]
    public async Task Event_details_logs_ignores_entries_with_null_to_and_from_without_throwing()
    {
        var appInsights = new StubAppInsightsService(
        [
            new LogEntry { Text = "missing-dimensions", To = null, From = null },
            new LogEntry { Text = "matching-to", To = "Crm", From = null },
            new LogEntry { Text = "matching-from", To = null, From = "Crm" },
        ]);
        var sut = Create(appInsights: appInsights);

        var response = await sut.GetEventDetailsLogsIdAsync("evt-1", "Crm");

        Assert.IsNotNull(response.Value);
        var texts = response.Value.Select(e => e.Text).ToList();
        CollectionAssert.AreEqual(new[] { "matching-to", "matching-from" }, texts);
    }

    [TestMethod]
    public async Task Event_details_logs_end_to_end_maps_audit_endpoint_id_and_excludes_other_endpoints()
    {
        var rawJson = """
            {
              "tables": [
                {
                  "columns": [
                    { "name": "timestamp", "type": "datetime" },
                    { "name": "message", "type": "string" },
                    { "name": "severityLevel", "type": "int" },
                    { "name": "customDimensions", "type": "dynamic" }
                  ],
                  "rows": [
                    ["2026-12-14T10:00:00Z", "runtime-crm", "1", "{\"NimBus.EventId\":\"evt-1\",\"NimBus.To\":\"Crm\"}"],
                    ["2026-12-14T10:01:00Z", "audit-crm", "1", "{\"NimBus.EventId\":\"evt-1\",\"EventId\":\"evt-1\",\"EndpointId\":\"Crm\"}"],
                    ["2026-12-14T10:02:00Z", "audit-other", "1", "{\"NimBus.EventId\":\"evt-1\",\"EventId\":\"evt-1\",\"EndpointId\":\"Erp\"}"],
                    ["2026-12-14T10:03:00Z", "no-endpoint", "1", "{\"NimBus.EventId\":\"evt-1\"}"]
                  ]
                }
              ]
            }
            """;
        var client = new HttpClient(new JsonHandler(rawJson)) { BaseAddress = new Uri("https://example.test/") };
        var sut = Create(appInsights: new ApplicationInsightsService(client));

        var response = await sut.GetEventDetailsLogsIdAsync("evt-1", "Crm");

        Assert.IsNotNull(response.Value);
        var texts = response.Value.Select(e => e.Text).ToList();
        CollectionAssert.AreEqual(new[] { "runtime-crm", "audit-crm" }, texts);
    }

    private static NimBus.MessageStore.MessageEntity Request(string messageId, string endpointId, string eventJson, DateTime enqueuedUtc) => new()
    {
        EventId = "evt-1",
        MessageId = messageId,
        SessionId = "sess-1",
        EndpointId = endpointId,
        MessageType = NimBus.Core.Messages.MessageType.EventRequest,
        EnqueuedTimeUtc = enqueuedUtc,
        EventTypeId = "OrderPlaced",
        To = endpointId,
        MessageContent = new NimBus.Core.Messages.MessageContent
        {
            EventContent = new NimBus.Core.Messages.EventContent { EventJson = eventJson, EventTypeId = "OrderPlaced" },
        },
    };

    private static void AssertMessageNotFound(IActionResult result)
    {
        var notFound = result as NotFoundObjectResult;
        Assert.IsNotNull(notFound, $"Expected 404, got {result?.GetType().Name}");
        Assert.AreEqual("Message not found", notFound.Value);
    }

    private static EventImplementation Create(InMemoryMessageStore? store = null, IManagerClient? manager = null, IApplicationInsightsService? appInsights = null) =>
        new(appInsights!, new Catalog(), manager!, null!, NullLogger<EventImplementation>.Instance,
            store ?? new InMemoryMessageStore(), new Authorization(), null!, new DeferredMessageInspectorTests.FakeClient(), new Audit(), null!,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() }, PayloadRedactionTests.NewRedaction(),
            NimBus.Core.Messages.PII.NullEventJsonMasker.Instance);

    private sealed class JsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) });
    }

    private sealed class StubAppInsightsService(IEnumerable<LogEntry> entries) : IApplicationInsightsService
    {
        public Task<IEnumerable<LogEntry>> GetLogs(string messageId, Microsoft.ApplicationInsights.DataContracts.SeverityLevel minimumLevel = Microsoft.ApplicationInsights.DataContracts.SeverityLevel.Information) =>
            Task.FromResult(entries);
        public Task<IEnumerable<LogEntry>> GetLogs(Filter filter) => Task.FromResult(entries);
        public Task<IEnumerable<LatencyMetric>> GetLatencyMetrics(TimeSpan period) => Task.FromResult<IEnumerable<LatencyMetric>>([]);
    }

    private sealed class Catalog : Platform { public Catalog() { AddEndpoint(new Crm()); } }
    private sealed class Crm : NimBus.Core.Endpoints.Endpoint { }
    private sealed class Authorization : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(true);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(true);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());
        public string GetCurrentUserName() => "operator";
    }
    private sealed class SkipCapturingManagerClient : IManagerClient
    {
        public string? Endpoint { get; private set; }
        public string? EventTypeId { get; private set; }

        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson) =>
            throw new NotSupportedException();

        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId)
        {
            Endpoint = endpoint;
            EventTypeId = eventTypeId;
            return Task.CompletedTask;
        }
    }
    private sealed class Audit : IAuditLogService
    {
        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
