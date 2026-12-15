#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// <c>nimbus_get_message_volume</c> over the real MCP pipeline and the in-memory store: counts per
/// whole UTC hour for one endpoint under endpoint Reader, the newest arrival with its look-back,
/// the argument limits and the capability flag.
/// </summary>
[TestClass]
public class MessageVolumeToolsTests
{
    private const string Tool = "nimbus_get_message_volume";
    private const string Erp = "ErpEndpoint";
    private const string Crm = "CrmEndpoint";
    private const string EventType = "CustomerChanged";

    // The hour in progress is 10:00-11:00 on 2026-12-15.
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 10, 7, 31, TimeSpan.Zero);

    private int _next;

    [TestMethod]
    public async Task Counts_arrivals_and_handled_per_hour_for_an_endpoint_reader()
    {
        await using var host = await StartAsync();
        await SeedAsync(host, Erp, MessageType.EventRequest, At(15, 6, 5), At(15, 6, 40), At(15, 7, 58, 20));
        await SeedAsync(host, Erp, MessageType.ResolutionResponse, At(15, 6, 6), At(15, 9, 1));
        // Failures are not asked for, so hour 08 has nothing to show.
        await SeedAsync(host, Erp, MessageType.ErrorResponse, At(15, 8, 10));
        // Another endpoint, and messages either side of the window.
        await SeedAsync(host, Crm, MessageType.EventRequest, At(15, 6, 7));
        await SeedAsync(host, Erp, MessageType.EventRequest, At(15, 5, 59), At(15, 10, 0));

        var json = await CallAsync(host, new() { ["endpointId"] = "erpendpoint", ["from"] = "2026-12-15T06:00:00Z", ["to"] = "2026-12-15T10:00:00Z" });

        Assert.AreEqual("test", json.GetProperty("environment").GetString());
        Assert.AreEqual(Now, json.GetProperty("asOfUtc").GetDateTimeOffset());
        Assert.AreEqual(Erp, json.GetProperty("endpointId").GetString(), "The catalog's spelling.");
        Assert.AreEqual(JsonValueKind.Null, json.GetProperty("eventTypeId").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, json.GetProperty("eventTypeKnown").ValueKind);
        Assert.AreEqual("2026-12-15T06:00:00Z", json.GetProperty("fromUtc").GetString());
        Assert.AreEqual("2026-12-15T10:00:00Z", json.GetProperty("toUtc").GetString());
        CollectionAssert.AreEqual(new[] { "arrivals", "handled" }, Strings(json.GetProperty("series")));

        var hours = json.GetProperty("hours").EnumerateArray().ToList();
        CollectionAssert.AreEqual(
            new[] { "2026-12-15T06:00:00Z", "2026-12-15T07:00:00Z", "2026-12-15T09:00:00Z" },
            hours.Select(h => h.GetProperty("hourUtc").GetString()).ToArray(),
            "Hours with nothing in a requested series are left out, oldest first.");
        AssertHour(hours[0], arrivals: 2, handled: 1);
        AssertHour(hours[1], arrivals: 1, handled: 0);
        AssertHour(hours[2], arrivals: 0, handled: 1);
        Assert.AreEqual(JsonValueKind.Null, hours[0].GetProperty("failed").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, hours[0].GetProperty("deferred").ValueKind);

        Assert.IsTrue(json.GetProperty("emptyHoursOmitted").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, json.GetProperty("incompleteFromUtc").ValueKind);
        Assert.AreEqual("2026-12-15T07:58:00Z", json.GetProperty("lastArrivalAtUtc").GetString(), "The start of the newest arrival's minute.");
        Assert.AreEqual("2026-12-15T06:00:00Z", json.GetProperty("lastArrivalSearchedFromUtc").GetString());
        Assert.IsTrue(json.GetProperty("arrivalsIncludeReplays").GetBoolean());

        var reads = host.Get<RecordingSignals>().Reads;
        CollectionAssert.AreEqual(new[] { MessageType.EventRequest, MessageType.ResolutionResponse }, reads.Select(r => r.Type).ToArray(), "Two store reads.");
        Assert.IsTrue(reads.All(r => r.EndpointId == Erp && r.From == At(15, 6, 0) && r.To == At(15, 10, 0)));
        Assert.IsTrue(reads.All(r => r.EventTypes is null && r.ErrorText is null), "No event-type or error-text filter.");
    }

    [TestMethod]
    public async Task Include_adds_failed_and_deferred_at_one_store_read_each()
    {
        await using var host = await StartAsync();
        await SeedAsync(host, Erp, MessageType.EventRequest, At(15, 6, 5));
        await SeedAsync(host, Erp, MessageType.ErrorResponse, At(15, 8, 10), At(15, 8, 11));
        await SeedAsync(host, Erp, MessageType.DeferralResponse, At(15, 9, 30));

        var json = await CallAsync(host, Window(include: ["Failed", "deferred", "failed"]));

        CollectionAssert.AreEqual(new[] { "arrivals", "handled", "failed", "deferred" }, Strings(json.GetProperty("series")));
        var hours = json.GetProperty("hours").EnumerateArray().ToDictionary(h => h.GetProperty("hourUtc").GetString()!);
        Assert.AreEqual(3, hours.Count);
        Assert.AreEqual(0, hours["2026-12-15T06:00:00Z"].GetProperty("failed").GetInt64());
        Assert.AreEqual(0, hours["2026-12-15T06:00:00Z"].GetProperty("deferred").GetInt64());
        Assert.AreEqual(2, hours["2026-12-15T08:00:00Z"].GetProperty("failed").GetInt64());
        Assert.AreEqual(0, hours["2026-12-15T08:00:00Z"].GetProperty("arrivals").GetInt64());
        Assert.AreEqual(1, hours["2026-12-15T09:00:00Z"].GetProperty("deferred").GetInt64());
        CollectionAssert.AreEqual(
            new[] { MessageType.EventRequest, MessageType.ResolutionResponse, MessageType.ErrorResponse, MessageType.DeferralResponse },
            host.Get<RecordingSignals>().Reads.Select(r => r.Type).ToArray());
    }

    [TestMethod]
    public async Task An_event_type_filters_every_series_and_says_whether_the_endpoint_consumes_it()
    {
        await using var host = await StartAsync();
        await SeedAsync(host, Erp, MessageType.EventRequest, EventType, At(15, 6, 5), At(15, 6, 6));
        await SeedAsync(host, Erp, MessageType.EventRequest, "OrderPlaced", At(15, 6, 7), At(15, 9, 50));
        await SeedAsync(host, Erp, MessageType.ResolutionResponse, EventType, At(15, 6, 8));
        await SeedAsync(host, Erp, MessageType.ResolutionResponse, "OrderPlaced", At(15, 6, 9));

        var known = await CallAsync(host, Window(eventTypeId: " CustomerChanged "));

        Assert.AreEqual(EventType, known.GetProperty("eventTypeId").GetString());
        Assert.IsTrue(known.GetProperty("eventTypeKnown").GetBoolean());
        AssertHour(known.GetProperty("hours").EnumerateArray().Single(), arrivals: 2, handled: 1);
        Assert.AreEqual("2026-12-15T06:06:00Z", known.GetProperty("lastArrivalAtUtc").GetString(), "The newest arrival of that event type.");
        Assert.IsTrue(host.Get<RecordingSignals>().Reads.All(r => r.EventTypes is { Count: 1 } && r.EventTypes.Single() == EventType));

        var unknown = await CallAsync(host, Window(eventTypeId: "CustomerChangd"));

        Assert.IsFalse(unknown.GetProperty("eventTypeKnown").GetBoolean(), "A misspelt id reads as zeros; the flag says why.");
        Assert.AreEqual(0, unknown.GetProperty("hours").GetArrayLength());
        Assert.AreEqual(JsonValueKind.Null, unknown.GetProperty("lastArrivalAtUtc").ValueKind);
    }

    [TestMethod]
    public async Task The_look_back_runs_only_when_asked_and_stops_at_the_first_day_with_an_arrival()
    {
        await using var host = await StartAsync();
        // The flow went quiet on the 12th at 03:12; the window on the 15th is empty.
        await SeedAsync(host, Erp, MessageType.EventRequest, At(12, 3, 12, 20), At(12, 1, 0), At(9, 12, 0));
        var signals = host.Get<RecordingSignals>();

        var without = await CallAsync(host, Window());

        Assert.AreEqual(JsonValueKind.Null, without.GetProperty("lastArrivalAtUtc").ValueKind);
        Assert.AreEqual("2026-12-15T06:00:00Z", without.GetProperty("lastArrivalSearchedFromUtc").GetString());
        Assert.AreEqual(2, signals.Reads.Count, "No look-back unless asked.");

        signals.Clear();
        var found = await CallAsync(host, Window(lookBackDays: 7));

        Assert.AreEqual("2026-12-12T03:12:00Z", found.GetProperty("lastArrivalAtUtc").GetString());
        Assert.AreEqual("2026-12-11T06:00:00Z", found.GetProperty("lastArrivalSearchedFromUtc").GetString(), "Four days back: the day that held it.");
        Assert.AreEqual(0, found.GetProperty("hours").GetArrayLength(), "The look-back adds no hours.");
        var lookBack = signals.Reads.Skip(2).ToList();
        Assert.AreEqual(4, lookBack.Count, "A day at a time, stopping at the first day with an arrival.");
        Assert.IsTrue(lookBack.All(r => r.Type == MessageType.EventRequest && r.To - r.From == TimeSpan.FromDays(1)));
        Assert.AreEqual(At(14, 6, 0), lookBack[0].From);
        Assert.AreEqual(At(11, 6, 0), lookBack[3].From);

        signals.Clear();
        var none = await CallAsync(host, Window(lookBackDays: 2));

        Assert.AreEqual(JsonValueKind.Null, none.GetProperty("lastArrivalAtUtc").ValueKind, "None within the look-back.");
        Assert.AreEqual("2026-12-13T06:00:00Z", none.GetProperty("lastArrivalSearchedFromUtc").GetString());
        Assert.AreEqual(4, signals.Reads.Count);
    }

    [TestMethod]
    public async Task The_look_back_is_skipped_when_the_window_has_an_arrival_and_follows_the_event_type()
    {
        await using var host = await StartAsync();
        await SeedAsync(host, Erp, MessageType.EventRequest, "OrderPlaced", At(15, 6, 30));
        await SeedAsync(host, Erp, MessageType.EventRequest, EventType, At(14, 22, 15));
        var signals = host.Get<RecordingSignals>();

        var total = await CallAsync(host, Window(lookBackDays: 7));

        Assert.AreEqual("2026-12-15T06:30:00Z", total.GetProperty("lastArrivalAtUtc").GetString());
        Assert.AreEqual("2026-12-15T06:00:00Z", total.GetProperty("lastArrivalSearchedFromUtc").GetString());
        Assert.AreEqual(2, signals.Reads.Count, "The window has an arrival, so nothing more is read.");

        signals.Clear();
        var oneType = await CallAsync(host, Window(eventTypeId: EventType, lookBackDays: 7));

        Assert.AreEqual("2026-12-14T22:15:00Z", oneType.GetProperty("lastArrivalAtUtc").GetString());
        Assert.AreEqual("2026-12-14T06:00:00Z", oneType.GetProperty("lastArrivalSearchedFromUtc").GetString());
        Assert.IsTrue(signals.Reads.All(r => r.EventTypes is { Count: 1 } && r.EventTypes.Single() == EventType));
    }

    [TestMethod]
    public async Task A_window_that_includes_the_hour_in_progress_says_from_when_counts_are_partial()
    {
        await using var host = await StartAsync();
        await SeedAsync(host, Erp, MessageType.EventRequest, At(15, 10, 3));

        var json = await CallAsync(host, new() { ["endpointId"] = Erp, ["from"] = "2026-12-15T08:00:00Z", ["to"] = "2026-12-15T11:00:00Z" });

        Assert.AreEqual("2026-12-15T10:00:00Z", json.GetProperty("incompleteFromUtc").GetString());
        Assert.AreEqual("2026-12-15T10:00:00Z", json.GetProperty("hours").EnumerateArray().Single().GetProperty("hourUtc").GetString());
    }

    [TestMethod]
    public async Task Times_with_an_offset_are_converted_and_a_full_48_hours_is_accepted()
    {
        await using var host = await StartAsync();

        var offset = await CallAsync(host, new() { ["endpointId"] = Erp, ["from"] = "2026-12-15T07:00:00+01:00", ["to"] = "2026-12-15T10:00:00Z" });
        Assert.AreEqual("2026-12-15T06:00:00Z", offset.GetProperty("fromUtc").GetString());

        var noOffset = await CallAsync(host, new() { ["endpointId"] = Erp, ["from"] = "2026-12-15T06:00:00", ["to"] = "2026-12-15T10:00:00" });
        Assert.AreEqual("2026-12-15T06:00:00Z", noOffset.GetProperty("fromUtc").GetString(), "A time without an offset is read as UTC.");
        Assert.AreEqual("2026-12-15T10:00:00Z", noOffset.GetProperty("toUtc").GetString());

        var longest = await CallAsync(host, new() { ["endpointId"] = Erp, ["from"] = "2026-12-13T10:00:00Z", ["to"] = "2026-12-15T10:00:00Z" });
        Assert.AreEqual("2026-12-13T10:00:00Z", longest.GetProperty("fromUtc").GetString());
    }

    [TestMethod]
    [DataRow("2026-12-15T06:30:00Z", "2026-12-15T10:00:00Z", "whole")]
    [DataRow("2026-12-15T06:00:00Z", "2026-12-15T09:59:00Z", "whole")]
    [DataRow("2026-12-15T10:00:00+05:30", "2026-12-15T10:00:00Z", "whole")]
    [DataRow("2026-12-15T10:00:00Z", "2026-12-15T10:00:00Z", "after")]
    [DataRow("2026-12-15T10:00:00Z", "2026-12-15T08:00:00Z", "after")]
    [DataRow("2026-12-13T09:00:00Z", "2026-12-15T10:00:00Z", "48")]
    [DataRow("2026-12-15T06:00:00Z", "2026-12-15T12:00:00Z", "in progress")]
    [DataRow(null, "2026-12-15T10:00:00Z", "from")]
    [DataRow("2026-12-15T06:00:00Z", null, "to")]
    public async Task A_window_outside_the_limits_is_refused(string? from, string? to, string expected)
    {
        await using var host = await StartAsync();
        var arguments = new Dictionary<string, object?> { ["endpointId"] = Erp };
        if (from is not null) arguments["from"] = from;
        if (to is not null) arguments["to"] = to;

        var result = await CallRawAsync(host, arguments);

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(ErrorText(result), "[InvalidArgument]", StringComparison.Ordinal);
        StringAssert.Contains(ErrorText(result), expected, StringComparison.Ordinal);
        Assert.AreEqual(0, host.Get<RecordingSignals>().Reads.Count, "Nothing is read for a refused call.");
    }

    [TestMethod]
    public async Task An_unknown_series_or_a_look_back_outside_its_range_is_refused()
    {
        await using var host = await StartAsync();

        var series = await CallRawAsync(host, Window(include: ["failed", "latency"]));
        Assert.IsTrue(series.IsError);
        StringAssert.Contains(ErrorText(series), "[InvalidArgument]", StringComparison.Ordinal);
        StringAssert.Contains(ErrorText(series), "latency", StringComparison.Ordinal);

        foreach (var days in new[] { -1, 31 })
        {
            var lookBack = await CallRawAsync(host, Window(lookBackDays: days));
            Assert.IsTrue(lookBack.IsError);
            StringAssert.Contains(ErrorText(lookBack), "[InvalidArgument]", StringComparison.Ordinal);
            StringAssert.Contains(ErrorText(lookBack), "lookBackDays", StringComparison.Ordinal);
        }

        Assert.AreEqual(0, host.Get<RecordingSignals>().Reads.Count);
    }

    [TestMethod]
    [DataRow("BillingEndpoint")]
    [DataRow("NoSuchEndpoint")]
    public async Task An_endpoint_the_caller_cannot_read_looks_like_one_that_does_not_exist(string endpointId)
    {
        await using var host = await StartAsync();
        await SeedAsync(host, endpointId, MessageType.EventRequest, At(15, 6, 5));
        var arguments = Window();
        arguments["endpointId"] = endpointId;

        var result = await CallRawAsync(host, arguments);

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(ErrorText(result), "[EndpointNotFound]", StringComparison.Ordinal);
        Assert.AreEqual(0, host.Get<RecordingSignals>().Reads.Count);
    }

    [TestMethod]
    public async Task Without_the_store_read_the_tool_is_unavailable_and_capabilities_say_so()
    {
        await using var host = await McpTestHost.StartLocalDevelopmentAsync(services => services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now)));
        await using var client = await host.CreateClientAsync();

        // Checked before the endpoint, as for the other optional features.
        var arguments = Window();
        arguments["endpointId"] = "NoSuchEndpoint";
        var result = await client.CallToolAsync(Tool, arguments);

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(ErrorText(result), "[FeatureUnavailable]", StringComparison.Ordinal);
        var capabilities = JsonSerializer.SerializeToElement((await client.CallToolAsync("nimbus_get_capabilities")).StructuredContent);
        Assert.IsFalse(capabilities.GetProperty("features").GetProperty("messageVolume").GetBoolean());
    }

    [TestMethod]
    public async Task Capabilities_announce_the_tool_when_the_store_can_count()
    {
        await using var host = await StartAsync();
        await using var client = await host.CreateClientAsync();

        var capabilities = JsonSerializer.SerializeToElement((await client.CallToolAsync("nimbus_get_capabilities")).StructuredContent);

        Assert.IsTrue(capabilities.GetProperty("features").GetProperty("messageVolume").GetBoolean());
    }

    [TestMethod]
    public async Task Minutes_a_store_returns_without_a_time_zone_are_read_as_utc()
    {
        // SQL Server's datetime2 reads back with an unspecified kind.
        var stub = new FixedSignals(
            new MinuteCount(new DateTime(2026, 12, 15, 6, 5, 0, DateTimeKind.Unspecified), 3),
            new MinuteCount(new DateTime(2026, 12, 15, 6, 59, 0, DateTimeKind.Unspecified), 4));
        await using var host = await McpTestHost.StartLocalDevelopmentAsync(services =>
        {
            services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
            services.AddSingleton<IAlertSignalStore>(stub);
        });
        await using var client = await host.CreateClientAsync();

        var result = await client.CallToolAsync(Tool, Window());

        Assert.IsFalse(result.IsError == true, ErrorText(result));
        var json = JsonSerializer.SerializeToElement(result.StructuredContent);
        var hour = json.GetProperty("hours").EnumerateArray().Single();
        Assert.AreEqual("2026-12-15T06:00:00Z", hour.GetProperty("hourUtc").GetString());
        Assert.AreEqual(7, hour.GetProperty("arrivals").GetInt64(), "Minutes fold into their hour.");
        Assert.AreEqual("2026-12-15T06:59:00Z", json.GetProperty("lastArrivalAtUtc").GetString());
    }

    [TestMethod]
    public async Task The_description_says_that_arrivals_include_replays()
    {
        await using var host = await StartAsync();
        await using var client = await host.CreateClientAsync();

        var tool = (await client.ListToolsAsync()).Single(t => t.Name == Tool);

        StringAssert.Contains(tool.Description, "replay", StringComparison.OrdinalIgnoreCase);
        Assert.IsTrue(tool.ProtocolTool.Annotations?.ReadOnlyHint == true);
    }

    private static Dictionary<string, object?> Window(string? eventTypeId = null, string[]? include = null, int? lookBackDays = null)
    {
        var arguments = new Dictionary<string, object?> { ["endpointId"] = Erp, ["from"] = "2026-12-15T06:00:00Z", ["to"] = "2026-12-15T10:00:00Z" };
        if (eventTypeId is not null) arguments["eventTypeId"] = eventTypeId;
        if (include is not null) arguments["include"] = include;
        if (lookBackDays is not null) arguments["lookBackDays"] = lookBackDays;
        return arguments;
    }

    private static DateTime At(int day, int hour, int minute, int second = 0) => new(2026, 12, day, hour, minute, second, DateTimeKind.Utc);

    // A fixed clock, and the in-memory store's count read behind a wrapper that records each read.
    private static Task<McpTestHost> StartAsync()
        => McpTestHost.StartLocalDevelopmentAsync(services =>
        {
            services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
            services.AddSingleton(sp => new RecordingSignals(sp.GetRequiredService<InMemoryMessageStore>()));
            services.AddSingleton<IAlertSignalStore>(sp => sp.GetRequiredService<RecordingSignals>());
        });

    private Task SeedAsync(McpTestHost host, string endpointId, MessageType type, params DateTime[] enqueuedAt)
        => SeedAsync(host, endpointId, type, EventType, enqueuedAt);

    private async Task SeedAsync(McpTestHost host, string endpointId, MessageType type, string eventTypeId, params DateTime[] enqueuedAt)
    {
        var store = host.Get<InMemoryMessageStore>();
        foreach (var at in enqueuedAt)
        {
            var id = ++_next;
            await store.StoreMessage(new MessageEntity
            {
                EventId = $"evt-{id}",
                MessageId = $"msg-{id}",
                EndpointId = endpointId,
                SessionId = "session-1",
                CorrelationId = "corr-1",
                EventTypeId = eventTypeId,
                EnqueuedTimeUtc = at,
                MessageType = type,
                EndpointRole = EndpointRole.Subscriber,
                From = "publisher",
                To = endpointId,
                MessageContent = new MessageContent(),
            });
        }
    }

    private static async Task<JsonElement> CallAsync(McpTestHost host, Dictionary<string, object?> arguments)
    {
        var result = await CallRawAsync(host, arguments);
        Assert.IsFalse(result.IsError == true, ErrorText(result));
        Assert.IsNotNull(result.StructuredContent, "The tool must return structured content.");
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    private static async Task<CallToolResult> CallRawAsync(McpTestHost host, Dictionary<string, object?> arguments)
    {
        await using var client = await host.CreateClientAsync();
        return await client.CallToolAsync(Tool, arguments);
    }

    private static void AssertHour(JsonElement hour, long arrivals, long handled)
    {
        Assert.AreEqual(arrivals, hour.GetProperty("arrivals").GetInt64());
        Assert.AreEqual(handled, hour.GetProperty("handled").GetInt64());
    }

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static string ErrorText(CallToolResult result)
        => string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private sealed record Read(string EndpointId, MessageType Type, DateTime From, DateTime To, IReadOnlyCollection<string>? EventTypes, string? ErrorText);

    /// <summary>Forwards to the real store and records each per-minute count read.</summary>
    private sealed class RecordingSignals(IAlertSignalStore inner) : IAlertSignalStore
    {
        private readonly List<Read> _reads = [];

        public IReadOnlyList<Read> Reads => _reads.ToList();

        public void Clear() => _reads.Clear();

        public Task<IReadOnlyList<MinuteCount>> CountMessagesPerMinute(string endpointId, MessageType type, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<string>? eventTypes, string? errorTextContains)
        {
            _reads.Add(new Read(endpointId, type, fromUtc, toUtc, eventTypes, errorTextContains));
            return inner.CountMessagesPerMinute(endpointId, type, fromUtc, toUtc, eventTypes, errorTextContains);
        }

        public Task<int> CountFailedAttempts(string endpointId, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<string>? eventTypes, string? errorTextContains, int cap)
            => inner.CountFailedAttempts(endpointId, fromUtc, toUtc, eventTypes, errorTextContains, cap);

        public Task<BlockingEvent?> GetOldestBlockingEvent(string endpointId) => inner.GetOldestBlockingEvent(endpointId);

        public Task<bool> HasCompletedMessageSince(string endpointId, DateTime sinceUtc) => inner.HasCompletedMessageSince(endpointId, sinceUtc);

        public Task<FailedAttemptPage> ListFailedAttempts(string endpointId, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<string>? eventTypes, string? errorTextContains, int limit)
            => inner.ListFailedAttempts(endpointId, fromUtc, toUtc, eventTypes, errorTextContains, limit);
    }

    /// <summary>Answers every arrival read with the same minutes, and every other read with none.</summary>
    private sealed class FixedSignals(params MinuteCount[] arrivals) : IAlertSignalStore
    {
        public Task<IReadOnlyList<MinuteCount>> CountMessagesPerMinute(string endpointId, MessageType type, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<string>? eventTypes, string? errorTextContains)
            => Task.FromResult<IReadOnlyList<MinuteCount>>(type == MessageType.EventRequest ? arrivals : []);

        public Task<int> CountFailedAttempts(string endpointId, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<string>? eventTypes, string? errorTextContains, int cap)
            => Task.FromResult(0);

        public Task<BlockingEvent?> GetOldestBlockingEvent(string endpointId) => Task.FromResult<BlockingEvent?>(null);

        public Task<bool> HasCompletedMessageSince(string endpointId, DateTime sinceUtc) => Task.FromResult(false);

        public Task<FailedAttemptPage> ListFailedAttempts(string endpointId, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<string>? eventTypes, string? errorTextContains, int limit)
            => Task.FromResult(new FailedAttemptPage([], false));
    }
}
