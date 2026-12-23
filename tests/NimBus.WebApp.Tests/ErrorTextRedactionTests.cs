#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Protocol;
using NimBus.Core.Messages.PII;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.ApplicationInsights;
using NimBus.WebApp.Services.Insights;
using NimBus.WebApp.Tests.Mcp;
using Api = NimBus.WebApp.ManagementApi;
using Msg = NimBus.Core.Messages;

namespace NimBus.WebApp.Tests;

/// <summary>
/// A [Sensitive] value an adapter quotes in an exception message, a stack trace or a log line is
/// scrubbed for a Reader and intact for a PiiReader, on every surface that returns such text.
/// </summary>
[TestClass]
public class ErrorTextRedactionTests
{
    // Not a number or a quoted identifier: the error-pattern normalizer must not hide it by itself.
    private const string Secret = "Jane Roe";
    private const string Endpoint = "CrmEndpoint";
    private const string FailedId = "evt-failed";
    private const string DeadId = "evt-dead";
    private const string UnsupportedId = "evt-unsupported";
    private const string PendingId = "evt-pending";
    private const string Session = "s1";
    private const string ErrorText = $"Patient {Secret} has no address";
    private const string StackTrace = $"   at Crm.Handler.Save(Patient {Secret}) in C:\\src\\Handler.cs:line 42";
    private const string PayloadJson = $"{{\"Name\":\"{Secret}\",\"PatientId\":\"P-1\"}}";

    public class PatientRegistered : NimBus.Core.Events.Event
    {
        [Sensitive]
        public string Name { get; set; } = string.Empty;

        public string PatientId { get; set; } = string.Empty;

        public Newtonsoft.Json.Linq.JObject? Extra { get; set; }

        public Dictionary<string, Relative>? Relatives { get; set; }
    }

    public class Relative
    {
        [Sensitive]
        public string Name { get; set; } = string.Empty;

        public string City { get; set; } = string.Empty;
    }

    public class StockChanged : NimBus.Core.Events.Event
    {
        public string Sku { get; set; } = string.Empty;
    }

    public class PatientMoved : NimBus.Core.Events.Event
    {
        public Contact Contact { get; set; }
    }

    public struct Contact
    {
        [Sensitive, Newtonsoft.Json.JsonIgnore]
        public string Name { get; set; }
    }

    public class PatientImported : NimBus.Core.Events.Event
    {
        [Newtonsoft.Json.JsonIgnore]
        public ImportDetails? Details { get; set; }
    }

    /// <summary>Two members share a JSON name, so the contract can't be resolved.</summary>
    public class ImportDetails
    {
        [Newtonsoft.Json.JsonProperty("label")]
        public string First { get; set; } = string.Empty;

        [Newtonsoft.Json.JsonProperty("label")]
        public string Second { get; set; } = string.Empty;
    }

    private sealed class ImportEndpoint : NimBus.Core.Endpoints.Endpoint
    {
        public ImportEndpoint() { Consumes<PatientImported>(); Consumes<PayloadSearchPolicyMaskedShapeTests.ExpandingGenericProperty>(); }
    }

    private sealed class ImportPlatform : NimBus.Core.Platform
    {
        public ImportPlatform() { AddEndpoint(new ImportEndpoint()); }
    }

