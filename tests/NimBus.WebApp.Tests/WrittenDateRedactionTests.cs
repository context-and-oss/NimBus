#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using NimBus.Core;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.Core.Messages.PII;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Shared;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Approvals;
using NimBus.WebApp.Services.Operations;
using CoreConstants = NimBus.Core.Messages.Constants;

namespace NimBus.WebApp.Tests;

[TestClass]
public sealed class WrittenDateRedactionTests
{
    private const string EndpointId = "BillingEndpoint";
    private const string EventId = "evt-dates-1";
    private const string SessionId = "sess-dates-1";

    public sealed class TypedWebEvent : Event
    {
        public string? CorrectableNote { get; set; }
        public string? RecordKey { get; set; }
        [Sensitive] public DateTime Utc { get; set; }
        [Sensitive] public DateTime Offset { get; set; }
        [Sensitive] public DateTime Midnight { get; set; }
        [Sensitive] public DateTimeOffset Instant { get; set; }
        [Sensitive] public DateOnly Day { get; set; }
        [Sensitive] public string? IsoDate { get; set; }
        [Sensitive] public string? IsoDateTime { get; set; }
        [Sensitive] public string? Reference { get; set; }
        [Sensitive] public string? Prefix { get; set; }
        [Sensitive] public string? MarkerTail { get; set; }
        [Sensitive] public decimal Price { get; set; }
        [Sensitive] public double Rate { get; set; }
        [Sensitive] public double HugeSci { get; set; }
        public Dictionary<string, Entry> Entries { get; set; } = new();
    }

    public sealed class Entry
    {
        [Sensitive] public string? Stamp { get; set; }
        public string? Note { get; set; }
    }

    private sealed class BillingEndpoint : Core.Endpoints.Endpoint
    {
        public BillingEndpoint() => Consumes<TypedWebEvent>();
    }

    private sealed class BillingPlatform : Platform
    {
        public BillingPlatform() => AddEndpoint(new BillingEndpoint());
    }

