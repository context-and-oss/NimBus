#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.Core.Messages.PII;
using NimBus.Extensions.IntegrationIntelligence.Evidence;
using NimBus.Extensions.IntegrationIntelligence.Storage;
using NimBus.MessageStore;
using NimBus.Shared;

namespace NimBus.Extensions.IntegrationIntelligence.Tests;

[TestClass]
public sealed class WrittenDateRedactionTests
{
    public sealed class TypedEvidenceEvent : Event
    {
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

    private sealed class EvidenceEndpoint : Core.Endpoints.Endpoint
    {
        public EvidenceEndpoint() => Consumes<TypedEvidenceEvent>();
    }

    private sealed class EvidencePlatform : Core.Platform
    {
        public EvidencePlatform() => AddEndpoint(new EvidenceEndpoint());
    }

    private static (ServiceFixture Fixture, MessageEntity Target, FailureClassificationRecorder Recorder, InMemoryClassificationStore Store) CreateFixture(
        string payload, string errorText, string? deadLetter = null, string? trace = null)
    {
        var store = new InMemoryClassificationStore();
        var fixture = new ServiceFixture(store, new EventJsonMasker(new EvidencePlatform()));
        fixture.Options.IncludeStackTrace = trace is not null;
        fixture.Options.Data.IncludeRecentFailureHistory = false;
        var target = fixture.Source.Message;
        target.EventTypeId = nameof(TypedEvidenceEvent);
        target.DeadLetterReason = deadLetter;
        target.MessageContent = new MessageContent
        {
            EventContent = new EventContent { EventTypeId = nameof(TypedEvidenceEvent), EventJson = payload },
            ErrorContent = new ErrorContent
            {
                ErrorType = "ValidationException",
                ErrorText = errorText,
                ExceptionStackTrace = trace,
            },
        };
        var recorder = new FailureClassificationRecorder(fixture.Options, fixture.Host, store, fixture.Evidence, fixture.Messages);
        return (fixture, target, recorder, store);
    }

    private static FailureClassificationRecording Recording(string rationale) => new()
    {
        EndpointId = "endpoint",
        EventId = "event",
        MessageId = "failure",
        IdempotencyKey = Guid.NewGuid().ToString("D"),
        QuestionSetVersion = FailureClassificationQuestionSet.Version,
        Category = "business_rule",
        CategoryConfidence = 0.9,
        RetryLikelihood = 0.1,
        ChangeRequiredLikelihood = 0.9,
        ExternalDependencyLikelihood = 0.2,
        FaultOrigin = "source_data",
        FaultOriginConfidence = 0.8,
        Rationale = rationale,
    };

    [TestMethod]
    [DataRow("""{"Utc":"2026-09-21T09:45:12Z"}""", "Bad 2026-09-21T09:45:12Z value", "Bad *** value", DisplayName = "DateTime UTC bare")]
    [DataRow("""{"Offset":"2026-09-21T09:45:12+02:00"}""", "Bad 2026-09-21T09:45:12+02:00 value", "Bad *** value", DisplayName = "DateTime offset bare")]
    [DataRow("""{"IsoDateTime":"2026-09-21T09:45:12.000Z"}""", "Bare 2026-09-21T09:45:12.000Z and quoted \"2026-09-21T09:45:12Z\"", "Bare *** and quoted ***", DisplayName = "ISO datetime .000Z bare and previously hidden quoted")]
    [DataRow("""{"Midnight":"1985-04-15T00:00:00"}""", "Bad 1985-04-15T00:00:00 value", "Bad *** value", DisplayName = "DateTime midnight bare")]
    [DataRow("""{"Instant":"2026-09-21T09:45:12+02:00"}""", "Bad 2026-09-21T09:45:12+02:00 value", "Bad *** value", DisplayName = "DateTimeOffset bare")]
    [DataRow("""{"Day":"1985-04-15","IsoDate":"1985-04-15"}""", "Bad 1985-04-15 value", "Bad *** value", DisplayName = "DateOnly and ISO date")]
    [DataRow("""{"IsoDateTime":"2026-09-21T09:45:12Z"}""", "Bad 2026-09-21T09:45:12Z value", "Bad *** value", DisplayName = "string ISO datetime bare")]
    [DataRow("""{"Reference":"/Date(0)/"}""", "Bare /Date(0)/ and escaped \\/Date(0)\\/", "Bare *** and escaped ***", DisplayName = "legacy date bare and both slashes escaped")]
    [DataRow("""{"Reference":"\/Date(0)\/"}""", "Bare /Date(0)/ and escaped \\/Date(0)\\/", "Bare *** and escaped ***", DisplayName = "escaped legacy date in payload")]
    [DataRow("""{"Prefix":"ACME/","Reference":"/Date(0)/"}""", "Overlapping ACME/Date(0)/ keeps master", "Overlapping ***Date(0)/ keeps master", DisplayName = "overlapping prefix keeps what master hid")]
    [DataRow("""{"Prefix":"foobarbaz","MarkerTail":"***x"}""", "Sequential foobarbazx match", "Sequential *** match", DisplayName = "legacy sequential marker match preserved")]
    [DataRow("""{"Entries":{"a":{"Stamp":"/Date(0)/","Note":"ok"}}}""", "Dict \\/Date(0)\\/ ok", "Dict *** ok", DisplayName = "nested dictionary date")]
    [DataRow("""{"Reference":"/Date(1000)/","Reference":"/Date(2000)/"}""", "Old /Date(1000)/ new /Date(2000)/", "Old /Date(1000)/ new ***", DisplayName = "duplicate key keeps last")]
    public async Task Evidence_and_recorded_rationale_replace_written_dates_after_master_pass(string payload, string text, string expected)
    {
        var trace = $"   at Adapter.Handle({text}) in Handler.cs:line 10";
        var (fixture, target, recorder, store) = CreateFixture(payload, text, deadLetter: text, trace: trace);

        var evidence = (await fixture.Evidence.BuildAsync("event", "failure"))!;
        var (recorded, _) = await recorder.RecordAsync(Recording(text), default);
        var stored = (await store.GetLatestAsync("failure"))!;

        Assert.AreEqual(expected, evidence.Exception.Message);
        Assert.AreEqual(expected, evidence.DeadLetterReason);
        Assert.AreEqual($"   at Adapter.Handle({expected}) in Handler.cs:line 10", evidence.StackTrace);
        Assert.AreEqual(expected, fixture.Evidence.ScrubAgentText(target, text, 500));
        Assert.AreEqual(expected, recorded.Rationale);
        Assert.AreEqual(expected, stored.Rationale);
    }