    [TestMethod]
    [DataRow(nameof(PatientImported))]
    [DataRow(nameof(PayloadSearchPolicyMaskedShapeTests.ExpandingGenericProperty))]
    public async Task A_contract_that_cannot_be_classified_has_its_text_checked_against_the_stored_payload(string eventTypeId)
    {
        var platform = new ImportPlatform();
        var scrubber = new ErrorTextScrubber(new EventJsonMasker(platform), platform);
        var unresolved = new ErrorTextSubject("ImportEndpoint", "evt-none", eventTypeId);

        var values = await scrubber.ReadSensitiveValuesAsync(new InMemoryMessageStore(), [unresolved]);

        Assert.IsNull(values[unresolved], "Not taken for a type without sensitive members: no stored payload, so not checked.");
        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, scrubber.ScrubText(ErrorText, values[unresolved]));
    }

    private sealed class CrmEndpoint : NimBus.Core.Endpoints.Endpoint
    {
        public CrmEndpoint() { Consumes<PatientRegistered>(); Consumes<StockChanged>(); Consumes<PatientMoved>(); }
    }

    private sealed class CrmPlatform : NimBus.Core.Platform
    {
        public CrmPlatform() { AddEndpoint(new CrmEndpoint()); }
    }

    /// <summary>Every REST and Insights read that returns error, stack-trace or log text.</summary>
    private static readonly Dictionary<string, Func<Harness, Task<object?>>> Surfaces = new()
    {
        ["message"] = async h => (await h.Events.GetEventIdsAsync(FailedId, "evt-failed-error")).Value,
        ["unresolved failed event"] = async h => (await h.Events.GetUnresolvedFailedEventIdAsync(Endpoint, FailedId, Session)).Value,
        ["event"] = async h => (await h.Events.GetEventIdAsync(FailedId, Endpoint)).Value,
        ["dead-lettered event"] = async h => (await h.Events.GetEventDeadletterEndpointIdEventIdAsync(Endpoint, DeadId, Session)).Value,
        ["unsupported event"] = async h => (await h.Events.GetEventUnsupportedEndpointIdEventIdAsync(Endpoint, UnsupportedId, Session)).Value,
        ["pending events"] = async h => (await h.Events.GetEventPendingIdAsync(Endpoint)).Value,
        ["event details"] = async h => (await h.Events.GetEventDetailsIdAsync(FailedId, Endpoint)).Value,
        ["dead-letter details"] = async h => (await h.Events.GetEventDetailsIdAsync(DeadId, Endpoint)).Value,
        ["event history"] = async h => (await h.Events.GetEventDetailsHistoryIdAsync(FailedId, Endpoint)).Value,
        ["event logs"] = async h => (await h.Events.GetEventDetailsLogsIdAsync(FailedId, Endpoint)).Value,
        ["event search"] = async h => (await h.Events.PostApiEventEndpointIdGetByFilterAsync(
            new Api.SearchRequest { EventFilter = new Api.EventFilter(), MaxSearchItemsCount = 50 }, Endpoint)).Value,
        ["message search"] = async h => (await new MessageImplementation(h.Store, h.Authorization, h.Redaction)
            .PostMessagesSearchAsync(new Api.MessageSearchRequest())).Value,
        ["failed search"] = async h => (await h.Failed.PostFailedSearchAsync(new Api.FailedSearchRequest { Filter = new Api.FailedSearchFilter() })).Value,
        ["error groups"] = async h => (await h.Failed.PostFailedErrorGroupsAsync(new Api.FailedErrorGroupsRequest { Filter = new Api.FailedSearchFilter() })).Value,
        ["endpoint status"] = async h => ((OkObjectResult)(await h.Endpoints.GetApiEndpointstatusStatusEndpointNameAsync(Endpoint)).Result!).Value,
        ["endpoint status page"] = async h => ((OkObjectResult)(await h.Endpoints.PostEndpointStatusIdTokenAsync(
            new Api.ContinuationToken { Token = "" }, Endpoint)).Result!).Value,
        ["insights overview"] = async h => (await h.Insights.GetOverviewAsync(h.Overview)).Overview,
        ["insights causes"] = async h => (await h.InsightsWithCauses.GetOverviewAsync(h.Overview with { Enrich = true })).Overview!.CauseGroups,
        ["insights patterns"] = async h => (await h.InsightsWithCauses.GetPatternsAsync(h.Page(Api.InsightsPerspective.Cause, FailedInsightsService.NotAnalyzed))).Page,
        ["insights occurrences"] = async h => (await h.InsightsWithCauses.GetOccurrencesAsync(h.Page(Api.InsightsPerspective.Cause, FailedInsightsService.NotAnalyzed))).Page,
        ["insights worklist"] = async h => await h.Insights.GetOccurrencesForEndpointsAsync(Api.Period._1d, [Endpoint]),
    };

    public static IEnumerable<object[]> EverySurface => Surfaces.Keys.Select(name => new object[] { name });

    [TestMethod]
    [DynamicData(nameof(EverySurface))]
    public async Task A_reader_gets_the_text_without_the_sensitive_value(string surface)
    {
        var json = await ReadAsync(surface, pii: false);

        Assert.IsFalse(json.Contains(Secret, StringComparison.Ordinal), json);
        StringAssert.Contains(json, "***", StringComparison.Ordinal);
        Assert.IsFalse(json.Contains(AnyMarker, StringComparison.Ordinal), "The rest of the text must stay readable: " + json);
    }

    [TestMethod]
    [DynamicData(nameof(EverySurface))]
    public async Task A_pii_reader_gets_the_text_as_stored(string surface)
    {
        var json = await ReadAsync(surface, pii: true);

        StringAssert.Contains(json, Secret, StringComparison.Ordinal);
        Assert.IsFalse(json.Contains("***", StringComparison.Ordinal), json);
    }

    [TestMethod]
    [DynamicData(nameof(EverySurface))]
    public async Task A_reader_gets_an_answer_whatever_names_a_free_form_member_holds(string surface)
    {
        var json = await ReadAsync(surface, pii: false, $"{{\"Name\":\"{Secret}\",\"Extra\":{{\"item\":1}}}}");

        Assert.IsFalse(json.Contains(Secret, StringComparison.Ordinal), json);
    }

    [TestMethod]
    [DynamicData(nameof(EverySurface))]
    public async Task A_reader_gets_an_answer_for_a_payload_that_cannot_be_read(string surface)
    {
        var json = await ReadAsync(surface, pii: false, $"{{\"Name\":\"{Secret}\",\"PatientId\":\"/Date(253402300800000)/\"}}");

        Assert.IsFalse(json.Contains(Secret, StringComparison.Ordinal), json);
    }

    [TestMethod]
    [DynamicData(nameof(EverySurface))]
    public async Task A_sensitive_value_in_a_dictionary_is_masked_for_a_reader_and_intact_for_a_pii_reader(string surface)
    {
        const string payload = $"{{\"PatientId\":\"P-1\",\"Relatives\":{{\"mother\":{{\"Name\":\"{Secret}\",\"City\":\"Aarhus\"}}}}}}";

        var masked = await ReadAsync(surface, pii: false, payload);
        var raw = await ReadAsync(surface, pii: true, payload);

        Assert.IsFalse(masked.Contains(Secret, StringComparison.Ordinal), masked);
        StringAssert.Contains(masked, "***", StringComparison.Ordinal);
        Assert.IsFalse(masked.Contains(AnyMarker, StringComparison.Ordinal), masked);
        StringAssert.Contains(raw, Secret, StringComparison.Ordinal);
        Assert.AreEqual(raw.Contains("Aarhus", StringComparison.Ordinal), masked.Contains("Aarhus", StringComparison.Ordinal), "The city beside the name stays readable.");
    }

    private const string AnyMarker = "[REDACTED:";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Message_detail_scrubs_the_exception_message_and_each_stack_frame(bool pii)
    {
        var h = await Harness.CreateAsync(pii);

        var error = (await h.Events.GetEventDetailsIdAsync(FailedId, Endpoint)).Value!.FailedMessage.ErrorContent;

        Assert.AreEqual(pii ? ErrorText : "Patient *** has no address", error.ErrorText);
        Assert.AreEqual(pii ? StackTrace : "   at Crm.Handler.Save(Patient ***) in Handler.cs:line 42", error.ExceptionStackTrace);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Log_lines_are_scrubbed_even_when_the_log_row_carries_no_payload(bool pii)
    {
        var h = await Harness.CreateAsync(pii);

        var log = (await h.Events.GetEventDetailsLogsIdAsync(FailedId, Endpoint)).Value!.Single();

        Assert.IsNull(log.Payload);
        Assert.AreEqual(pii ? $"Saving {Secret}" : "Saving ***", log.Text);
    }

    [TestMethod]
    [DataRow("nimbus_get_message", false)]
    [DataRow("nimbus_get_message", true)]
    [DataRow("nimbus_get_message_history", false)]
    [DataRow("nimbus_get_message_history", true)]
    [DataRow("nimbus_find_messages", false)]
    [DataRow("nimbus_find_messages", true)]
    [DataRow("nimbus_search_messages", false)]
    [DataRow("nimbus_search_messages", true)]
    [DataRow("nimbus_find_reports", false)]
    [DataRow("nimbus_find_reports", true)]
    [DataRow("nimbus_get_metrics", false)]
    [DataRow("nimbus_get_metrics", true)]
    [DataRow("nimbus_get_worklist", false)]
    [DataRow("nimbus_get_worklist", true)]
    public async Task Mcp_tools_scrub_error_and_log_text_for_a_reader_only(string tool, bool pii)
    {
        var h = await Harness.CreateAsync(pii);
        await h.Store.SetEventReport(Endpoint, FailedId, true, "agent", "DQ-1");
        var endpoints = InterfaceFake<Api.IEndpointApiController>.Create();
        endpoints.On(nameof(Api.IEndpointApiController.GetEndpointStatusCountAllAsync), _ => Task.FromResult<ActionResult<IEnumerable<Api.EndpointStatusCount>>>(
            new OkObjectResult(new List<Api.EndpointStatusCount>())));
        endpoints.On(nameof(Api.IEndpointApiController.GetEndpointSessionIdAsync), args => Task.FromResult<ActionResult<Api.SessionStatus>>(
            new OkObjectResult(new Api.SessionStatus { SessionId = (string)args[1]!, PendingEvents = [], DeferredEvents = [] })));
        var monitor = InterfaceFake<Api.IMonitorApiController>.Create();
        monitor.On(nameof(Api.IMonitorApiController.GetMonitorAcknowledgementsAsync),
            _ => Task.FromResult<ActionResult<IEnumerable<Api.MonitorAcknowledgement>>>(new OkObjectResult(new List<Api.MonitorAcknowledgement>())));
        await using var host = await McpTestHost.StartLocalDevelopmentAsync(services =>
        {
            services.AddSingleton(endpoints.Instance);
            services.AddSingleton(monitor.Instance);
            services.AddSingleton(new McpTestHost.StubAccess { SiteReader = true, PiiReader = pii });
            services.AddSingleton<InMemoryMessageStore>(h.Store);
            services.AddSingleton<IMessageTrackingStore>(h.Store);
            services.AddSingleton<IEndpointMetadataStore>(h.Store);
            services.AddSingleton<IOperatorOperationStore>(h.Store);
            services.AddSingleton<IEventJsonMasker>(h.Masker);
            services.AddSingleton(h.Redaction);
            services.AddSingleton<Api.IEventApiController>(h.Events);
            services.AddSingleton<Api.IMessageApiController>(new MessageImplementation(h.Store, h.Authorization, h.Redaction));
            services.AddSingleton<IFailedInsightsQuery>(h.Insights);
        });
        await using var client = await host.CreateClientAsync();
        var arguments = tool switch
        {
            "nimbus_get_message" or "nimbus_get_message_history" => new Dictionary<string, object?> { ["endpointId"] = Endpoint, ["eventId"] = FailedId },
            "nimbus_find_messages" => new Dictionary<string, object?> { ["endpointId"] = Endpoint, ["status"] = new[] { "DeadLettered" } },
            "nimbus_find_reports" => new Dictionary<string, object?> { ["endpointId"] = Endpoint },
            "nimbus_get_metrics" => new Dictionary<string, object?> { ["view"] = "failures" },
            _ => [],
        };

        var result = await client.CallToolAsync(tool, arguments);

        var json = System.Text.Json.JsonSerializer.Serialize(result.StructuredContent);
        Assert.IsFalse(result.IsError == true, string.Join('\n', result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
        Assert.AreEqual(pii, json.Contains(Secret, StringComparison.Ordinal), json);
        Assert.AreEqual(!pii, json.Contains("***", StringComparison.Ordinal), json);
    }

    [TestMethod]
    public async Task Each_failure_is_scrubbed_with_its_own_values_even_when_the_text_is_the_same()
    {
        var h = await Harness.CreateAsync(pii: false);
        const string text = "Duplicate of Ann Lee";
        await h.SeedAsync("evt-a", false, h.Store.UploadFailedMessage, payload: "{\"Name\":\"Bo Berg\"}", error: text);
        await h.SeedAsync("evt-b", false, h.Store.UploadFailedMessage, payload: "{\"Name\":\"Ann Lee\"}", error: text);

        var groups = (await h.Failed.PostFailedErrorGroupsAsync(new Api.FailedErrorGroupsRequest { Filter = new Api.FailedSearchFilter() })).Value!;

        var texts = groups.Groups.SelectMany(g => g.SubGroups).SelectMany(g => g.Events).ToDictionary(e => e.EventId, e => e.ErrorText);
        Assert.AreEqual("Duplicate of ***", texts["evt-b"]);
        Assert.AreEqual(text, texts["evt-a"], "The value is not marked in this event's payload.");
    }

    [TestMethod]
    public async Task An_error_of_an_earlier_attempt_is_scrubbed_after_a_resubmission_with_another_payload()
    {
        var h = await Harness.CreateAsync(pii: false);
        await h.Store.StoreMessage(Harness.Message(FailedId, "resubmit", Msg.MessageType.ResubmissionRequest, DateTime.UtcNow, null, payload: "{\"Name\":\"Bo Berg\"}"));

        var result = (await h.Events.GetEventIdAsync(FailedId, Endpoint)).Value!;

        Assert.AreEqual("Patient *** has no address", result.MessageContent.ErrorContent.ErrorText);
    }

    [TestMethod]
    public async Task Text_is_withheld_when_only_another_endpoints_message_has_a_payload()
    {
        var h = await Harness.CreateAsync(pii: false);
        await h.SeedAsync("evt-shared", false, h.Store.UploadFailedMessage, payload: null);
        var other = Harness.Message("evt-shared", "other", Msg.MessageType.EventRequest, DateTime.UtcNow, null, payload: "{\"Name\":\"Bo Berg\"}");
        other.EndpointId = "ErpEndpoint";
        await h.Store.StoreMessage(other);

        var result = (await h.Events.GetEventIdAsync("evt-shared", Endpoint)).Value!;

        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, result.MessageContent.ErrorContent.ErrorText);
        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, result.MessageContent.ErrorContent.ExceptionStackTrace);
    }

    [TestMethod]
    public async Task The_payload_a_pending_handoff_parked_is_a_source_of_values()
    {
        var h = await Harness.CreateAsync(pii: false);
        await h.SeedAsync("evt-parked", false, h.Store.UploadFailedMessage, payload: null);
        var start = DateTime.UtcNow.AddMinutes(-5);
        await h.Store.StoreMessage(Harness.Message("evt-parked", "parked", Msg.MessageType.PendingHandoffResponse, start, null));
        await h.Store.StoreMessage(Harness.Message("evt-parked", "result", Msg.MessageType.ResolutionResponse, start.AddMinutes(1), null, payload: "record-42"));

        var result = (await h.Events.GetEventIdAsync("evt-parked", Endpoint)).Value!;

        Assert.AreEqual("Patient *** has no address", result.MessageContent.ErrorContent.ErrorText);
    }

    [TestMethod]
    public async Task A_failed_message_read_withholds_the_text_and_keeps_the_page()
    {
        var h = await Harness.CreateAsync(pii: false);
        h.Store.FailHistory = true;

        var events = (await h.Failed.PostFailedSearchAsync(new Api.FailedSearchRequest { Filter = new Api.FailedSearchFilter() })).Value!.Events;

        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, events.Single(e => e.EventId == FailedId).MessageContent.ErrorContent.ErrorText);
    }

    [TestMethod]
    public async Task A_failed_message_read_withholds_the_text_of_the_error_groups()
    {
        var h = await Harness.CreateAsync(pii: false);
        h.Store.FailHistory = true;

        var result = (await h.Failed.PostFailedErrorGroupsAsync(new Api.FailedErrorGroupsRequest { Filter = new Api.FailedSearchFilter() })).Value!;

        var json = Newtonsoft.Json.JsonConvert.SerializeObject(result);
        Assert.IsFalse(json.Contains(Secret, StringComparison.Ordinal), json);
        var patterns = result.Groups.SelectMany(g => g.SubGroups).ToList();
        var events = patterns.SelectMany(p => p.Events).ToList();
        CollectionAssert.AreEquivalent(new[] { FailedId, DeadId, UnsupportedId }, events.Select(e => e.EventId).ToArray());
        foreach (var text in result.Groups.Select(g => g.ExampleErrorText).Concat(patterns.Select(p => p.ExampleErrorText)).Concat(events.Select(e => e.ErrorText)))
            Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, text);
    }

    [TestMethod]
    public async Task A_type_without_sensitive_members_needs_no_read_and_keeps_its_text()
    {
        var h = await Harness.CreateAsync(pii: false);
        h.Store.HistoryReads = 0;
        var e = new Api.Event { EndpointId = Endpoint, EventId = "evt-1", EventTypeId = nameof(StockChanged), Reason = "Out of stock; Password=hunter2" };

        await new PayloadRedaction(h.Masker, new CrmPlatform()).RedactAsync([e], h.Store);

        Assert.AreEqual("Out of stock; Password=[redacted]", e.Reason);
        Assert.AreEqual(0, h.Store.HistoryReads);
    }

    [TestMethod]
    public async Task Reads_stop_at_the_limit_and_later_text_is_withheld()
    {
        var h = await Harness.CreateAsync(pii: false);
        h.Store.HistoryReads = 0;
        await h.Store.StoreMessage(Harness.Message("evt-0", "request", Msg.MessageType.EventRequest, DateTime.UtcNow, null));
        var texts = Enumerable.Range(0, ErrorTextScrubber.MaxEventReads + 1)
            .Select(i => (new ErrorTextSubject(Endpoint, $"evt-{i}", nameof(PatientRegistered)), (string?)ErrorText)).ToList();

        var scrubbed = await h.Redaction.ScrubErrorTextsAsync(texts, h.Store);

        Assert.AreEqual(ErrorTextScrubber.MaxEventReads, h.Store.HistoryReads);
        Assert.AreEqual("Patient *** has no address", scrubbed[0]);
        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, scrubbed[^1]);
    }

    [TestMethod]
    [DataRow("overview", false)]
    [DataRow("overview", true)]
    [DataRow("worklist", false)]
    [DataRow("occurrence page", false)]
    public async Task A_cancelled_insights_request_reads_no_later_batch(string surface, bool firstReadHangs)
    {
        const int batch = 8;
        var h = await Harness.CreateAsync(pii: false);
        var start = DateTime.UtcNow.AddMinutes(-20);
        for (var i = 0; i < 2 * batch; i++)
            await h.Store.StoreMessage(Harness.Message($"evt-{i}", "error", Msg.MessageType.ErrorResponse, start.AddSeconds(i), new Msg.ErrorContent { ErrorText = $"Rejected by {(char)('A' + i)}" }));
        Task Read(CancellationToken token) => surface switch
        {
            "overview" => h.Insights.GetOverviewAsync(h.Overview, token),
            "worklist" => h.Insights.GetOccurrencesForEndpointsAsync(Api.Period._1d, [Endpoint], token),
            _ => h.InsightsWithCauses.GetOccurrencesAsync(h.Page(Api.InsightsPerspective.Cause, FailedInsightsService.NotAnalyzed), token),
        };
        h.Store.HistoryReads = 0;
        await Read(CancellationToken.None);
        // The page reads its own ten events after those of the patterns.
        var before = surface == "occurrence page" ? h.Store.HistoryReads - 10 : 0;
        Assert.IsTrue(h.Store.HistoryReads > before + batch, "One batch would not show it.");
        h.Store.HistoryReads = 0;
        using var cancellation = new CancellationTokenSource();
        h.Store.OnHistoryRead = () =>
        {
            if (h.Store.HistoryReads != before + 1) return Task.CompletedTask;
            cancellation.Cancel();
            return firstReadHangs ? new TaskCompletionSource().Task : Task.CompletedTask;
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() => Read(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.AreEqual(before + batch, h.Store.HistoryReads);
    }

    [TestMethod]
    [DataRow("9007199254740992", "Order 9007199254740993 failed", "Order 9007199254740993 failed", DisplayName = "another whole number that rounds to the same double")]
    [DataRow("9007199254740992", "Order 9007199254740992 failed", "Order *** failed", DisplayName = "the same whole number")]
    [DataRow("9007199254740993", "Order 9.007199254740992E+15 failed", "Order *** failed", DisplayName = "the whole number written as a double")]
    [DataRow("1.2345678901234567E+19", "Order 12345678901234567890 failed", "Order *** failed", DisplayName = "a whole number the payload held as a double")]
    [DataRow("0.12345678901234568", "Rate 0.1234567890123456789 failed", "Rate *** failed", DisplayName = "a fraction with more digits than a double keeps")]
    public void Only_an_equal_number_is_replaced(string value, string text, string expected)
        => Assert.AreEqual(expected, new ErrorTextScrubber(NullEventJsonMasker.Instance, null).ScrubText(text, [value]));

    [TestMethod]
    [DataRow("{\"detail\":\"Jane\\u0020Roe\"}", "{\"detail\":\"***\"}", DisplayName = "escaped in a JSON body")]
    [DataRow("Rejected {\"n\":\"Zo\\u00EB \\u0022Z\\u0022 Ek\"}", "Rejected {\"n\":\"***\"}", DisplayName = "escaped by System.Text.Json inside text")]
    [DataRow("Rejected {\"n\":\"Zo\u00EB \\\"Z\\\" Ek\"}", "Rejected {\"n\":\"***\"}", DisplayName = "escaped by Newtonsoft.Json inside text")]
    [DataRow("{\"id\":1234,\"name\":\"Jane\\u0020Roe\",\"apiKey\":\"k-1\"}", "[REDACTED:unverified-text]", DisplayName = "a JSON body left unreadable by a replaced number")]
    [DataRow("SaveException: {\"name\":\"Jane\\u0020Roe\"}\n   at Crm.Save()", "SaveException: {\"name\":\"***\"}\n   at Crm.Save()", DisplayName = "a JSON body before stack frames")]
    [DataRow("SaveException: {\"account\":\"ACME\\u005Cjroe\",\"pin\":1234}", "SaveException: {\"account\":\"***\",\"pin\":***}", DisplayName = "an escaped backslash beside a number")]
    [DataRow("Invalid balance 0.00001234, 1.234E-05BTC or USD12.50 at step 3", "Invalid balance ***, ***BTC or USD*** at step 3", DisplayName = "every spelling of a number")]
    [DataRow("Sending {\"EventJson\":\"{\\\"account\\\":\\\"ACME\\\\\\\\jroe\\\"}\"}", "Sending {\"EventJson\":\"{\\\"account\\\":\\\"***\\\"}\"}", DisplayName = "a payload inside a message envelope")]
    [DataRow("Invalid address: {\"street\": \"Vej 1\"}", "Invalid address: ***", DisplayName = "a value that is JSON itself")]
    [DataRow("[null,{\"apiKey\":\"k-1\",\"name\":\"Jane\\u0020Roe\"}]", "[null,{\"apiKey\":\"[redacted]\",\"name\":\"***\"}]", DisplayName = "an array that starts with a value")]
    [DataRow("Permanent failure: SaveException: {\"apiKey\":\"k-1\"}", "Permanent failure: SaveException: {\"apiKey\":\"[redacted]\"}", DisplayName = "a JSON body after the exception's name")]
    [DataRow("SaveException: {\"id\":1234,\"apiKey\":\"k-1\"}", "[REDACTED:unverified-text]", DisplayName = "a prefixed body left unreadable by a replaced number")]
    [DataRow("SaveException: {\"apiKey\":\"k-1\"}\n   at Crm.Save()", "SaveException: {\"apiKey\":\"[redacted]\"}\n   at Crm.Save()", DisplayName = "a credential in a body before stack frames")]
    [DataRow("SaveException: {\"id\":1234,\"apiKey\":\"k-1\"}\n   at Crm.Save()", "[REDACTED:unverified-text]", DisplayName = "an unreadable body before stack frames")]
    [DataRow("Failed [attempt 2]: {\"apiKey\":\"k-1\"}", "Failed [attempt 2]: {\"apiKey\":\"[redacted]\"}", DisplayName = "a bracket that is not JSON before the body")]
    [DataRow("Sent {\"id\":1}, got {\"apiKey\":\"k-1\"} back", "Sent {\"id\":1}, got {\"apiKey\":\"[redacted]\"} back", DisplayName = "a second body inside text")]
    [DataRow("Sending {\"EventJson\":\"{\\\"apiKey\\\":\\\"k-1\\\"}\"}", "[REDACTED:unverified-text]", DisplayName = "a credential in JSON inside a JSON string")]
    [DataRow("Sending {\"id\":1234,\"EventJson\":\"{\\u0022apiKey\\u0022:\\u0022k-1\\u0022}\"}", "[REDACTED:unverified-text]", DisplayName = "a credential in JSON that System.Text.Json quoted")]
    [DataRow("Cannot open 'C:\\data\\a.json': denied {0}", "Cannot open 'C:\\data\\a.json': denied {0}", DisplayName = "a quoted path before a colon")]
    [DataRow("Invalid format '{0:0}' for count", "Invalid format '{0:0}' for count", DisplayName = "a format string in braces")]
    [DataRow("Invalid scale {\"amount\":1.2300} in response", "Invalid scale {\"amount\":1.2300} in response", DisplayName = "a number with trailing zeros")]
    [DataRow("Missing required header 'Authorization': no header was supplied.", "[REDACTED:unverified-text]", DisplayName = "a sentence after a quoted header name is withheld")]
    [DataRow("Route {id}: missing header 'Authorization': no header was supplied.", "[REDACTED:unverified-text]", DisplayName = "a sentence after a placeholder and a quoted header name is withheld")]
    [DataRow("Rejected {\"message\":\"Missing header 'Authorization': no header was supplied.\"}", "[REDACTED:unverified-text]", DisplayName = "a sentence after a quoted header name in a JSON string is withheld")]
    [DataRow("\"apiKey\": abc def ghi", "[REDACTED:unverified-text]", DisplayName = "three words after a quoted key")]
    [DataRow("'password': correct horse battery staple", "[REDACTED:unverified-text]", DisplayName = "a pass phrase after a quoted key")]
    [DataRow("'Authorization': received bearer token abc123", "[REDACTED:unverified-text]", DisplayName = "a credential after three words")]
    [DataRow("Rejected {\"message\":\"Sent header \\u0027Authorization\\u0027: Bearer abc123\"}", "[REDACTED:unverified-text]", DisplayName = "a credential after a header name in escaped apostrophes")]
    [DataRow("Rejected {\"EventJson\":\"{\\\"message\\\":\\\"Sent header \\\\u0027Authorization\\\\u0027: Bearer abc123\\\"}\"}", "[REDACTED:unverified-text]", DisplayName = "escaped apostrophes in JSON inside a JSON string")]
    [DataRow("Rejected {\"id\":1234,\"message\":\"Sent header \\u0027Authorization\\u0027: Bearer abc123\"}", "[REDACTED:unverified-text]", DisplayName = "escaped apostrophes in an unreadable body")]
    [DataRow("Rejected {\"message\":\"Sent header 'Authorization'\\u003A Bearer abc123\"}", "[REDACTED:unverified-text]", DisplayName = "an escaped colon after a quoted header name")]
    [DataRow("Rejected {\"a\":{\"password\":\"hunter2\"},\"a\":1}", "[REDACTED:unverified-text]", DisplayName = "a credential under a key that is there twice")]
    [DataRow("Invalid scale {\"amount\":1.2300,\"note\":\"[redacted]\"} in response", "Invalid scale {\"amount\":1.2300,\"note\":\"[redacted]\"} in response", DisplayName = "a number with trailing zeros beside a marker")]
    [DataRow("Rejected {\"password\":{\"note\":\"[redacted]\",\"pin\":\"1234\"}}", "Rejected {\"password\":\"[redacted]\"}", DisplayName = "a credential that holds a marker")]
    [DataRow("Sent header 'Authorization': Bearer abc123", "[REDACTED:unverified-text]", DisplayName = "a credential after a quoted header name")]
    [DataRow("SaveException: {\"id\":1234,\"apiKey\":my secret pass phrase}", "[REDACTED:unverified-text]", DisplayName = "words as a value in an unreadable body")]
    [DataRow("Sent {\"a\":{\"note\":\"x } y\"},\"apiKey\":\"k-1\"} back", "Sent {\"a\":{\"note\":\"x } y\"},\"apiKey\":\"[redacted]\"} back", DisplayName = "a closing brace inside a string")]
    [DataRow("Sent {\"a\":[1,{\"b\":2}],\"apiKey\":\"k-1\"} back", "Sent {\"a\":[1,{\"b\":2}],\"apiKey\":\"[redacted]\"} back", DisplayName = "an array with an object")]
    [DataRow("Sent {\"a\":{\"ok\":true,\"apiKey\":17}} back", "Sent {\"a\":{\"ok\":true,\"apiKey\":\"[redacted]\"}} back", DisplayName = "a credential that is not a string")]
    [DataRow("{PatientId} is missing", "{PatientId} is missing", DisplayName = "brace that is not JSON")]
    [DataRow("{\"apiKey\":\"k-1\", cut", "[REDACTED:unverified-text]", DisplayName = "JSON that does not parse")]
    [DataRow("[Save] Jane Roe failed", "[Save] *** failed", DisplayName = "bracket that is not JSON")]
    [DataRow("Jane Roe failed\n   at Crm.Save() in C:\\src\\A.cs:line 3", "*** failed\n   at Crm.Save() in A.cs:line 3", DisplayName = "message with embedded frames")]
    [DataRow(" ", " ", DisplayName = "blank")]
    public void Scrubs_every_spelling_of_a_value(string text, string expected)
        => Assert.AreEqual(expected, new ErrorTextScrubber(NullEventJsonMasker.Instance, null).ScrubText(text, ["1234", "1.234E-05", "12.5", "ACME\\jroe", "{\"street\": \"Vej 1\"}", "Jane Roe", "Zo\u00EB \"Z\" Ek"]));

    [TestMethod]
    [DataRow(true, "Saving ***")]
    [DataRow(false, "[REDACTED:unverified-text]")]
    public async Task A_line_from_another_endpoint_is_scrubbed_with_that_endpoints_payload_too(bool otherHasPayload, string expected)
    {
        var h = await Harness.CreateAsync(pii: false);
        await h.SeedAsync("evt-two", false, h.Store.UploadFailedMessage, payload: "{\"Name\":\"Bo Berg\"}");
        var other = Harness.Message("evt-two", "other", Msg.MessageType.EventRequest, DateTime.UtcNow, null, payload: otherHasPayload ? PayloadJson : null);
        other.EndpointId = "ErpEndpoint";
        await h.Store.StoreMessage(other);
        h.Logs[0].EndpointId = "ErpEndpoint";
        h.Logs[0].From = Endpoint;

        var log = (await h.Events.GetEventDetailsLogsIdAsync("evt-two", Endpoint)).Value!.Single();

        Assert.AreEqual(expected, log.Text);
    }

    [TestMethod]
    public async Task A_cause_groups_example_is_scrubbed_with_an_event_of_that_group()
    {
        var h = await Harness.CreateAsync(pii: false);
        const string text = "Duplicate of Ann Lee";
        await h.SeedAsync("evt-a", false, h.Store.UploadFailedMessage, payload: "{\"Name\":\"Bo Berg\"}", error: text);
        await h.SeedAsync("evt-b", false, h.Store.UploadFailedMessage, payload: "{\"Name\":\"Ann Lee\"}", error: text);
        h.Enrichment.Save(FailedInsightsServiceTests.Result("evt-b-error", "evt-b", Endpoint, "missing_reference_data",
            NimBus.Extensions.IntegrationIntelligence.FailureGuidance.Investigate));

        var overview = (await h.InsightsWithCauses.GetOverviewAsync(h.Overview with { Enrich = true })).Overview!;

        var pattern = overview.CauseGroups.Single(g => g.GroupKey == "missing_reference_data").TopPatterns.Single();
        Assert.AreEqual("Duplicate of ***", pattern.ExampleErrorText);
    }

    [TestMethod]
    public async Task A_worklist_row_shows_the_newest_text_of_its_own_endpoint()
    {
        var h = await Harness.CreateAsync(pii: false);
        var start = DateTime.UtcNow.AddMinutes(-5);
        foreach (var (endpoint, eventId, name, minute) in new[] { ("ErpEndpoint", "evt-old", "Bo Berg", 0), ("ErpEndpoint", "evt-b", "Ann Lee", 1), (Endpoint, "evt-a", "Bo Berg", 2) })
        {
            var failed = Harness.Message(eventId, "error", Msg.MessageType.ErrorResponse, start.AddMinutes(minute),
                new Msg.ErrorContent { ErrorText = "Duplicate of Ann Lee" }, payload: $"{{\"Name\":\"{name}\"}}");
            failed.EndpointId = endpoint;
            await h.Store.StoreMessage(failed);
        }

        var rows = (await h.Insights.GetOccurrencesForEndpointsAsync(Api.Period._1d, [Endpoint, "ErpEndpoint"])).Occurrences;

        Assert.AreEqual("Duplicate of ***", rows.Single(r => r.EventId == "evt-b").ErrorPattern);
    }

    [TestMethod]
    public async Task A_sensitive_member_that_is_no_longer_serialized_still_needs_the_read()
    {
        var h = await Harness.CreateAsync(pii: false);
        var texts = await new PayloadRedaction(h.Masker, new CrmPlatform())
            .ScrubErrorTextsAsync([(new ErrorTextSubject(Endpoint, "evt-none", nameof(PatientMoved)), ErrorText)], h.Store);

        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, texts[0]);
    }

    [TestMethod]
    public async Task The_error_type_a_handoff_client_wrote_is_scrubbed()
    {
        var h = await Harness.CreateAsync(pii: false);
        await h.Store.StoreMessage(Harness.Message(FailedId, "handoff", Msg.MessageType.HandoffFailedRequest, DateTime.UtcNow,
            new Msg.ErrorContent { ErrorType = "Duplicate patient Jane Roe" }, payload: null));

        var history = (await h.Events.GetEventDetailsHistoryIdAsync(FailedId, Endpoint)).Value!;

        Assert.AreEqual("Duplicate patient ***", history.Single(m => m.MessageId == $"{FailedId}-handoff").ErrorContent.ErrorType);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void A_value_is_found_in_a_payload_quoted_by_either_serializer(bool innerNewtonsoft, bool outerNewtonsoft)
    {
        const string note = "Call \"Zo\u00EB\" <tel>\n+45 12\\34\t'home'";
        string Json(object value, bool newtonsoft) => newtonsoft ? Newtonsoft.Json.JsonConvert.SerializeObject(value) : System.Text.Json.JsonSerializer.Serialize(value);
        var envelope = Json(new { EventJson = Json(new { Note = note }, innerNewtonsoft) }, outerNewtonsoft);

        foreach (var text in new[] { envelope, $"Sending {envelope} failed" })
        {
            var scrubbed = new ErrorTextScrubber(NullEventJsonMasker.Instance, null).ScrubText(text, [note])!;

            StringAssert.Contains(scrubbed, "***");
            Assert.IsFalse(scrubbed.Contains("Call", StringComparison.Ordinal) || scrubbed.Contains("home", StringComparison.Ordinal), scrubbed);
        }
    }

    [TestMethod]
    public async Task A_dead_letter_reason_shown_as_a_stack_trace_is_scrubbed_as_text()
    {
        var h = await Harness.CreateAsync(pii: false);
        var response = Harness.Message("evt-json", "error", Msg.MessageType.ErrorResponse, DateTime.UtcNow, null);
        response.DeadLetterReason = "{\"apiKey\":\"k-123\"}";
        await h.Store.StoreMessage(response);

        var details = (await h.Events.GetEventDetailsIdAsync("evt-json", Endpoint)).Value!;

        Assert.AreEqual("{\"apiKey\":\"[redacted]\"}", details.FailedMessage.ErrorContent.ExceptionStackTrace);
    }

    [TestMethod]
    public async Task A_timestamp_value_is_scrubbed_as_the_payload_spells_it()
    {
        const string born = "1990-01-02T00:00:00.000Z";
        var h = await Harness.CreateAsync(pii: false);
        await h.SeedAsync("evt-date", false, h.Store.UploadFailedMessage, payload: $"{{\"Name\":\"{born}\"}}", error: $"Invalid birth date {born}");
        const string east = "1990-01-02T00:00:00+01:00";
        await h.SeedAsync("evt-date-offset", false, h.Store.UploadFailedMessage, payload: $"{{\"Name\":\"{east}\"}}",
            error: $"Sending {System.Text.Json.JsonSerializer.Serialize(new { Name = east })} or {east} failed");
        await h.SeedAsync("evt-date-json", false, h.Store.UploadFailedMessage, payload: $"{{\"Name\":\"{born}\"}}", error: $"{{\"born\":\"{born}\"}}");

        var plain = (await h.Events.GetEventIdAsync("evt-date", Endpoint)).Value!;
        var json = (await h.Events.GetEventIdAsync("evt-date-json", Endpoint)).Value!;

        var offset = (await h.Events.GetEventIdAsync("evt-date-offset", Endpoint)).Value!;
        Assert.AreEqual("Sending {\"Name\":\"***\"} or *** failed", offset.MessageContent.ErrorContent.ErrorText);
        Assert.AreEqual("Invalid birth date ***", plain.MessageContent.ErrorContent.ErrorText);
        Assert.AreEqual("{\"born\":\"***\"}", json.MessageContent.ErrorContent.ErrorText);
    }

    [TestMethod]
    public async Task The_keys_an_administrator_added_are_redacted_too()
    {
        var h = await Harness.CreateAsync(pii: false);
        var options = new NimBus.Extensions.IntegrationIntelligence.FailureClassificationOptions();
        options.Data.AdditionalRedactedKeys = ["TaxId"];
        var redaction = new PayloadRedaction(h.Masker, null, new NimBus.Extensions.IntegrationIntelligence.Evidence.IntelligenceDataRedactor(options));

        var scrubbed = await redaction.ScrubErrorTextsAsync([(new ErrorTextSubject(Endpoint, FailedId, null), "{\"TaxId\":\"123\"}")], h.Store);

        Assert.AreEqual("{\"TaxId\":\"[redacted]\"}", scrubbed[0]);
    }

    [TestMethod]
    [DataRow("SaveException: {\"TaxId\":\"T-1\"}\n   at Crm.Save()", "SaveException: {\"TaxId\":\"[redacted]\"}\n   at Crm.Save()")]
    [DataRow("SaveException: {\"id\":1234,\"TaxId\":\"T-1\"}\n   at Crm.Save()", "[REDACTED:unverified-text]")]
    public void The_keys_an_administrator_added_count_in_a_body_inside_text(string text, string expected)
    {
        var options = new NimBus.Extensions.IntegrationIntelligence.FailureClassificationOptions();
        options.Data.AdditionalRedactedKeys = ["TaxId"];

        var scrubber = new ErrorTextScrubber(NullEventJsonMasker.Instance, null, new NimBus.Extensions.IntegrationIntelligence.Evidence.IntelligenceDataRedactor(options));

        Assert.AreEqual(expected, scrubber.ScrubText(text, ["1234"]));
    }

    [TestMethod]
    public void A_value_with_an_escaped_slash_is_replaced_in_a_body_without_credentials()
        => Assert.AreEqual("Sent {\"path\":\"***\"} back",
            new ErrorTextScrubber(NullEventJsonMasker.Instance, null).ScrubText("Sent {\"path\":\"a\\/b\"} back", ["a/b"]));

    [TestMethod]
    [DataRow("Sending {\"EventJson\":\"{\\\"Member\\\":\\\"MRN\\\\/123456\\\"}\"}", "Sending {\"EventJson\":\"{\\\"Member\\\":\\\"***\\\"}\"}", DisplayName = "slash in JSON inside a JSON string")]
    [DataRow("Sending {\"Body\":\"{\\\"EventJson\\\":\\\"{\\\\\\\"Member\\\\\\\":\\\\\\\"MRN\\\\\\\\/123456\\\\\\\"}\\\"}\"}", "Sending {\"Body\":\"{\\\"EventJson\\\":\\\"{\\\\\\\"Member\\\\\\\":\\\\\\\"***\\\\\\\"}\\\"}\"}", DisplayName = "slash two levels deep")]
    [DataRow("Rejected {\"id\":77,\"Member\":\"MRN\\/123456\"} by the server", "Rejected {\"id\":***,\"Member\":\"***\"} by the server", DisplayName = "slash in a body that cannot be read")]
    [DataRow("Sending {\"EventJson\":\"{\\\"Member\\\":\\\"O\\\\'Brien\\\"}\"}", "Sending {\"EventJson\":\"{\\\"Member\\\":\\\"***\\\"}\"}", DisplayName = "apostrophe in JSON inside a JSON string")]
    [DataRow("Rejected {\"id\":77,\"Member\":\"O\\'Brien\"} by the server", "Rejected {\"id\":***,\"Member\":\"***\"} by the server", DisplayName = "apostrophe in a body that cannot be read")]
    public void A_value_with_an_escaped_slash_or_apostrophe_is_replaced_at_any_depth(string text, string expected)
        => Assert.AreEqual(expected, new ErrorTextScrubber(NullEventJsonMasker.Instance, null).ScrubText(text, ["77", "MRN/123456", "O'Brien"]));

    // Each backslash of a value matches one or more in the text. With one too few in the text, the search tries
    // every way to share them out, which no machine finishes: the limit is reached whatever its speed.
    [TestMethod]
    [DataRow(true, DisplayName = "stack trace")]
    [DataRow(false, DisplayName = "error text")]
    public async Task A_text_whose_search_reaches_the_time_limit_is_withheld_and_logged_without_the_text(bool trace)
    {
        var value = "Roe" + new string('\\', 60);
        var text = $"Saving {value[..^1]} failed";
        var logger = new CapturingLogger<PayloadRedaction>();
        var store = new HistoryStore();
        await store.StoreMessage(Harness.Message(FailedId, "request", Msg.MessageType.EventRequest, DateTime.UtcNow.AddMinutes(-5), null,
            Newtonsoft.Json.JsonConvert.SerializeObject(new { Name = value })));
        var error = trace ? new Api.MessageErrorContent { ExceptionStackTrace = text } : new Api.MessageErrorContent { ErrorText = text };
        var message = new Api.Message { EndpointId = Endpoint, EventId = FailedId, EventTypeId = nameof(PatientRegistered), ErrorContent = error };
        var next = NewMessage();
        var clock = new ReadClock(_ => logger.Entries.Count * 20); // Only writing the warning takes time.

        await new PayloadRedaction(new EventJsonMasker(new CrmPlatform()), logger: logger, clock: clock).RedactAsync([message, next], store);

        Assert.AreEqual(ErrorText, next.ErrorContent.ErrorText, "The time to write the warning is not search time.");
        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, trace ? error.ExceptionStackTrace : error.ErrorText);
        var entry = logger.Entries.Single();
        Assert.AreEqual(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.AreEqual("A piece of error or log text was withheld: a search in it reached the time limit of 1 s.", entry.Message);
        Assert.IsNull(entry.Exception, "The exception holds the text and the pattern.");
    }

    // Shows the given time at each read, so no test waits for the time of a call to be used up.
    private sealed class ReadClock(Func<int, double> secondsAtRead) : TimeProvider
    {
        public int Reads { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => (long)(secondsAtRead(++Reads) * TimeSpan.TicksPerSecond);
        public static ReadClock Stepping() => new(read => read / 10.0);
    }

    private sealed class CountedValues(params string[] values) : IReadOnlyCollection<string>
    {
        public int Reads { get; private set; }
        public int Count => values.Length;
        public IEnumerator<string> GetEnumerator()
        {
            Reads++;
            return values.AsEnumerable().GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [TestMethod]
    public void Once_the_time_of_a_call_is_used_up_its_other_texts_are_withheld_without_a_search()
    {
        var logger = new CapturingLogger<PayloadRedaction>();
        var scrubber = new ErrorTextScrubber(NullEventJsonMasker.Instance, null, null, logger, ReadClock.Stepping());
        var call = scrubber.ForCall();
        var values = new CountedValues(Secret);

        Assert.AreEqual("Patient *** has no address", call.ScrubText(ErrorText, values));
        for (var i = 0; i < 100 && call.ScrubText(ErrorText, values) != ErrorTextScrubber.UnverifiedMarker; i++)
        {
        }

        var reads = values.Reads;
        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, call.ScrubText(ErrorText, values));
        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, call.ScrubStackTrace(StackTrace, values));
        Assert.AreEqual(reads, values.Reads, "A text was searched after the time was used up.");
        var entry = logger.Entries.Single();
        Assert.AreEqual(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.AreEqual("The rest of the error and log text of a call was withheld: the searches in it used up the 10 s for one call.", entry.Message);
        Assert.IsNull(entry.Exception);
        Assert.AreEqual("Patient *** has no address", scrubber.ForCall().ScrubText(ErrorText, values), "The next call has its own time.");
    }

    [TestMethod]
    public void A_text_with_many_values_is_withheld_when_the_time_of_the_call_is_used_up_between_them()
    {
        var logger = new CapturingLogger<PayloadRedaction>();
        var values = Enumerable.Range(0, 200).Select(i => $"Jane Roe {i}x").ToArray();

        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker,
            new ErrorTextScrubber(NullEventJsonMasker.Instance, null, null, logger, ReadClock.Stepping()).ForCall().ScrubText(ErrorText, values));
        Assert.AreEqual("The rest of the error and log text of a call was withheld: the searches in it used up the 10 s for one call.", logger.Entries.Single().Message);
    }

    private static readonly Dictionary<string, (string Text, string[] Values)> ManySearches = new()
    {
        ["timestamps"] = (ErrorText, Enumerable.Range(0, 200).Select(i => $"2026-12-23T07:25:36.{i:d3}Z").ToArray()),
        ["numbers"] = (ErrorText, Enumerable.Range(0, 200).Select(i => $"{i}").ToArray()),
        ["bodies"] = (string.Concat(Enumerable.Repeat("{} ", 200)), []),
        ["keys"] = (string.Concat(Enumerable.Range(0, 200).Select(i => $"'k{i}': 1 ")), []),
        ["timestamps in the text"] = (string.Concat(Enumerable.Repeat("2026-12-23T07:25:36Z ", 200)), ["2026-12-24T07:25:36Z"]),
    };

    public static IEnumerable<object[]> EveryManySearches => ManySearches.Keys.Select(name => new object[] { name });

    [TestMethod]
    [DynamicData(nameof(EveryManySearches))]
    public void A_text_stops_when_the_time_of_the_call_is_used_up_whatever_it_is_searched_for(string many)
    {
        var (text, values) = ManySearches[many];
        var clock = ReadClock.Stepping();

        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, new ErrorTextScrubber(NullEventJsonMasker.Instance, null, null, null, clock).ForCall().ScrubText(text, values));
        Assert.IsTrue(clock.Reads <= 102, $"Ten seconds are 100 reads after the first; it was read {clock.Reads} times.");
    }

    // The last read is the one after all searches: used up there, the text is verified; at any read before, it is not.
    [TestMethod]
    public void The_text_that_uses_up_the_time_is_returned_only_when_all_its_searches_were_done()
    {
        const string text = "Patient Jane Roe sent {\"a\":1} with 'key': 2";
        string? ScrubFirst(ReadClock clock, out string? second)
        {
            var call = new ErrorTextScrubber(NullEventJsonMasker.Instance, null, null, null, clock).ForCall();
            var first = call.ScrubText(text, [Secret, "12"]);
            second = call.ScrubText(text, [Secret, "12"]);
            return first;
        }

        var whole = new ReadClock(_ => 0);
        var expected = new ErrorTextScrubber(NullEventJsonMasker.Instance, null, null, null, whole).ScrubText(text, [Secret, "12"]);
        Assert.AreEqual("Patient *** sent {\"a\":1} with 'key': 2", expected);

        for (var usedUpAt = 2; usedUpAt <= whole.Reads; usedUpAt++)
        {
            var first = ScrubFirst(new ReadClock(read => read >= usedUpAt ? 20 : 0), out var second);

            Assert.AreEqual(usedUpAt == whole.Reads ? expected : ErrorTextScrubber.UnverifiedMarker, first, $"used up at read {usedUpAt} of {whole.Reads}");
            Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, second);
        }
    }

    // Each entry point returns the scrubbed texts of 100 rows about one event.
    private static readonly Dictionary<string, Func<PayloadRedaction, HistoryStore, Task<IEnumerable<string?>>>> EntryPoints = new()
    {
        ["events"] = async (redaction, store) =>
        {
            var events = Rows(() => new Api.Event { EndpointId = Endpoint, EventId = FailedId, EventTypeId = nameof(PatientRegistered), Reason = ErrorText });
            await redaction.RedactAsync(events, store);
            return events.Select(e => e.Reason);
        },
        ["messages"] = async (redaction, store) =>
        {
            var messages = Rows(NewMessage);
            await redaction.RedactAsync(messages, store);
            return messages.Select(m => m.ErrorContent.ErrorText);
        },
        ["messages of a read history"] = async (redaction, store) =>
        {
            var messages = Rows(NewMessage);
            redaction.Redact(messages, (await store.GetEventHistory(FailedId)).ToList());
            return messages.Select(m => m.ErrorContent.ErrorText);
        },
        ["hand-off reasons of events"] = async (redaction, store) =>
        {
            var events = Rows(NewHandedOffEvent);
            await redaction.RedactAsync(events, store);
            return events.Select(e => e.HandoffReason);
        },
        ["hand-off reasons of messages"] = async (redaction, store) =>
        {
            var messages = Rows(NewHandedOffMessage);
            await redaction.RedactAsync(messages, store);
            return messages.Select(m => m.HandoffReason);
        },
        ["hand-off reasons of a read history"] = async (redaction, store) =>
        {
            var messages = Rows(NewHandedOffMessage);
            redaction.Redact(messages, (await store.GetEventHistory(FailedId)).ToList());
            return messages.Select(m => m.HandoffReason);
        },
        ["log lines"] = async (redaction, store) =>
        {
            var lines = Rows(() => new Api.EventLogEntry { Text = ErrorText });
            await redaction.RedactAsync(lines.Select(line => (line, (string?)Endpoint)).ToList(), Endpoint, FailedId, store);
            return lines.Select(line => line.Text);
        },
        ["error texts"] = async (redaction, store) =>
            await redaction.ScrubErrorTextsAsync(Rows(() => (new ErrorTextSubject(Endpoint, FailedId, nameof(PatientRegistered)), (string?)ErrorText)), store),
    };

    public static IEnumerable<object[]> EveryEntryPoint => EntryPoints.Keys.Select(name => new object[] { name });

    private static List<T> Rows<T>(Func<T> row) => Enumerable.Range(0, 100).Select(_ => row()).ToList();

    private static Api.Message NewMessage() => new()
    {
        EndpointId = Endpoint, EventId = FailedId, EventTypeId = nameof(PatientRegistered), ErrorContent = new Api.MessageErrorContent { ErrorText = ErrorText },
    };

    [TestMethod]
    [DynamicData(nameof(EveryEntryPoint))]
    public async Task The_texts_of_one_call_share_its_time_and_the_next_call_has_its_own(string entryPoint)
    {
        var store = new HistoryStore();
        await store.StoreMessage(Harness.Message(FailedId, "request", Msg.MessageType.EventRequest, DateTime.UtcNow.AddMinutes(-5), null, PayloadJson));
        var redaction = new PayloadRedaction(new EventJsonMasker(new CrmPlatform()), clock: ReadClock.Stepping());

        for (var call = 0; call < 2; call++)
        {
            var texts = (await EntryPoints[entryPoint](redaction, store)).ToList();

            Assert.AreEqual("Patient *** has no address", texts[0]);
            Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, texts[^1]);
        }
    }

    private static Api.Event NewHandedOffEvent() => new()
    {
        EndpointId = Endpoint, EventId = FailedId, EventTypeId = nameof(PatientRegistered), HandoffReason = ErrorText,
    };

    private static Api.Message NewHandedOffMessage() => new()
    {
        EndpointId = Endpoint, EventId = FailedId, EventTypeId = nameof(PatientRegistered), HandoffReason = ErrorText,
    };

    // The reasons alone use up the time, and the only error text is in the last row.
    [TestMethod]
    [DataRow("events")]
    [DataRow("messages")]
    [DataRow("messages of a read history")]
    public async Task An_error_text_is_scrubbed_before_the_hand_off_reasons_use_up_the_time_of_a_call(string rows)
    {
        var store = new HistoryStore();
        await store.StoreMessage(Harness.Message(FailedId, "request", Msg.MessageType.EventRequest, DateTime.UtcNow.AddMinutes(-5), null, PayloadJson));
        var redaction = new PayloadRedaction(new EventJsonMasker(new CrmPlatform()), clock: ReadClock.Stepping());
        var events = Rows(NewHandedOffEvent);
        events[^1].Reason = ErrorText;
        var messages = Rows(NewHandedOffMessage);
        messages[^1].ErrorContent = new Api.MessageErrorContent { ErrorText = ErrorText };

        if (rows == "events") await redaction.RedactAsync(events, store);
        else if (rows == "messages") await redaction.RedactAsync(messages, store);
        else redaction.Redact(messages, (await store.GetEventHistory(FailedId)).ToList());

        var reasons = (rows == "events" ? events.Select(e => e.HandoffReason) : messages.Select(m => m.HandoffReason)).ToList();
        Assert.AreEqual("Patient *** has no address", rows == "events" ? events[^1].Reason : messages[^1].ErrorContent.ErrorText);
        Assert.AreEqual("Patient *** has no address", reasons[0]);
        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, reasons[^1]);
    }

    // Every row has an error text and the first one a reason too: no time is left for it.
    [TestMethod]
    [DataRow("events")]
    [DataRow("messages")]
    [DataRow("messages of a read history")]
    public async Task No_hand_off_reason_is_searched_once_the_error_texts_used_up_the_time_of_a_call(string rows)
    {
        var store = new HistoryStore();
        await store.StoreMessage(Harness.Message(FailedId, "request", Msg.MessageType.EventRequest, DateTime.UtcNow.AddMinutes(-5), null, PayloadJson));
        var redaction = new PayloadRedaction(new EventJsonMasker(new CrmPlatform()), clock: ReadClock.Stepping());
        var events = Rows(NewHandedOffEvent);
        events.ForEach(e => e.Reason = ErrorText);
        var messages = Rows(NewMessage);
        messages[0].HandoffReason = ErrorText;

        if (rows == "events") await redaction.RedactAsync(events, store);
        else if (rows == "messages") await redaction.RedactAsync(messages, store);
        else redaction.Redact(messages, (await store.GetEventHistory(FailedId)).ToList());

        Assert.AreEqual("Patient *** has no address", rows == "events" ? events[0].Reason : messages[0].ErrorContent.ErrorText);
        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, rows == "events" ? events[^1].Reason : messages[^1].ErrorContent.ErrorText);
        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, rows == "events" ? events[0].HandoffReason : messages[0].HandoffReason);
    }

    // The limit counts time, not work: a pattern's first use on a busy host needs a good part of a second.
    [TestMethod]
    [DataRow(typeof(ErrorTextScrubber))]
    [DataRow(typeof(NimBus.Extensions.IntegrationIntelligence.Evidence.IntelligenceDataRedactor))]
    public void Every_pattern_that_scrubs_a_text_has_a_time_limit_of_one_second(Type type)
    {
        var patterns = type.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            .Where(field => field.FieldType == typeof(System.Text.RegularExpressions.Regex)).ToList();

        Assert.IsTrue(patterns.Count > 0);
        foreach (var field in patterns)
            Assert.AreEqual(TimeSpan.FromSeconds(1), ((System.Text.RegularExpressions.Regex)field.GetValue(null)!).MatchTimeout, field.Name);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void The_payloads_of_a_history_are_read_once_for_all_its_messages(bool readable)
    {
        var start = DateTime.UtcNow.AddMinutes(-5);
        var history = Enumerable.Range(0, 5).Select(i => Harness.Message(FailedId, $"error-{i}", Msg.MessageType.ErrorResponse, start.AddSeconds(i), null)).ToList();
        var messages = history.Select(_ => new Api.Message
        {
            EndpointId = Endpoint,
            EventId = FailedId,
            EventTypeId = nameof(PatientRegistered),
            ErrorContent = new Api.MessageErrorContent { ErrorText = ErrorText },
        }).ToList();
        var masker = InterfaceFake<IEventJsonMasker>.Create();
        var reads = 0;
        masker.On(nameof(IEventJsonMasker.TryCollectSensitiveValues), args =>
        {
            reads++;
            args[2] = readable ? new[] { Secret } : null;
            return readable;
        });

        new PayloadRedaction(masker.Instance).Redact(messages, history);

        Assert.AreEqual(readable ? history.Count : 1, reads);
        Assert.IsTrue(messages.All(m => m.ErrorContent.ErrorText == (readable ? "Patient *** has no address" : ErrorTextScrubber.UnverifiedMarker)));
    }

    private static async Task<string> ReadAsync(string surface, bool pii, string payload = PayloadJson)
    {
        var result = await Surfaces[surface](await Harness.CreateAsync(pii, payload));
        Assert.IsNotNull(result, $"{surface} returned nothing.");
        return Newtonsoft.Json.JsonConvert.SerializeObject(result);
    }

    private sealed class Harness
    {
        private readonly CrmPlatform _platform = new();

        private Harness(bool pii)
        {
            Authorization = new StubAuthorization(pii);
            Masker = new EventJsonMasker(_platform);
            Redaction = new PayloadRedaction(Masker);
            var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
            var audit = new AuditLogService(NullLogger<AuditLogService>.Instance, Store);
            var logs = new StubLogs(Logs);
            Events = new EventImplementation(logs, _platform, null!, null!, NullLogger<EventImplementation>.Instance, Store, Authorization,
                null!, null!, audit, null!, http, Redaction, Masker);
            Failed = new FailedImplementation(_platform, Store, Authorization, audit, http, Redaction, NullLogger<FailedImplementation>.Instance,
                new FailedInsightsServiceTests.FakeEnrichment { IsEnabled = false }, FailedInsightsServiceTests.NewCache(), Options.Create(new FailedInsightsOptions()));
            Endpoints = new EndpointImplementation(http, _platform, new ConfigurationBuilder().Build(), Store, Store, Store, null!, Authorization,
                NullLogger<EndpointImplementation>.Instance, audit, FailedInsightsServiceTests.NewCache(), Redaction);
            Insights = NewInsights(enriched: false);
            InsightsWithCauses = NewInsights(enriched: true);
        }

        public HistoryStore Store { get; } = new();
        public List<LogEntry> Logs { get; } =
            [new LogEntry { EventId = FailedId, EndpointId = Endpoint, Text = $"Saving {Secret}", SeverityLevel = SeverityLevel.Information }];
        public FailedInsightsServiceTests.FakeEnrichment Enrichment { get; } = new();
        public StubAuthorization Authorization { get; }
        public EventJsonMasker Masker { get; }
        public PayloadRedaction Redaction { get; }
        public EventImplementation Events { get; }
        public FailedImplementation Failed { get; }
        public EndpointImplementation Endpoints { get; }
        public FailedInsightsService Insights { get; }
        public FailedInsightsService InsightsWithCauses { get; }

        private static DateTime Now { get; } = DateTime.UtcNow;

        public FailedInsightsRequest Overview { get; } = new(Api.Period._1d, Now.AddHours(-6), Now.AddHours(1), null, Enrich: false, Refresh: false);

        public FailedInsightsPageRequest Page(Api.InsightsPerspective perspective, string key) =>
            new(Overview.From!.Value, Overview.To!.Value, null, perspective, key, 10, null);

        private FailedInsightsService NewInsights(bool enriched) => new(Store, Store, FailedInsightsServiceTests.NewCache(), Authorization,
            enriched ? Enrichment : new FailedInsightsServiceTests.FakeEnrichment { IsEnabled = false }, Redaction, Options.Create(new FailedInsightsOptions()));

        public static async Task<Harness> CreateAsync(bool pii, string payload = PayloadJson)
        {
            var h = new Harness(pii);
            await h.SeedAsync(FailedId, deadLettered: false, h.Store.UploadFailedMessage, payload);
            await h.SeedAsync(DeadId, deadLettered: true, h.Store.UploadDeadletteredMessage, payload);
            await h.SeedAsync(UnsupportedId, deadLettered: false, h.Store.UploadUnsupportedMessage, payload);
            await h.SeedAsync(PendingId, deadLettered: false, h.Store.UploadPendingMessage, payload);
            return h;
        }

        public async Task SeedAsync(string eventId, bool deadLettered, Func<string, string, string, UnresolvedEvent, Task<bool>> upload,
            string? payload = PayloadJson, string error = ErrorText)
        {
            var at = Now.AddMinutes(-30);
            await Store.StoreMessage(Message(eventId, "request", Msg.MessageType.EventRequest, at, null, payload));
            var content = new Msg.ErrorContent { ErrorText = error, ErrorType = "SaveException", ExceptionStackTrace = StackTrace };
            var response = Message(eventId, "error", Msg.MessageType.ErrorResponse, at.AddMinutes(1), deadLettered ? null : content, payload);
            if (deadLettered)
            {
                response.DeadLetterReason = $"Rejected {Secret}";
                response.DeadLetterErrorDescription = error;
            }

            await Store.StoreMessage(response);
            await upload(eventId, Session, Endpoint, new UnresolvedEvent
            {
                EventId = eventId,
                SessionId = Session,
                EndpointId = Endpoint,
                EventTypeId = nameof(PatientRegistered),
                LastMessageId = response.MessageId,
                DeadLetterReason = response.DeadLetterReason,
                DeadLetterErrorDescription = response.DeadLetterErrorDescription,
                Reason = response.DeadLetterErrorDescription,
                UpdatedAt = at.AddMinutes(1),
                EnqueuedTimeUtc = at,
                MessageContent = response.MessageContent!,
            });
        }

        public static MessageEntity Message(string eventId, string suffix, Msg.MessageType type, DateTime at, Msg.ErrorContent? error,
            string? payload = PayloadJson) => new()
        {
            EventId = eventId,
            MessageId = $"{eventId}-{suffix}",
            OriginatingMessageId = $"{eventId}-request",
            SessionId = Session,
            EndpointId = Endpoint,
            To = Endpoint,
            EventTypeId = nameof(PatientRegistered),
            MessageType = type,
            EnqueuedTimeUtc = at,
            MessageContent = new Msg.MessageContent
            {
                EventContent = new Msg.EventContent { EventJson = payload, EventTypeId = nameof(PatientRegistered) },
                ErrorContent = error!,
            },
        };
    }

    private sealed class HistoryStore : InMemoryMessageStore, IMessageTrackingStore
    {
        public int HistoryReads { get; set; }
        public bool FailHistory { get; set; }
        public Func<Task>? OnHistoryRead { get; set; }

        async Task<IEnumerable<MessageEntity>> IMessageTrackingStore.GetEventHistory(string eventId)
        {
            HistoryReads++;
            if (OnHistoryRead is { } onRead) await onRead();
            return FailHistory ? throw new InvalidOperationException("store down") : await GetEventHistory(eventId);
        }
    }

    private sealed class StubAuthorization(bool pii) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(required <= AccessRole.Reader);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(pii);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());
        public string? GetCurrentUserName() => "reader";
    }

    private sealed class StubLogs(IEnumerable<LogEntry> entries) : IApplicationInsightsService
    {
        public Task<IEnumerable<LogEntry>> GetLogs(string messageId, SeverityLevel minimumLevel = SeverityLevel.Information) => Task.FromResult(entries);
        public Task<IEnumerable<LogEntry>> GetLogs(Filter filter) => Task.FromResult(entries);
        public Task<IEnumerable<LatencyMetric>> GetLatencyMetrics(TimeSpan period) => Task.FromResult<IEnumerable<LatencyMetric>>([]);
    }
}
