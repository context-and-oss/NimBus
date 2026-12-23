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

    [TestMethod]
    public async Task A_dictionary_value_of_any_attempt_is_replaced_also_where_it_is_escaped()
    {
        var h = await Harness.CreateAsync(pii: false);
        const string error = """Rejected {\"relative\":\"Ann \\\"AL\\\" Lee\"} after Bo Berg, code 7, 5 * 3""";
        await h.SeedAsync("evt-relatives", false, h.Store.UploadFailedMessage, payload: """{"Relatives":{"a":{"Name":"Ann \"AL\" Lee"},"b":{"Name":"Ann \"AL\" Lee"}}}""", error: error);
        await h.Store.StoreMessage(Harness.Message("evt-relatives", "resubmit", Msg.MessageType.ResubmissionRequest, DateTime.UtcNow, null,
            payload: """{"Relatives":{"a":{"Name":"Bo Berg"},"b":{"Name":"7"}}}"""));

        var result = (await h.Events.GetEventIdAsync("evt-relatives", Endpoint)).Value!;

        Assert.AreEqual("""Rejected {\"relative\":\"***\"} after ***, code ***, 5 * 3""", result.MessageContent.ErrorContent.ErrorText);
    }

    [TestMethod]
    [DataRow("Ann Lee Jones left", "*** left", "Ann Lee", "Lee Jones", DisplayName = "Two values that overlap")]
    [DataRow("Ann Lee Jones left", "*** left", "Lee", "Ann Lee Jones", DisplayName = "A value inside another")]
    [DataRow("anana left", "*** left", "ana", "q", DisplayName = "A value that overlaps itself")]
    [DataRow("Pin **** for Ann", "Pin *** for ***", "****", "Ann", DisplayName = "A value of asterisks")]
    [DataRow("*** paid 5 * 3 to Ann", "*** paid 5 *** 3 to ***", "*", "Ann", DisplayName = "A mask already in the text stays as it is")]
    [DataRow("*** and Ann", "*** and ***", "***", "Ann", DisplayName = "A value that is the mask")]
    public void Each_place_a_sensitive_value_takes_in_a_text_becomes_one_mask(string text, string expected, string value, string other)
    {
        var scrubber = new ErrorTextScrubber(NullEventJsonMasker.Instance, platform: null);

        Assert.AreEqual(expected, scrubber.ScrubText(text, [value, other, value]));
        Assert.AreEqual(expected, scrubber.ScrubText(text, [other, value]));
        Assert.AreEqual(expected + @" C:\x", scrubber.ScrubText(text + @" C:\x", [value, other]), "Text with a backslash is matched by pattern.");
        Assert.AreEqual(expected, Services.Approvals.ApprovalText.Scrub(text, [value, other, value], 100));
        Assert.AreEqual(expected, Services.Approvals.ApprovalText.Scrub(text, [other, value], 100));
    }

    [TestMethod]
    public void A_value_that_overlaps_a_number_or_a_timestamp_becomes_one_mask_with_it()
    {
        var scrubber = new ErrorTextScrubber(NullEventJsonMasker.Instance, platform: null);

        Assert.AreEqual("Paid *** at *** ok", scrubber.ScrubText("Paid Ann 12.50 at 2026-01-02T03:04:05Z Roe ok", ["Ann 12", "12.5", "05Z Roe", "\"2026-01-02T03:04:05Z\""]));
    }

    [TestMethod]
    [DataRow("ref12.5 left", "*** left", "ref1", "2.50")]
    [DataRow("ref12.5 left", "ref*** left", "x", "12.50")]
    [DataRow("2026-01-02T03:04:05Z7.0 left", "*** left", "\"2026-01-02T03:04:05Z\"", "7")]
    public void A_number_right_after_another_value_is_replaced_in_any_spelling(string text, string expected, string value, string number)
        => Assert.AreEqual(expected, new ErrorTextScrubber(NullEventJsonMasker.Instance, platform: null).ScrubText(text, [value, number]));

    [TestMethod]
    [DataRow("ref11234.5 left", "*** left", DisplayName = "Two other values end inside it")]
    [DataRow("ref11234.50 left", "*** left", DisplayName = "With the zero it was stored with")]
    [DataRow("id91234.5x left", "id9***x left", DisplayName = "In the middle of another number")]
    [DataRow("at C:\\data ref11234.5 left", "at C:\\data *** left", DisplayName = "In a text with a backslash")]
    public void A_number_is_also_found_as_it_is_written_wherever_it_starts(string text, string expected)
        => Assert.AreEqual(expected, new ErrorTextScrubber(NullEventJsonMasker.Instance, platform: null).ScrubText(text, ["ref1", "f11", "1234.50"]));

    // Every value occurs at nearly every place in the text.
    [TestMethod]
    [Timeout(20000, CooperativeCancellation = false)]
    [DataRow("", "***", DisplayName = "Without a backslash")]
    [DataRow("\\", "***\\", DisplayName = "With a backslash after it")]
    public void Many_values_that_overlap_everywhere_take_little_time_and_memory(string end, string expected)
    {
        var text = new string('a', 32_768) + end;
        var values = Enumerable.Range(1, 512).Select(length => new string('a', length)).ToList();
        var scrubber = new ErrorTextScrubber(NullEventJsonMasker.Instance, platform: null);
        var before = GC.GetAllocatedBytesForCurrentThread();

        Assert.AreEqual(expected, scrubber.ScrubText(text, values));
        Assert.AreEqual(expected, NimBus.Text.SensitiveText.Replace(text, values));

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsTrue(allocated < 20_000_000, $"{allocated:N0} bytes");
    }

    // As the pattern in this test says it; what is replaced for many small texts and values must be the same.
    [TestMethod]
    public void Escaped_values_are_found_as_a_pattern_of_their_spellings_finds_them()
    {
        const string characters = "\\\\\\nu\n\"/'a5c0";
        var random = new Random(7);
        string Any(int length) => string.Concat(Enumerable.Range(0, length).Select(_ => characters[random.Next(characters.Length)]));
        string Spelled(string value) => string.Concat(value.Select(c => random.Next(4) switch { 0 => $"\\u{(int)c:x4}", 1 => $"\\\\u{(int)c:X4}", 2 when c == '\n' => "\\n", _ => c.ToString() }));
        static string Spelling(char c)
        {
            var letter = c switch { '\n' => "n|", '"' => "\"|", '/' => "/|", '\'' => "'|", _ => "" };
            return $@"(?:\\+(?:{letter}u(?i:{(int)c:x4}))|{(c == '\\' ? @"\\+" : $@"\u{(int)c:x4}")})";
        }

        var scrubber = new ErrorTextScrubber(NullEventJsonMasker.Instance, platform: null);
        for (var round = 0; round < 20_000; round++)
        {
            var value = "z" + Any(random.Next(1, 5));
            var text = Any(random.Next(4)) + Spelled(value) + Any(random.Next(4)) + (round % 2 == 0 ? "z" + Any(5) : "") + "\\ end";
            var expected = System.Text.RegularExpressions.Regex.IsMatch(text, string.Concat(value.Select(Spelling)), System.Text.RegularExpressions.RegexOptions.CultureInvariant);

            var scrubbed = scrubber.ScrubText(text, [value]);

            Assert.AreEqual(expected, scrubbed == ErrorTextScrubber.UnverifiedMarker || scrubbed!.Contains("***", StringComparison.Ordinal), $"{value} in {text} gave {scrubbed}");
        }
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = false)]
    public void A_text_that_takes_too_long_is_withheld()
    {
        var text = string.Concat(Enumerable.Repeat("\\u0061", 20_000));
        var values = Enumerable.Range(1, 2_000).Select(i => "a" + new string('a', i % 40) + i).ToList();

        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, new ErrorTextScrubber(NullEventJsonMasker.Instance, platform: null).ScrubText(text, values));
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