    [TestMethod]
    [DataRow("""{"Rate":0.00001}""", """{"amount":0.00001e3}""", DisplayName = "sensitive 0.00001 keeps 0.00001e3 readable")]
    [DataRow("""{"HugeSci":1e40}""", """{"amount":21e40}""", DisplayName = "sensitive 1e40 keeps 21e40 readable")]
    [DataRow("""{"Rate":1E-30}""", """{"amount":0}""", DisplayName = "sensitive 1E-30 keeps 0 readable")]
    public async Task Numbers_stay_unchanged_and_innocent_embedded_json_stays_readable(string payload, string embeddedJson)
    {
        var (fixture, _, recorder, _) = CreateFixture(payload, embeddedJson);

        var evidence = (await fixture.Evidence.BuildAsync("event", "failure"))!;
        var (recorded, _) = await recorder.RecordAsync(Recording(embeddedJson), default);

        Assert.IsNotNull(evidence.Exception.Message);
        Assert.AreEqual(embeddedJson, recorded.Rationale);
    }

    [TestMethod]
    public async Task Second_look_failures_return_empty_and_keep_master_behavior()
    {
        // Lone surrogate in value or name, and non-strict single-quoted JSON
        var masker = new EventJsonMasker(new EvidencePlatform());
        Assert.IsTrue(masker.TryCollectSensitiveValues(nameof(TypedEvidenceEvent), "{'Utc':'2026-09-21T09:45:12Z'}", out var singleQuoted));
        Assert.HasCount(0, WrittenDateScrubber.Collect("{'Utc':'2026-09-21T09:45:12Z'}", singleQuoted));

        const string surrogatePayload = "{\"Reference\":\"\\uD800\"}";
        var (fixture, _, recorder, _) = CreateFixture(surrogatePayload, "Failed on value \uFFFD");
        var evidence = (await fixture.Evidence.BuildAsync("event", "failure"))!;
        var (recorded, _) = await recorder.RecordAsync(Recording("Failed on value \uFFFD"), default);
        Assert.AreEqual("Failed on value ***", evidence.Exception.Message);
        Assert.AreEqual("Failed on value ***", recorded.Rationale);

        const string surrogateNamePayload = "{\"\\uD800\":1,\"Utc\":\"2026-09-21T09:45:12Z\"}";
        Assert.IsTrue(masker.TryCollectSensitiveValues(nameof(TypedEvidenceEvent), surrogateNamePayload, out var nameCollected));
        Assert.HasCount(0, WrittenDateScrubber.Collect(surrogateNamePayload, nameCollected));
    }

    [TestMethod]
    [DataRow("""{"Utc":"2026-09-21T09:45:12Z""", DisplayName = "malformed json")]
    [DataRow("""{"Utc":"2026-09-21T09:45:12Z"} trailing""", DisplayName = "trailing json")]
    [DataRow("""{"Reference":"/Date(253402300800000)/"}""", DisplayName = "out-of-range legacy date")]
    public async Task Withheld_null_results_stay_null(string payload)
    {
        var (fixture, target, _, _) = CreateFixture(payload, "Failed 2026-09-21T09:45:12Z", deadLetter: "Dead", trace: "   at A.B() in A.cs:line 1");

        var evidence = (await fixture.Evidence.BuildAsync("event", "failure"))!;

        Assert.IsNull(evidence.Exception.Message);
        Assert.IsNull(evidence.DeadLetterReason);
        Assert.IsNull(evidence.StackTrace);
        Assert.IsNull(fixture.Evidence.ScrubAgentText(target, "Failed", 200));
    }

