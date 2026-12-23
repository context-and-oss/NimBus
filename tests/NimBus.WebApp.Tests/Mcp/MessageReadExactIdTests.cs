#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Protocol;
using NimBus.Core;
using NimBus.Core.Messages;
using NimBus.Core.Messages.PII;
using NimBus.Extensions.IntegrationIntelligence;
using NimBus.Extensions.IntegrationIntelligence.Evidence;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.IntegrationIntelligence;
using IEventApiController = NimBus.WebApp.ManagementApi.IEventApiController;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// The tools that read one message by its event id, through the REST implementation and its
/// real store search: another message whose id starts with the requested one, such as evt-10
/// beside evt-1, must not change what they answer, show or audit.
/// </summary>
[TestClass]
public sealed class MessageReadExactIdTests
{
    private const string Endpoint = "ErpEndpoint";
    private const string Id = "evt-1";
    private const string Longer = "evt-10";
    private const string OtherCasing = "EVT-1";
    private const string Sensitive = "Jane Roe";

    // Not in the test catalog, so its values count as possibly sensitive.
    private const string EventType = "CustomerMoved";

    [TestMethod]
    [DataRow("nimbus_get_message", Id, Longer, true, DisplayName = "get_message: newer longer id")]
    [DataRow("nimbus_get_message", Id, "EVT-1x", true, DisplayName = "get_message: newer longer id, other casing")]
    [DataRow("nimbus_get_classification", Id, Longer, true, DisplayName = "get_classification: newer longer id")]
    [DataRow("nimbus_get_failure_evidence", Id, Longer, true, DisplayName = "get_failure_evidence: newer longer id")]
    [DataRow("nimbus_get_message", Id, Longer, false, DisplayName = "get_message: older longer id")]
    [DataRow("nimbus_get_classification", Id, Longer, false, DisplayName = "get_classification: older longer id")]
    [DataRow("nimbus_get_failure_evidence", Id, Longer, false, DisplayName = "get_failure_evidence: older longer id")]
    public async Task A_message_is_found_beside_one_whose_id_starts_with_its_id(string tool, string id, string other, bool otherIsNewer)
    {
        await using var host = await StartAsync();
        await SeedAsync(host, otherIsNewer ? [id, other] : [other, id]);

        var (result, text) = await CallAsync(host, tool, Endpoint, id);

        Assert.IsFalse(result.IsError == true, text);
        var body = JsonSerializer.SerializeToElement(result.StructuredContent);
        var (eventId, attempt) = tool == "nimbus_get_message"
            ? (body.GetProperty("message").GetProperty("eventId"), body.GetProperty("message").GetProperty("latestMessageId"))
            : (body.GetProperty("eventId"), body.GetProperty("messageId"));
        Assert.AreEqual(id, eventId.GetString());
        Assert.AreEqual($"err-{id}", attempt.GetString());
    }