    [TestMethod]
    [DataRow("""{"Utc":"2026-09-21T09:45:12Z"}""", "Bad 2026-09-21T09:45:12Z value", "Bad *** value", DisplayName = "DateTime UTC")]
    [DataRow("""{"Offset":"2026-09-21T09:45:12+02:00"}""", "Bad 2026-09-21T09:45:12+02:00 value", "Bad *** value", DisplayName = "DateTime offset")]
    [DataRow("""{"IsoDateTime":"2026-09-21T09:45:12.000Z"}""", "Bare 2026-09-21T09:45:12.000Z and equivalent 2026-09-21T11:45:12+02:00", "Bare *** and equivalent ***", DisplayName = "ISO datetime .000Z and offset equivalent")]
    [DataRow("""{"Midnight":"1985-04-15T00:00:00"}""", "Bad 1985-04-15T00:00:00 value", "Bad *** value", DisplayName = "DateTime midnight")]
    [DataRow("""{"Instant":"2026-09-21T09:45:12+02:00"}""", "Bad 2026-09-21T09:45:12+02:00 value", "Bad *** value", DisplayName = "DateTimeOffset")]
    [DataRow("""{"Day":"1985-04-15","IsoDate":"1985-04-15"}""", "Bad 1985-04-15 value", "Bad *** value", DisplayName = "DateOnly and ISO date")]
    [DataRow("""{"Reference":"/Date(0)/"}""", "Bare /Date(0)/ escaped \\/Date(0)\\/ iso 1970-01-01T00:00:00Z", "Bare *** escaped *** iso ***", DisplayName = "legacy date bare, escaped, and iso equivalent")]
    [DataRow("""{"Reference":"\/Date(0)\/"}""", "Bare /Date(0)/ escaped \\/Date(0)\\/ iso 1970-01-01T00:00:00Z", "Bare *** escaped *** iso ***", DisplayName = "escaped legacy date in payload")]
    [DataRow("""{"Prefix":"ACME/","Reference":"/Date(0)/"}""", "Overlapping ACME/Date(0)/ keeps master", "Overlapping ***Date(0)/ keeps master", DisplayName = "overlapping prefix keeps master")]
    [DataRow("""{"Prefix":"foobarbaz","MarkerTail":"***x"}""", "Sequential foobarbazx match", "Sequential *** match", DisplayName = "legacy sequential marker match preserved")]
    [DataRow("""{"Rate":0.00001}""", """{"amount":0.00001e3}""", """{"amount":0.00001e3}""", DisplayName = "sensitive 0.00001 keeps 0.00001e3 readable")]
    [DataRow("""{"HugeSci":1e40}""", """{"amount":21e40}""", """{"amount":21e40}""", DisplayName = "sensitive 1e40 keeps 21e40 readable")]
    [DataRow("""{"Rate":1E-30}""", "Tiny 1E-30 beside zero 0 and 0.0", "Tiny *** beside zero 0 and 0.0", DisplayName = "1E-30 keeps unrelated zero")]
    [DataRow("""{"Entries":{"a":{"Stamp":"/Date(0)/","Note":"ok"}}}""", "Dict \\/Date(0)\\/ ok", "Dict *** ok", DisplayName = "nested dictionary date")]
    [DataRow("""{"Reference":"/Date(1000)/","Reference":"/Date(2000)/"}""", "Old /Date(1000)/ new /Date(2000)/", "Old /Date(1000)/ new ***", DisplayName = "duplicate key keeps last")]
    [DataRow("""{"Utc":"2026-09-21T09:45:12Z"}""", """{"id":1234,"apiKey":"k-1","when":"2026-09-21T09:45:12Z"}""", """{"id":1234,"apiKey":"[redacted]","when":"***"}""", DisplayName = "embedded body redacts credential and date")]
    [DataRow("""{"Price":1234,"Utc":"2026-09-21T09:45:12Z"}""", """{"id":1234,"apiKey":"k-1"}""", "[REDACTED:unverified-text]", DisplayName = "withheld body stays withheld")]
    public void ErrorTextScrubber_replaces_written_dates_after_master_pass(string payload, string text, string expected)
    {
        var platform = new BillingPlatform();
        var scrubber = new ErrorTextScrubber(new EventJsonMasker(platform), platform);
        var subject = new ErrorTextSubject(EndpointId, EventId, nameof(TypedWebEvent));
        var values = scrubber.SensitiveValues(subject, [Message("req-1", MessageType.EventRequest, payload)]);

        Assert.AreEqual(expected, scrubber.ScrubText(text, values));
        if (expected != ErrorTextScrubber.UnverifiedMarker)
            Assert.AreEqual($"   at Billing.Handle({expected}) in Handler.cs:line 9",
                scrubber.ScrubStackTrace($"   at Billing.Handle({text}) in Handler.cs:line 9", values));
    }