    [TestMethod]
    public async Task Bound_omission_decision_uses_original_lengths_before_date_post_pass()
    {
        const string payload = """{"Utc":"2026-09-21T09:45:12Z","Prefix":"keep"}""";
        var errorText = $"Failed at 2026-09-21T09:45:12Z for invoice {new string('x', 720)}";
        var (measure, _, _, _) = CreateFixture(payload, errorText);
        measure.Options.IncludeEventPayload = true;
        measure.Options.MaximumStateCharacters = 100_000;
        var full = (await measure.Evidence.BuildAsync("event", "failure"))!;
        Assert.IsNotNull(full.EventPayloadJson);

        // Compute serialized length as in 6.0.0 (before replacing the 20-char date with 3-char "***" -> +17 chars)
        var postPassLen = System.Text.Json.JsonSerializer.Serialize(OutboundFailureState.Create(full)).Length;
        var masterLen = postPassLen + ("2026-09-21T09:45:12Z".Length - EventJsonMasker.DefaultRedactToken.Length);

        // Pick a supported budget (>= 1000) strictly between postPassLen and masterLen: 6.0.0 omits EventPayloadJson, so we must too.
        var (bounded, _, _, _) = CreateFixture(payload, errorText);
        bounded.Options.IncludeEventPayload = true;
        bounded.Options.MaximumStateCharacters = postPassLen + 5;
        Assert.IsTrue(bounded.Options.MaximumStateCharacters >= 1000 && bounded.Options.MaximumStateCharacters < masterLen);

        var evidence = (await bounded.Evidence.BuildAsync("event", "failure"))!;

        Assert.IsNull(evidence.EventPayloadJson);
        Assert.AreEqual($"Failed at *** for invoice {new string('x', 720)}", evidence.Exception.Message);
    }

    [TestMethod]
    public void Random_texts_equal_master_result_with_only_date_spellings_replaced_further()
    {
        var rng = new Random(60109);
        var masker = new EventJsonMasker(new EvidencePlatform());
        var fixture = new ServiceFixture(masker: masker);
        string[] prefixes = ["ACME/", "foobarbaz", "bar", "0", "1"];
        string[] tails = ["***x", "baz", "Date(0)"];
        string[] refs = ["/Date(0)/", "/Date(1000)/", "2026-09-21T09:45:12Z", "2026-09-21T09:45:12.000Z", "plain"];
        string[] prices = ["19.90", "0.00001", "1e40", "1E-30"];
        string[] tokens = ["ACME/", "/Date(0)/", "\\/Date(0)\\/", "Date(0)/", "foobarbazx", "***x",
            "0.00001e3", "21e40", "19.90", "19.9", "2026-09-21T09:45:12Z", "\"2026-09-21T09:45:12Z\"",
            "2026-09-21T09:45:12.000Z", "plain", " ", "-", ":"];

        for (var i = 0; i < 400; i++)
        {
            var refVal = refs[rng.Next(refs.Length)];
            var payload = $"{{\"Prefix\":{JsonConvert.SerializeObject(prefixes[rng.Next(prefixes.Length)])},"
                + $"\"MarkerTail\":{JsonConvert.SerializeObject(tails[rng.Next(tails.Length)])},"
                + $"\"Reference\":{JsonConvert.SerializeObject(refVal)},"
                + $"\"Price\":{prices[rng.Next(prices.Length)]}}}";
            var text = string.Concat(Enumerable.Range(0, rng.Next(2, 8)).Select(_ => tokens[rng.Next(tokens.Length)]));
            if (string.IsNullOrWhiteSpace(text)) continue;

            // Real master collector (untouched) + master literal replace
            Assert.IsTrue(masker.TryCollectSensitiveValues(nameof(TypedEvidenceEvent), payload, out var collected));
            var masterOut = text;
            foreach (var v in collected.Where(v => !string.IsNullOrWhiteSpace(v)).OrderByDescending(v => v.Length))
                masterOut = masterOut.Replace(v, EventJsonMasker.DefaultRedactToken, StringComparison.Ordinal);
            masterOut = IntelligenceDataRedactor.ScrubText(masterOut, 5000);

            // Independent expectation (does not call WrittenDateScrubber)
            var expected = masterOut;
            if (expected is not null && refVal != "plain")
            {
                expected = expected.Replace(refVal, EventJsonMasker.DefaultRedactToken, StringComparison.Ordinal);
                if (refVal.Contains('/', StringComparison.Ordinal))
                    expected = expected.Replace(refVal.Replace("/", "\\/", StringComparison.Ordinal), EventJsonMasker.DefaultRedactToken, StringComparison.Ordinal);
            }

            var target = new MessageEntity
            {
                EventTypeId = nameof(TypedEvidenceEvent),
                MessageContent = new MessageContent { EventContent = new EventContent { EventTypeId = nameof(TypedEvidenceEvent), EventJson = payload } },
            };
            var actual = fixture.Evidence.ScrubAgentText(target, text, 5000);

            Assert.AreEqual(expected, actual, $"Case {i}\npayload={payload}\ntext={text}");
        }
    }
}