    [TestMethod]
    [DataRow("nimbus_get_message")]
    [DataRow("nimbus_get_classification")]
    [DataRow("nimbus_get_failure_evidence")]
    public async Task An_id_that_only_starts_other_ids_is_not_found(string tool)
    {
        await using var host = await StartAsync();
        await SeedAsync(host, [Longer]);

        var (result, text) = await CallAsync(host, tool, Endpoint, Id);

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(text, "[MessageNotFound]", StringComparison.Ordinal);
        Assert.IsFalse(text.Contains(Longer, StringComparison.Ordinal), text);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Store compares ids with casing")]
    [DataRow(true, DisplayName = "Store ignores casing, as SQL Server usually does")]
    public async Task An_id_in_another_casing_is_not_found(bool storeIgnoresCasing)
    {
        await using var host = await StartAsync(store: storeIgnoresCasing ? new IgnoresCasingStore() : new InMemoryMessageStore());
        await SeedAsync(host, [Id]);

        foreach (var tool in new[] { "nimbus_get_message", "nimbus_get_classification", "nimbus_get_failure_evidence" })
        {
            var (result, text) = await CallAsync(host, tool, Endpoint, OtherCasing);

            Assert.IsTrue(result.IsError, tool);
            StringAssert.Contains(text, "[MessageNotFound]", StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [DataRow("nimbus_get_message", $"SearchEvents {Endpoint}/", $"GetEventDetails {Endpoint}/{Id}")]
    [DataRow("nimbus_get_classification", $"SearchEvents {Endpoint}/")]
    [DataRow("nimbus_get_failure_evidence", $"SearchEvents {Endpoint}/")]
    public async Task The_same_audit_rows_are_written_as_for_a_message_without_such_a_neighbour(string tool, params string[] expected)
    {
        var data = new List<string?>();
        foreach (var ids in new[] { new[] { Id }, [Id, Longer] })
        {
            await using var host = await StartAsync();
            await SeedAsync(host, ids);

            var (result, text) = await CallAsync(host, tool, Endpoint, Id);

            Assert.IsFalse(result.IsError == true, text);
            var rows = host.Get<McpTestHost.RecordingAuditLog>().Rows;
            var written = string.Join(" | ", rows.Select(r => $"{r.Type} {r.EndpointId}/{r.EventId}"));
            Assert.AreEqual(string.Join(" | ", expected), written, string.Join(", ", ids));
            Assert.IsTrue(rows.All(r => !r.Denied), written);
            data.Add(rows[0].Data);
        }

        StringAssert.Contains(data[0], $"\"eventId\":\"{Id}\"", StringComparison.Ordinal);
        Assert.AreEqual(data[0], data[1]);
    }

    [TestMethod]
    [DataRow("nimbus_get_message", false, DisplayName = "get_message, other session")]
    [DataRow("nimbus_get_classification", false, DisplayName = "get_classification, other session")]
    [DataRow("nimbus_get_failure_evidence", false, DisplayName = "get_failure_evidence, other session")]
    [DataRow("nimbus_get_failure_evidence", true, DisplayName = "get_failure_evidence, same session")]
    public async Task Nothing_of_an_id_in_another_casing_is_returned(string tool, bool sameSession)
    {
        await using var host = await StartAsync(store: new IgnoresCasingStore());
        // The other casing failed in a row updated earlier. Its message was enqueued later, which
        // makes it the latest error, or earlier in the same session, which makes it a prior failure.
        await SeedAsync(host, [OtherCasing], enqueuedAfter: TimeSpan.FromMinutes(sameSession ? -5 : 5), session: "s1");
        await SeedAsync(host, [Id], session: sameSession ? "s1" : "s2");
        await SeedAsync(host, [Longer]);

        var (result, text) = await CallAsync(host, tool, Endpoint, Id);

        Assert.IsTrue(result.IsError, JsonSerializer.Serialize(result.StructuredContent));
        StringAssert.Contains(text, "[MessageNotFound]", StringComparison.Ordinal);
        Assert.IsFalse(text.Contains(OtherCasing, StringComparison.Ordinal), text);
    }

    [TestMethod]
    public async Task A_payload_recorded_for_an_id_in_another_casing_is_not_returned()
    {
        await using var host = await StartAsync(piiReader: true, store: new IgnoresCasingStore());
        // The request the failure names is stored only for the other casing, on another endpoint.
        await host.Get<InMemoryMessageStore>().StoreMessage(new MessageEntity
        {
            EventId = OtherCasing, MessageId = $"req-{Id}", EndpointId = "CrmEndpoint", SessionId = "s1", MessageType = MessageType.EventRequest,
            EnqueuedTimeUtc = DateTime.UtcNow, EventTypeId = EventType, From = "CrmEndpoint", To = "CrmEndpoint",
            MessageContent = new MessageContent { EventContent = new EventContent { EventTypeId = EventType, EventJson = "{\"name\":\"Other\"}" } },
        });
        await SeedAsync(host, [Id, Longer]);
        await using var client = await host.CreateClientAsync();

        var result = await client.CallToolAsync("nimbus_get_message",
            new Dictionary<string, object?> { ["endpointId"] = Endpoint, ["eventId"] = Id, ["includePayload"] = true });

        Assert.IsTrue(result.IsError, JsonSerializer.Serialize(result.StructuredContent));
        StringAssert.Contains(string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text)), "[MessageNotFound]", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("nimbus_get_message")]
    [DataRow("nimbus_get_classification")]
    [DataRow("nimbus_get_failure_evidence")]
    public async Task A_history_that_can_not_be_read_verifies_nothing(string tool)
    {
        // As a PiiReader nothing is scrubbed, so the first history read is the check of the ids.
        var store = new IgnoresCasingStore { AfterFirstHistoryRead = () => throw new InvalidOperationException("The history is unavailable (test).") };
        await using var host = await StartAsync(piiReader: true, store: store);
        await SeedAsync(host, [Id, Longer]);

        var (result, text) = await CallAsync(host, tool, Endpoint, Id);

        Assert.IsTrue(result.IsError, JsonSerializer.Serialize(result.StructuredContent));
        StringAssert.Contains(text, "[MessageNotFound]", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(true, false, DisplayName = "A message in the history")]
    [DataRow(false, true, DisplayName = "A tracked event")]
    public async Task Evidence_is_not_built_from_an_id_in_another_casing_stored_after_the_lookup(bool message, bool tracked)
    {
        var store = new IgnoresCasingStore();
        await using var host = await StartAsync(piiReader: true, store: store);
        await SeedAsync(host, [Id], session: "s1");
        await SeedAsync(host, [Longer]);
        store.AfterFirstHistoryRead = () => SeedAsync(host, [OtherCasing], enqueuedAfter: TimeSpan.FromMinutes(-5), session: "s1", message: message, tracked: tracked);

        var (result, text) = await CallAsync(host, "nimbus_get_failure_evidence", Endpoint, Id);

        Assert.IsTrue(result.IsError, JsonSerializer.Serialize(result.StructuredContent));
        StringAssert.Contains(text, "[MessageNotFound]", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("nimbus_get_message")]
    [DataRow("nimbus_get_classification")]
    [DataRow("nimbus_get_failure_evidence")]
    public async Task A_classification_saved_for_an_id_in_another_casing_is_not_used(string tool)
    {
        await using var host = await StartAsync(store: new IgnoresCasingStore(), saved: Saved(OtherCasing));
        await SeedAsync(host, [Id, Longer]);

        var (result, text) = await CallAsync(host, tool, Endpoint, Id);

        Assert.IsTrue(result.IsError, JsonSerializer.Serialize(result.StructuredContent));
        StringAssert.Contains(text, "[MessageNotFound]", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task The_guidance_saved_for_the_message_itself_puts_resubmit_first()
    {
        await using var host = await StartAsync(store: new IgnoresCasingStore(), saved: Saved(Id));
        await SeedAsync(host, [Id, Longer]);

        var (result, text) = await CallAsync(host, "nimbus_get_message", Endpoint, Id);

        Assert.IsFalse(result.IsError == true, text);
        var first = JsonSerializer.SerializeToElement(result.StructuredContent).GetProperty("nextActions")[0];
        Assert.AreEqual("resubmit", first.GetProperty("id").GetString());
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Without PiiReader: scrubbed")]
    [DataRow(true, DisplayName = "PiiReader: as stored")]
    public async Task Sensitive_values_are_masked_as_for_a_message_without_such_a_neighbour(bool piiReader)
    {
        var reasons = new List<string?>();
        foreach (var ids in new[] { new[] { Id }, [Id, Longer] })
        {
            await using var host = await StartAsync(piiReader);
            await SeedAsync(host, ids);

            var (result, text) = await CallAsync(host, "nimbus_get_message", Endpoint, Id);

            Assert.IsFalse(result.IsError == true, text);
            reasons.Add(JsonSerializer.SerializeToElement(result.StructuredContent).GetProperty("message").GetProperty("deadLetterReason").GetString());
        }

        Assert.AreEqual(piiReader, reasons[0]!.Contains(Sensitive, StringComparison.Ordinal), reasons[0]);
        Assert.AreEqual(reasons[0], reasons[1]);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Without PiiReader: no payload")]
    [DataRow(true, DisplayName = "PiiReader: no payload")]
    public async Task The_payload_is_left_out_whichever_read_finds_the_message(bool piiReader)
    {
        foreach (var ids in new[] { new[] { Id }, [Id, Longer] })
        {
            await using var host = await StartAsync(piiReader);
            await SeedAsync(host, ids);
            using var scope = host.Get<IServiceScopeFactory>().CreateScope();
            scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext();

            var found = await scope.ServiceProvider.GetRequiredService<OperatorQueries>().FindEventAsync(Endpoint, Id);

            Assert.AreEqual(Id, found.Event.EventId);
            Assert.AreEqual(EventType, found.Event.MessageContent.EventContent.EventTypeId);
            Assert.IsNull(found.Event.MessageContent.EventContent.EventJson, string.Join(", ", ids));
        }
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Found by the search: no history read")]
    [DataRow(true, DisplayName = "Found by the exact read: history read")]
    public async Task The_history_is_read_only_when_the_search_returned_another_id(bool longerIsNewer)
    {
        var store = new CountingStore();
        // A PiiReader's rows are not scrubbed, and scrubbing reads the history too.
        await using var host = await StartAsync(piiReader: true, store: store);
        await SeedAsync(host, longerIsNewer ? [Id, Longer] : [Longer, Id]);
        using var scope = host.Get<IServiceScopeFactory>().CreateScope();
        scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext();

        var found = await scope.ServiceProvider.GetRequiredService<OperatorQueries>().FindEventAsync(Endpoint, Id);

        Assert.AreEqual(longerIsNewer, found.ByExactRead);
        Assert.AreEqual(longerIsNewer, store.HistoryReads > 0, $"{store.HistoryReads} reads");
        Assert.AreEqual(longerIsNewer ? 1 : 0, store.EventReads);
    }

    [TestMethod]
    [DataRow("nimbus_get_message")]
    [DataRow("nimbus_get_classification")]
    [DataRow("nimbus_get_failure_evidence")]
    public async Task A_caller_without_access_is_told_nothing_about_the_message(string tool)
    {
        // In the test catalog, but not among the endpoints the caller may read.
        const string unreadable = "BillingEndpoint";
        await using var host = await StartAsync();
        await SeedAsync(host, [Id, Longer], unreadable);

        var (result, text) = await CallAsync(host, tool, unreadable, Id);

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(text, "[EndpointNotFound]", StringComparison.Ordinal);
    }

    private static async Task<(CallToolResult Result, string Text)> CallAsync(McpTestHost host, string tool, string endpointId, string eventId)
    {
        await using var client = await host.CreateClientAsync();
        var result = await client.CallToolAsync(tool, new Dictionary<string, object?> { ["endpointId"] = endpointId, ["eventId"] = eventId });
        return (result, string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
    }

    private static Task<McpTestHost> StartAsync(bool piiReader = false, InMemoryMessageStore? store = null, FailureClassification? saved = null) => McpTestHost.StartLocalDevelopmentAsync(services =>
    {
        store ??= new InMemoryMessageStore();
        McpTestHost.UseStore(services, store);
        services.AddSingleton(new McpTestHost.StubAccess { PiiReader = piiReader, Contributor = saved is not null });
        services.AddSingleton<IEventJsonMasker>(new NameMasker());
        services.AddScoped<IEventApiController>(sp => new EventImplementation(null!, sp.GetRequiredService<IPlatform>(), null!, null!,
            NullLogger<EventImplementation>.Instance, store, sp.GetRequiredService<IEndpointAuthorizationService>(), null!, null!,
            sp.GetRequiredService<IAuditLogService>(), null!, sp.GetRequiredService<IHttpContextAccessor>(),
            sp.GetRequiredService<PayloadRedaction>(), sp.GetRequiredService<IEventJsonMasker>()));

        var options = new FailureClassificationOptions { Enabled = true, IntelligenceEnabled = true };
        var classifications = InterfaceFake<IFailureClassificationStore>.Create()
            .On(nameof(IFailureClassificationStore.GetLatestAsync), _ => Task.FromResult(saved))
            .On(nameof(IFailureClassificationStore.GetLatestOperationAsync), _ => Task.FromResult<ClassificationOperation?>(null))
            .Instance;
        services.AddSingleton(options);
        services.AddScoped<IIntegrationIntelligenceHost, WebAppIntegrationIntelligenceHostAdapter>();
        services.AddScoped(sp => new FailureClassificationReader(sp.GetRequiredService<IIntegrationIntelligenceHost>(), classifications, store));
        services.AddScoped(sp => new FailureClassificationRecorder(options, sp.GetRequiredService<IIntegrationIntelligenceHost>(), classifications,
            new FailureEvidenceBuilder(store, new NameMasker(), null, new IntelligenceDataRedactor(options), options), store));
    });

    private static FailureClassification Saved(string eventId) => new()
    {
        Id = "c-1", FailureMessageId = $"err-{Id}", Revision = 1, EventId = eventId, EventTypeId = EventType, EndpointId = Endpoint,
        Provider = FailureClassificationProviders.Agent, Model = "test", QuestionSetVersion = 2,
        Category = "transient_dependency", CategoryConfidence = 0.9, CategoryProbabilities = new Dictionary<string, double> { ["transient_dependency"] = 0.9 },
        RetryLikelihood = 0.9, ChangeRequiredLikelihood = 0.1, ExternalDependencyLikelihood = 0.8,
        Guidance = FailureGuidance.RetryMayHelp, EventPayloadIncluded = false, RequestedBy = "agent", CreatedAtUtc = DateTimeOffset.UtcNow,
    };

    /// <summary>Stores one failed message per id. The store stamps each write, so the last id is the newest.</summary>
    private static async Task SeedAsync(McpTestHost host, IReadOnlyList<string> eventIds, string endpointId = Endpoint,
        TimeSpan enqueuedAfter = default, string? session = null, bool message = true, bool tracked = true)
    {
        var store = host.Get<InMemoryMessageStore>();
        await store.SetEndpointMetadata(new EndpointMetadata { EndpointId = endpointId });
        DateTime? previous = null;
        foreach (var eventId in eventIds)
        {
            var sessionId = session ?? $"session-{eventId}";
            var enqueued = DateTime.UtcNow + enqueuedAfter;
            var content = new MessageContent
            {
                EventContent = new EventContent { EventTypeId = EventType, EventJson = $"{{\"name\":\"{Sensitive}\"}}" },
                ErrorContent = new ErrorContent { ErrorType = "TestException", ErrorText = $"Failure of {eventId}" },
            };
            if (message) await store.StoreMessage(new MessageEntity
            {
                EventId = eventId, MessageId = $"err-{eventId}", OriginatingMessageId = $"req-{eventId}", EndpointId = endpointId, SessionId = sessionId,
                MessageType = MessageType.ErrorResponse, EnqueuedTimeUtc = enqueued, EventTypeId = EventType,
                From = endpointId, To = "Resolver", MessageContent = content,
            });
            if (!tracked) continue;
            await store.UploadFailedMessage(eventId, sessionId, endpointId, new UnresolvedEvent
            {
                EventId = eventId, SessionId = sessionId, EndpointId = endpointId, LastMessageId = $"err-{eventId}",
                MessageType = MessageType.ErrorResponse, ResolutionStatus = ResolutionStatus.Failed, EventTypeId = EventType,
                EnqueuedTimeUtc = enqueued, DeadLetterReason = $"{Sensitive} has no address", MessageContent = content,
            });
            var updatedAt = (await store.GetEvent(endpointId, eventId))!.UpdatedAt;
            Assert.IsTrue(previous is null || updatedAt > previous, "Each message must be newer than the one before it.");
            previous = updatedAt;
        }
    }

    private sealed class CountingStore : InMemoryMessageStore, IMessageTrackingStore
    {
        public int HistoryReads { get; private set; }

        public int EventReads { get; private set; }

        Task<IEnumerable<MessageEntity>> IMessageTrackingStore.GetEventHistory(string eventId)
        {
            HistoryReads++;
            return GetEventHistory(eventId);
        }

        Task<UnresolvedEvent?> IMessageTrackingStore.GetEvent(string endpointId, string eventId)
        {
            EventReads++;
            return GetEvent(endpointId, eventId);
        }
    }

    /// <summary>Reads by event id as a database with a case-insensitive collation does.</summary>
    private sealed class IgnoresCasingStore : InMemoryMessageStore, IMessageTrackingStore
    {
        /// <summary>Runs once, when the first history read has its rows.</summary>
        public Func<Task>? AfterFirstHistoryRead { get; set; }

        public override async Task<UnresolvedEvent?> GetEvent(string endpointId, string eventId)
            => (await BothCasings(eventId, id => base.GetEvent(endpointId, id))).MaxBy(row => row!.UpdatedAt);

        async Task<MessageEntity?> IMessageTrackingStore.GetMessage(string eventId, string messageId)
            => (await BothCasings(eventId, id => GetMessage(id, messageId))).FirstOrDefault();

        async Task<MessageEntity?> IMessageTrackingStore.GetFailedMessage(string eventId, string endpointId)
            => (await BothCasings(eventId, id => GetFailedMessage(id, endpointId))).MaxBy(message => message!.EnqueuedTimeUtc);

        async Task<IEnumerable<MessageEntity>> IMessageTrackingStore.GetEventHistory(string eventId)
        {
            var history = (await BothCasings(eventId, GetEventHistory)).SelectMany(messages => messages).OrderBy(message => message.EnqueuedTimeUtc).ToList();
            var after = AfterFirstHistoryRead;
            AfterFirstHistoryRead = null;
            if (after is not null) await after();
            return history;
        }

        private static async Task<List<T>> BothCasings<T>(string eventId, Func<string, Task<T>> read)
            => (await Task.WhenAll(read(eventId.ToLowerInvariant()), read(eventId.ToUpperInvariant()))).Where(found => found is not null).ToList();
    }

    private sealed class NameMasker : IEventJsonMasker
    {
        public string Mask(string eventTypeId, string eventJson) => eventJson.Replace(Sensitive, "***", StringComparison.Ordinal);
        public bool ContainsRedactPlaceholder(string eventTypeId, string eventJson) => false;
        public string StripMaskedMarker(string eventJson) => eventJson;
        public bool TryCollectSensitiveValues(string eventTypeId, string eventJson, out IReadOnlyCollection<string> values)
        {
            values = [Sensitive];
            return true;
        }
    }
}