    [TestMethod]
    [DataRow("""{"Utc":"2026-09-21T09:45:12Z""", DisplayName = "malformed json")]
    [DataRow("""{"Utc":"2026-09-21T09:45:12Z"} trailing""", DisplayName = "trailing json")]
    [DataRow("""{"Reference":"/Date(253402300800000)/"}""", DisplayName = "out-of-range legacy date")]
    public void ErrorTextScrubber_withholds_text_when_payload_cannot_be_read(string payload)
    {
        var platform = new BillingPlatform();
        var scrubber = new ErrorTextScrubber(new EventJsonMasker(platform), platform);
        var subject = new ErrorTextSubject(EndpointId, EventId, nameof(TypedWebEvent));
        var values = scrubber.SensitiveValues(subject, [Message("req-1", MessageType.EventRequest, payload)]);

        Assert.IsNull(values);
        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, scrubber.ScrubText("Failed 2026-09-21T09:45:12Z", values));
    }

    [TestMethod]
    public void ErrorTextScrubber_extra_date_pass_respects_call_time_limit()
    {
        var platform = new BillingPlatform();
        var dates = string.Join(",", Enumerable.Range(0, 50).Select(i => $"\"k{i}\":{{\"Stamp\":\"/Date({i * 1000})/\"}}"));
        var payload = $"{{\"Entries\":{{{dates}}}}}";
        var values = new ErrorTextScrubber(new EventJsonMasker(platform), platform)
            .SensitiveValues(new ErrorTextSubject(EndpointId, EventId, nameof(TypedWebEvent)), [Message("req-1", MessageType.EventRequest, payload)])!.Value;

        // Measure exact clock reads taken by the original pass alone
        var probe = new ThresholdClock(int.MaxValue);
        Assert.AreEqual("Failed for /Date(0)/", new ErrorTextScrubber(new EventJsonMasker(platform), platform, clock: probe).ForCall().ScrubText("Failed for /Date(0)/", values.Values));
        var masterReads = probe.Reads;

        // Expire strictly AFTER the original pass finishes (inside WrittenDateScrubber.Scrub)
        var masterOnlyClock = new ThresholdClock(masterReads + 2);
        Assert.AreEqual("Failed for /Date(0)/", new ErrorTextScrubber(new EventJsonMasker(platform), platform, clock: masterOnlyClock).ForCall().ScrubText("Failed for /Date(0)/", values.Values));

        var extraPassClock = new ThresholdClock(masterReads + 2);
        var logger = new RecordingLogger();
        var result = new ErrorTextScrubber(new EventJsonMasker(platform), platform, logger: logger, clock: extraPassClock).ForCall().ScrubText("Failed for /Date(0)/", values);

        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, result);
        Assert.IsTrue(logger.Messages.Any(m => m.Contains("10 s", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task PayloadRedaction_logs_preserve_written_dates_across_two_endpoints()
    {
        var platform = new BillingPlatform();
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-a", MessageType.EventRequest, """{"Reference":"/Date(0)/"}"""));
        var msgB = Message("req-b", MessageType.EventRequest, """{"Reference":"/Date(1000)/"}""");
        msgB.EndpointId = "ErpEndpoint";
        msgB.To = "ErpEndpoint";
        await store.StoreMessage(msgB);

        var entry = new ManagementApi.EventLogEntry
        {
            From = "ErpEndpoint",
            To = EndpointId,
            EventType = nameof(TypedWebEvent),
            Text = "A:/Date(0)/ Aesc:\\/Date(0)\\/ B:/Date(1000)/ Besc:\\/Date(1000)\\/",
        };
        var redaction = new PayloadRedaction(new EventJsonMasker(platform), platform);

        await redaction.RedactAsync([(entry, EndpointId)], EndpointId, EventId, store);

        Assert.AreEqual("A:*** Aesc:*** B:*** Besc:***", entry.Text);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "error row before handoff row")]
    [DataRow(true, DisplayName = "handoff row before error row")]
    public async Task PayloadRedaction_preserves_error_priority_when_a_handoff_has_many_written_dates(bool handoffFirst)
    {
        var platform = new BillingPlatform();
        var store = new InMemoryMessageStore();
        var errorMessage = Message("req-err", MessageType.EventRequest, """{"Reference":"/Date(0)/"}""");
        errorMessage.EventId = "evt-error-priority";
        await store.StoreMessage(errorMessage);

        var dates = string.Join(",", Enumerable.Range(0, 150).Select(i => $"\"k{i}\":{{\"Stamp\":\"/Date({i * 1000})/\"}}"));
        var handoffMessage = Message("req-handoff", MessageType.EventRequest, $"{{\"Entries\":{{{dates}}}}}");
        handoffMessage.EventId = "evt-handoff-dates";
        await store.StoreMessage(handoffMessage);

        var errorEvent = new ManagementApi.Event
        {
            EndpointId = EndpointId,
            EventId = errorMessage.EventId,
            EventTypeId = nameof(TypedWebEvent),
            Reason = "Failed at /Date(0)/",
        };
        var handoffEvent = new ManagementApi.Event
        {
            EndpointId = EndpointId,
            EventId = handoffMessage.EventId,
            EventTypeId = nameof(TypedWebEvent),
            HandoffReason = "Handed off at /Date(0)/",
        };
        var events = handoffFirst ? new[] { handoffEvent, errorEvent } : [errorEvent, handoffEvent];
        var logger = new PayloadRedactionLogger();
        var redaction = new PayloadRedaction(new EventJsonMasker(platform), platform, logger: logger, clock: new SteppingClock());

        await redaction.RedactAsync(events, store);

        Assert.AreEqual("Failed at ***", errorEvent.Reason);
        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, handoffEvent.HandoffReason);
        Assert.AreEqual(1, logger.Messages.Count(m => m.Contains("10 s", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","Utc":"2026-09-21T09:45:12Z"}""", "Bad 2026-09-21T09:45:12Z value", "Bad *** value", DisplayName = "DateTime UTC bare")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","Offset":"2026-09-21T09:45:12+02:00"}""", "Bad 2026-09-21T09:45:12+02:00 value", "Bad *** value", DisplayName = "DateTime offset bare")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","IsoDateTime":"2026-09-21T09:45:12.000Z"}""", "Bare 2026-09-21T09:45:12.000Z and quoted \"2026-09-21T09:45:12Z\"", "Bare *** and quoted ***", DisplayName = "ISO datetime .000Z bare and previously hidden quoted")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","Midnight":"1985-04-15T00:00:00"}""", "Bad 1985-04-15T00:00:00 value", "Bad *** value", DisplayName = "DateTime midnight bare")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","Instant":"2026-09-21T09:45:12+02:00"}""", "Bad 2026-09-21T09:45:12+02:00 value", "Bad *** value", DisplayName = "DateTimeOffset bare")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","Day":"1985-04-15"}""", "Bad 1985-04-15 value", "Bad *** value", DisplayName = "DateOnly")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","IsoDateTime":"2026-09-21T09:45:12Z"}""", "Bad 2026-09-21T09:45:12Z value", "Bad *** value", DisplayName = "string ISO datetime bare")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","Reference":"/Date(0)/"}""", "Bare /Date(0)/ and escaped \\/Date(0)\\/", "Bare *** and escaped ***", DisplayName = "legacy date bare and escaped")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","Reference":"\/Date(0)\/"}""", "Bare /Date(0)/ and escaped \\/Date(0)\\/", "Bare *** and escaped ***", DisplayName = "escaped legacy date in payload")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","Prefix":"ACME/","Reference":"/Date(0)/"}""", "Overlapping ACME/Date(0)/ keeps master", "Overlapping ***Date(0)/ keeps master", DisplayName = "overlapping prefix keeps master")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","Prefix":"foobarbaz","MarkerTail":"***x"}""", "Sequential foobarbazx match", "Sequential *** match", DisplayName = "legacy sequential marker match preserved")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","Rate":0.00001}""", """{"amount":0.00001e3}""", """{"amount":0.00001e3}""", DisplayName = "sensitive 0.00001 keeps 0.00001e3 intact")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","HugeSci":1e40}""", """{"amount":21e40}""", """{"amount":21e40}""", DisplayName = "sensitive 1e40 keeps 21e40 intact")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","Entries":{"a":{"Stamp":"/Date(0)/","Note":"ok"}}}""", "Dict \\/Date(0)\\/ ok", "Dict *** ok", DisplayName = "nested dictionary date")]
    [DataRow("""{"CorrectableNote":"n","RecordKey":"k","Reference":"/Date(1000)/","Reference":"/Date(2000)/"}""", "Old /Date(1000)/ new /Date(2000)/", "Old /Date(1000)/ new ***", DisplayName = "duplicate key keeps last")]
    public async Task Approval_filing_replaces_written_dates_in_summary_reason_and_evidence(string payload, string text, string expected)
    {
        var (service, _) = await CreateApprovalServiceAsync(payload);

        var filing = await service.FileAsync(new ApprovalFiling(
            EndpointId: EndpointId, EventId: EventId, MessageId: "err-1",
            Fields: [new ApprovalFilingField("$.CorrectableNote", text, text, DateTime.UtcNow)],
            Summary: text, IdempotencyKey: Guid.NewGuid().ToString(),
            TenantId: "t", Caller: "agent", ClientId: "client-1", IsWorkload: false, RequestedBy: "agent"));

        Assert.AreEqual(ApprovalFilingOutcome.Filed, filing.Outcome, filing.Detail);
        Assert.AreEqual(expected, filing.Request!.Summary);
        Assert.AreEqual(expected, filing.Request.Fields.Single().Reason);
        Assert.AreEqual(expected, filing.Request.Fields.Single().EvidenceValue);
    }

    [TestMethod]
    public async Task Lone_surrogate_in_payload_keeps_scrubber_and_approval_filing_working()
    {
        const string payload = "{\"CorrectableNote\":\"n\",\"RecordKey\":\"k\",\"Reference\":\"\\uD800\"}";
        var platform = new BillingPlatform();
        var scrubber = new ErrorTextScrubber(new EventJsonMasker(platform), platform);
        var values = scrubber.SensitiveValues(new ErrorTextSubject(EndpointId, EventId, nameof(TypedWebEvent)), [Message("req-1", MessageType.EventRequest, payload)]);
        Assert.AreEqual("Failed on ***", scrubber.ScrubText("Failed on \uFFFD", values));

        var (service, _) = await CreateApprovalServiceAsync(payload);
        var filing = await service.FileAsync(new ApprovalFiling(
            EndpointId: EndpointId, EventId: EventId, MessageId: "err-1",
            Fields: [new ApprovalFilingField("$.CorrectableNote", "Failed on \uFFFD", "Failed on \uFFFD", DateTime.UtcNow)],
            Summary: "Failed on \uFFFD", IdempotencyKey: Guid.NewGuid().ToString(),
            TenantId: "t", Caller: "agent", ClientId: "client-1", IsWorkload: false, RequestedBy: "agent"));

        Assert.AreEqual(ApprovalFilingOutcome.Filed, filing.Outcome, filing.Detail);
        Assert.AreEqual("Failed on ***", filing.Request!.Summary);
        Assert.AreEqual("Failed on ***", filing.Request.Fields.Single().Reason);
        Assert.AreEqual("Failed on ***", filing.Request.Fields.Single().EvidenceValue);
    }

    [TestMethod]
    [DataRow("""{"CorrectableNote":"n","Utc":"2026-09-21T09:45:12Z""", DisplayName = "malformed json")]
    [DataRow("""{"CorrectableNote":"n","Utc":"2026-09-21T09:45:12Z"} trailing""", DisplayName = "trailing json")]
    [DataRow("""{"CorrectableNote":"n","Reference":"/Date(253402300800000)/"}""", DisplayName = "out-of-range legacy date")]
    public async Task Approval_filing_refuses_when_payload_cannot_be_checked(string payload)
    {
        var (service, _) = await CreateApprovalServiceAsync(payload);

        var filing = await service.FileAsync(new ApprovalFiling(
            EndpointId: EndpointId, EventId: EventId, MessageId: "err-1",
            Fields: [new ApprovalFilingField("$.CorrectableNote", "Fix note", null, null)],
            Summary: "Fix note", IdempotencyKey: Guid.NewGuid().ToString(),
            TenantId: "t", Caller: "agent", ClientId: "client-1", IsWorkload: false, RequestedBy: "agent"));

        Assert.AreEqual(ApprovalFilingOutcome.Invalid, filing.Outcome);
    }

    [TestMethod]
    public async Task Random_texts_equal_real_master_path_with_only_date_spellings_replaced_further()
    {
        var rng = new Random(60110);
        var platform = new BillingPlatform();
        var masker = new EventJsonMasker(platform);
        var scrubber = new ErrorTextScrubber(masker, platform, clock: new StoppedClock());
        var subject = new ErrorTextSubject(EndpointId, EventId, nameof(TypedWebEvent));
        string[] prefixes = ["ACME/", "foobarbaz", "bar", "0", "1"];
        string[] tails = ["***x", "baz", "Date(0)"];
        string[] refs = ["/Date(0)/", "/Date(1000)/", "2026-09-21T09:45:12Z", "2026-09-21T09:45:12.000Z", "plain"];
        string[] rates = ["0.00001", "19.90", "1e40", "1E-30"];
        string[] tokens = ["ACME/", "/Date(0)/", "\\/Date(0)\\/", "Date(0)/", "foobarbazx", "***x",
            "0.00001e3", "21e40", "19.90", "2026-09-21T09:45:12Z", "\"2026-09-21T09:45:12Z\"",
            "2026-09-21T09:45:12.000Z", "{\"amount\":0.00001e3}", "{\"apiKey\":\"k-1\",\"when\":\"/Date(0)/\"}",
            "C:\\src\\A.cs ", " ", "-", ":"];

        for (var i = 0; i < 400; i++)
        {
            var refVal = refs[rng.Next(refs.Length)];
            var payload = $"{{\"CorrectableNote\":\"n\",\"RecordKey\":\"k\","
                + $"\"Prefix\":{JsonConvert.SerializeObject(prefixes[rng.Next(prefixes.Length)])},"
                + $"\"MarkerTail\":{JsonConvert.SerializeObject(tails[rng.Next(tails.Length)])},"
                + $"\"Reference\":{JsonConvert.SerializeObject(refVal)},"
                + $"\"Rate\":{rates[rng.Next(rates.Length)]}}}";
            var text = string.Concat(Enumerable.Range(0, rng.Next(2, 7)).Select(_ => tokens[rng.Next(tokens.Length)]));
            if (string.IsNullOrWhiteSpace(text)) continue;

            // Independent date post-pass expectation (does not call WrittenDateScrubber)
            static string? ApplyExpectedDate(string? s, string candidate)
            {
                if (string.IsNullOrWhiteSpace(s) || candidate == "plain" || s == ErrorTextScrubber.UnverifiedMarker) return s;
                s = s.Replace(candidate, EventJsonMasker.DefaultRedactToken, StringComparison.Ordinal);
                return candidate.Contains('/', StringComparison.Ordinal)
                    ? s.Replace(candidate.Replace("/", "\\/", StringComparison.Ordinal), EventJsonMasker.DefaultRedactToken, StringComparison.Ordinal) : s;
            }

            // 1) WebApp: REAL master ErrorTextScrubber path (plain HashSet without dates) vs full ScrubValues path
            Assert.IsTrue(masker.TryCollectSensitiveValues(nameof(TypedWebEvent), payload, out var rawCollected));
            var masterValues = new HashSet<string>(rawCollected, StringComparer.Ordinal);
            var masterWeb = scrubber.ScrubText(text, masterValues);
            var newValues = scrubber.SensitiveValues(subject, [Message("req-1", MessageType.EventRequest, payload)]);
            var newWeb = scrubber.ScrubText(text, newValues);

            Assert.AreEqual(ApplyExpectedDate(masterWeb, refVal), newWeb, $"WebApp case {i}\npayload={payload}\ntext={text}");

            // 2) Approvals: REAL master ApprovalText.Scrub vs real ApprovalRequestService.FileAsync (sampled 40 cases)
            if (i < 40 && ApprovalText.Check("summary", text.Trim(), ApprovalText.MaxSummaryLength) is null)
            {
                var masterApproval = ApprovalText.Scrub(text.Trim(), rawCollected, ApprovalText.MaxSummaryLength);
                var (service, _) = await CreateApprovalServiceAsync(payload);
                var filing = await service.FileAsync(new ApprovalFiling(
                    EndpointId: EndpointId, EventId: EventId, MessageId: "err-1",
                    Fields: [new ApprovalFilingField("$.CorrectableNote", "reason", null, null)],
                    Summary: text.Trim(), IdempotencyKey: Guid.NewGuid().ToString(),
                    TenantId: "t", Caller: "agent", ClientId: "client-1", IsWorkload: false, RequestedBy: "agent"));
                Assert.AreEqual(ApprovalFilingOutcome.Filed, filing.Outcome, filing.Detail);
                Assert.AreEqual(ApplyExpectedDate(masterApproval, refVal), filing.Request!.Summary, $"Approval case {i}\npayload={payload}\ntext={text}");
            }
        }
    }

    private sealed class StoppedClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    private sealed class ThresholdClock(int expireAtRead) : TimeProvider
    {
        public int Reads { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ++Reads >= expireAtRead ? 20 * TimeSpan.TicksPerSecond : 0;
    }

    private sealed class SteppingClock : TimeProvider
    {
        private int _reads;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => (long)(++_reads / 10.0 * TimeSpan.TicksPerSecond);
    }

    private sealed class PayloadRedactionLogger : ILogger<PayloadRedaction>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private static async Task<(ApprovalRequestService Service, InMemoryMessageStore Store)> CreateApprovalServiceAsync(string payload)
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, payload));
        var error = Message("err-1", MessageType.ErrorResponse, payload, parentId: "req-1", errorText: "failed");
        await store.StoreMessage(error);
        var row = new UnresolvedEvent
        {
            EventId = error.EventId,
            SessionId = error.SessionId,
            EndpointId = error.EndpointId,
            LastMessageId = error.MessageId,
            ParentMessageId = error.ParentMessageId,
            OriginatingMessageId = error.OriginatingMessageId,
            EventTypeId = error.EventTypeId,
            From = error.From,
            To = error.To,
            MessageType = error.MessageType,
            ResolutionStatus = ResolutionStatus.Failed,
            EnqueuedTimeUtc = error.EnqueuedTimeUtc,
            UpdatedAt = error.EnqueuedTimeUtc,
            MessageContent = error.MessageContent,
        };
        Assert.IsTrue(await store.UploadFailedMessage(error.EventId, error.SessionId!, error.EndpointId!, row));

        await store.SetEndpointMetadata(new EndpointMetadata
        {
            EndpointId = EndpointId,
            RecordBindings = [new RecordBinding { EventTypeId = nameof(TypedWebEvent), PayloadPath = "$.RecordKey", Entity = "Invoice" }],
            CorrectionSettings = [new CorrectionSetting { EventTypeId = nameof(TypedWebEvent), PayloadPath = "$.CorrectableNote", EvidenceRecordPath = "$.RecordKey", EvidenceField = "Status" }],
        });

        var platform = new BillingPlatform();
        var manager = new StubManagerClient();
        var coordinator = new OperatorCommandCoordinator(
            store, manager, new AllowAllAuthorizationService(), new NoOpAuditLogService(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() }, platform, NullLogger<OperatorCommandCoordinator>.Instance);
        var service = new ApprovalRequestService(
            [store], store, store, coordinator,
            new OperatorOperationJournal([store], store, manager, NullLogger<OperatorOperationJournal>.Instance),
            platform, new EventJsonMasker(platform), new NoOpAuditLogService(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new NoOpApprovalNotifier(), NullLogger<ApprovalRequestService>.Instance);
        return (service, store);
    }

    private static MessageEntity Message(string id, MessageType type, string payload, string? parentId = null, string? errorText = null) => new()
    {
        EventId = EventId,
        MessageId = id,
        EndpointId = EndpointId,
        SessionId = SessionId,
        MessageType = type,
        EnqueuedTimeUtc = new DateTime(2026, 9, 21, 10, 0, 0, DateTimeKind.Utc),
        EventTypeId = nameof(TypedWebEvent),
        From = type == MessageType.EventRequest ? "CrmEndpoint" : EndpointId,
        To = type == MessageType.EventRequest ? EndpointId : CoreConstants.ResolverId,
        ParentMessageId = parentId ?? CoreConstants.Self,
        OriginatingMessageId = type == MessageType.EventRequest ? CoreConstants.Self : "req-1",
        MessageContent = new MessageContent
        {
            EventContent = new EventContent { EventTypeId = nameof(TypedWebEvent), EventJson = payload },
            ErrorContent = errorText is null ? null : new ErrorContent { ErrorType = "TestException", ErrorText = errorText },
        },
    };

    private sealed class AllowAllAuthorizationService : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(true);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(false);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess { SiteRole = AccessRole.Owner, IsPiiReader = false });
        public string? GetCurrentUserName() => "test-user";
    }

    private sealed class StubManagerClient : IManagerClient, IManagerCommandClient
    {
        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson) => Task.CompletedTask;
        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson, string? messageId) => Task.CompletedTask;
        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId) => Task.CompletedTask;
        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId, string? messageId) => Task.CompletedTask;
    }

    private sealed class NoOpAuditLogService : IAuditLogService
    {
        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoOpApprovalNotifier : IApprovalNotifier
    {
        public Task NotifyAsync(ApprovalRequest request, HttpRequest? httpRequest, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
