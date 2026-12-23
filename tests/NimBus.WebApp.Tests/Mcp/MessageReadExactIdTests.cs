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
            var (result, text) = await CallAsync(host, tool, Endpoint, "EVT-1");

            Assert.IsTrue(result.IsError, tool);
            StringAssert.Contains(text, "[MessageNotFound]", StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [DataRow("nimbus_get_message")]
    [DataRow("nimbus_get_classification")]
    [DataRow("nimbus_get_failure_evidence")]
    public async Task The_same_audit_rows_are_written_as_for_a_message_without_such_a_neighbour(string tool)
    {
        var audits = new List<string[]>();
        foreach (var ids in new[] { new[] { Id }, [Id, Longer] })
        {
            await using var host = await StartAsync();
            await SeedAsync(host, ids);

            await CallAsync(host, tool, Endpoint, Id);

            var rows = host.Get<McpTestHost.RecordingAuditLog>().Rows;
            Assert.AreEqual(1, rows.Count(r => r.Type == MessageAuditType.SearchEvents), "The lookup is audited once.");
            audits.Add(rows.Select(r => $"{r.Type} denied={r.Denied} {r.Data}").ToArray());
        }

        CollectionAssert.AreEqual(audits[0], audits[1], $"{string.Join(" | ", audits[0])} <> {string.Join(" | ", audits[1])}");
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

            Assert.AreEqual(Id, found.EventId);
            Assert.AreEqual(EventType, found.MessageContent.EventContent.EventTypeId);
            Assert.IsNull(found.MessageContent.EventContent.EventJson, string.Join(", ", ids));
        }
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

    private static Task<McpTestHost> StartAsync(bool piiReader = false, InMemoryMessageStore? store = null) => McpTestHost.StartLocalDevelopmentAsync(services =>
    {
        store ??= new InMemoryMessageStore();
        McpTestHost.UseStore(services, store);
        services.AddSingleton(new McpTestHost.StubAccess { PiiReader = piiReader });
        services.AddSingleton<IEventJsonMasker>(new NameMasker());
        services.AddScoped<IEventApiController>(sp => new EventImplementation(null!, sp.GetRequiredService<IPlatform>(), null!, null!,
            NullLogger<EventImplementation>.Instance, store, sp.GetRequiredService<IEndpointAuthorizationService>(), null!, null!,
            sp.GetRequiredService<IAuditLogService>(), null!, sp.GetRequiredService<IHttpContextAccessor>(),
            sp.GetRequiredService<PayloadRedaction>(), sp.GetRequiredService<IEventJsonMasker>()));

        var options = new FailureClassificationOptions { Enabled = true, IntelligenceEnabled = true };
        var classifications = InterfaceFake<IFailureClassificationStore>.Create()
            .On(nameof(IFailureClassificationStore.GetLatestAsync), _ => Task.FromResult<FailureClassification?>(null))
            .On(nameof(IFailureClassificationStore.GetLatestOperationAsync), _ => Task.FromResult<ClassificationOperation?>(null))
            .Instance;
        services.AddSingleton(options);
        services.AddScoped<IIntegrationIntelligenceHost, WebAppIntegrationIntelligenceHostAdapter>();
        services.AddScoped(sp => new FailureClassificationReader(sp.GetRequiredService<IIntegrationIntelligenceHost>(), classifications, store));
        services.AddScoped(sp => new FailureClassificationRecorder(options, sp.GetRequiredService<IIntegrationIntelligenceHost>(), classifications,
            new FailureEvidenceBuilder(store, new NameMasker(), null, new IntelligenceDataRedactor(options), options), store));
    });

    /// <summary>Stores one failed message per id. The store stamps each write, so the last id is the newest.</summary>
    private static async Task SeedAsync(McpTestHost host, IReadOnlyList<string> eventIds, string endpointId = Endpoint)
    {
        var store = host.Get<InMemoryMessageStore>();
        await store.SetEndpointMetadata(new EndpointMetadata { EndpointId = endpointId });
        DateTime? previous = null;
        foreach (var eventId in eventIds)
        {
            var content = new MessageContent
            {
                EventContent = new EventContent { EventTypeId = EventType, EventJson = $"{{\"name\":\"{Sensitive}\"}}" },
                ErrorContent = new ErrorContent { ErrorType = "TestException", ErrorText = $"Failure of {eventId}" },
            };
            await store.StoreMessage(new MessageEntity
            {
                EventId = eventId, MessageId = $"err-{eventId}", EndpointId = endpointId, SessionId = $"session-{eventId}",
                MessageType = MessageType.ErrorResponse, EnqueuedTimeUtc = DateTime.UtcNow, EventTypeId = EventType,
                From = endpointId, To = "Resolver", MessageContent = content,
            });
            await store.UploadFailedMessage(eventId, $"session-{eventId}", endpointId, new UnresolvedEvent
            {
                EventId = eventId, SessionId = $"session-{eventId}", EndpointId = endpointId, LastMessageId = $"err-{eventId}",
                MessageType = MessageType.ErrorResponse, ResolutionStatus = ResolutionStatus.Failed, EventTypeId = EventType,
                EnqueuedTimeUtc = DateTime.UtcNow, DeadLetterReason = $"{Sensitive} has no address", MessageContent = content,
            });
            var updatedAt = (await store.GetEvent(endpointId, eventId))!.UpdatedAt;
            Assert.IsTrue(previous is null || updatedAt > previous, "Each message must be newer than the one before it.");
            previous = updatedAt;
        }
    }

    private sealed class IgnoresCasingStore : InMemoryMessageStore
    {
        public override Task<UnresolvedEvent?> GetEvent(string endpointId, string eventId)
            => base.GetEvent(endpointId, eventId.ToLowerInvariant());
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
