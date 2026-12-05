#pragma warning disable CA1707, CA2007

using System.Text;
using Azure.Core;
using CrmErpDemo.Contracts.LoadTest;
using CrmErpDemo.LoadTest.Analysis;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Injection;
using CrmErpDemo.LoadTest.Observation;
using CrmErpDemo.LoadTest.Pipeline;
using CrmErpDemo.LoadTest.Reporting;
using CrmErpDemo.LoadTest.Targets;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;

namespace CrmErpDemo.LoadTest.Tests;

[TestClass]
public sealed class PipelineRecorderTests
{
    private static readonly DateTimeOffset Sent = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void A_handled_message_is_counted_once_with_its_latency()
    {
        var recorder = new PipelineRecorder("r1", () => Sent.AddMilliseconds(80));

        recorder.OnHandled(Message(7, "s0", 1));

        Assert.AreEqual(1, recorder.Handled);
        Assert.AreEqual(80, recorder.Latencies()[7]);
        Assert.AreEqual(new PipelineResult(1, 0, 0, 0, 1, []), recorder.Result() with { Examples = [] });
    }

    [TestMethod]
    public void A_second_delivery_of_a_message_is_a_duplicate_and_keeps_the_first_latency()
    {
        var now = Sent.AddMilliseconds(50);
        var recorder = new PipelineRecorder("r1", () => now);
        recorder.OnHandled(Message(3, "s0", 1));
        now = Sent.AddSeconds(30);

        recorder.OnHandled(Message(3, "s0", 1));

        var result = recorder.Result();
        Assert.AreEqual(1, result.Handled);
        Assert.AreEqual(1, result.Duplicates);
        Assert.AreEqual(0, result.OutOfOrder, "A repeat is not an ordering fault.");
        Assert.AreEqual(50, recorder.Latencies()[3]);
        StringAssert.Contains(result.Examples.Single(), "message 3", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_message_handled_after_a_later_one_of_its_session_is_out_of_order()
    {
        var recorder = new PipelineRecorder("r1", () => Sent);
        recorder.OnHandled(Message(0, "s0", 1));
        recorder.OnHandled(Message(2, "s0", 3));

        recorder.OnHandled(Message(1, "s0", 2));
        recorder.OnHandled(Message(5, "s1", 1));

        var result = recorder.Result();
        Assert.AreEqual(4, result.Handled);
        Assert.AreEqual(1, result.OutOfOrder);
        Assert.AreEqual(2, result.Sessions);
        StringAssert.Contains(result.Examples.Single(), "message 2 was handled after message 3", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_message_of_another_run_is_set_aside()
    {
        var recorder = new PipelineRecorder("r1", () => Sent);

        recorder.OnHandled(Message(0, "s0", 1, runId: "earlier"));

        Assert.AreEqual(new PipelineResult(0, 0, 0, 1, 0, []), recorder.Result() with { Examples = [] });
    }

    private static LoadTestMessage Message(long sequence, string session, long sessionSequence, string runId = "r1") => new()
    {
        RunId = runId, Sequence = sequence, SessionKey = session, SessionSequence = sessionSequence, SentAtUtc = Sent,
    };
}

[TestClass]
public sealed class PipelineInjectorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task By_default_every_message_has_a_session_of_its_own()
    {
        var transport = await Started();
        using var injector = Injector(transport, PipelineOptions.Default, new RequestLog());

        await Task.WhenAll(Enumerable.Range(0, 5).Select(i => injector.Fire(Slot(i), CancellationToken.None)));

        Assert.HasCount(5, transport.Published.Select(m => m.SessionKey).Distinct().ToList());
        Assert.IsTrue(transport.Published.All(m => m.SessionSequence == 1 && m.RunId == "r1" && m.SentAtUtc == Now));
    }

    [TestMethod]
    public async Task With_a_fixed_number_of_sessions_the_messages_rotate_over_them_and_count_up_within_each()
    {
        var transport = await Started();
        using var injector = Injector(transport, PipelineOptions.Default with { Sessions = 3 }, new RequestLog());

        for (var i = 0; i < 7; i++) await injector.Fire(Slot(i), CancellationToken.None);

        CollectionAssert.AreEqual(
            new[] { "lt-r1-s0", "lt-r1-s1", "lt-r1-s2", "lt-r1-s0", "lt-r1-s1", "lt-r1-s2", "lt-r1-s0" },
            transport.Published.Select(m => m.SessionKey).ToArray());
        CollectionAssert.AreEqual(new long[] { 1, 1, 1, 2, 2, 2, 3 }, transport.Published.Select(m => m.SessionSequence).ToArray());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task One_session_is_published_in_fire_order_even_when_an_earlier_publish_is_slow()
    {
        // The first publish of the session takes longest. Sent side by side, the later ones would
        // reach the broker first and the sink would see the session out of order.
        var transport = new FakePipelineTransport
        {
            PublishDelay = message => TimeSpan.FromMilliseconds(message.SessionSequence == 1 ? 150 : 0),
        };
        await transport.StartAsync(PipelineOptions.Default, (_, _) => Task.CompletedTask, CancellationToken.None);
        using var injector = Injector(transport, PipelineOptions.Default with { Sessions = 2 }, new RequestLog());

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => injector.Fire(Slot(i), CancellationToken.None)).ToList());

        foreach (var session in transport.Published.GroupBy(m => m.SessionKey))
            CollectionAssert.AreEqual(new long[] { 1, 2, 3, 4 }, session.Select(m => m.SessionSequence).ToArray(), session.Key);
    }

    [TestMethod]
    [DataRow(1024)]
    [DataRow(64 * 1024)]
    public async Task A_message_is_padded_to_the_payload_size(int payloadBytes)
    {
        var transport = await Started();
        using var injector = Injector(transport, PipelineOptions.Default with { PayloadBytes = payloadBytes }, new RequestLog());

        await injector.Fire(Slot(12), CancellationToken.None);

        var bytes = Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(transport.Published.Single()));
        Assert.IsLessThan(64, Math.Abs(bytes - payloadBytes), $"serialized to {bytes} bytes");
    }

    [TestMethod]
    public async Task A_step_that_sets_its_own_payload_size_overrides_the_runs()
    {
        var transport = await Started();
        using var injector = new PipelineInjector(
            transport, "r1", PipelineOptions.Default, new Dictionary<int, int> { [1] = 4096 },
            new ManualClock(), new RequestLog(), () => Now, 8, TimeSpan.FromSeconds(30));

        await injector.Fire(new SendSlot(0, 0, default, default), CancellationToken.None);
        await injector.Fire(new SendSlot(1, 1, default, default), CancellationToken.None);

        Assert.IsNull(transport.Published[0].Padding);
        Assert.IsGreaterThan(3500, transport.Published[1].Padding!.Length);
    }

    [TestMethod]
    public async Task A_publish_that_fails_is_a_failed_request_with_its_reason()
    {
        var transport = new FakePipelineTransport { PublishError = "The messaging entity could not be found.\nTrackingId: 1" };
        var log = new RequestLog();
        using var injector = Injector(transport, PipelineOptions.Default, log);

        await injector.Fire(Slot(0), CancellationToken.None);

        Assert.AreEqual(1, log.Failed);
        Assert.AreEqual("InvalidOperationException: The messaging entity could not be found.", log.Errors.Keys.Single());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task A_publish_that_waited_out_its_time_behind_its_session_gives_up_without_a_fresh_timeout()
    {
        // One session, each publish taking 300 ms, and 400 ms for a publish to get going. The third
        // would start at 600 ms. Without a deadline from when it was issued it would wait as long as
        // the queue ahead of it took and then start a new 400 ms of its own.
        var transport = new FakePipelineTransport { PublishDelay = _ => TimeSpan.FromMilliseconds(300) };
        await transport.StartAsync(PipelineOptions.Default, (_, _) => Task.CompletedTask, CancellationToken.None);
        var log = new RequestLog();
        using var injector = new PipelineInjector(
            transport, "r1", PipelineOptions.Default with { Sessions = 1 }, new Dictionary<int, int>(),
            new StopwatchClock(), log, () => Now, 8, TimeSpan.FromMilliseconds(400));

        await Task.WhenAll(Enumerable.Range(0, 3).Select(i => injector.Fire(Slot(i), CancellationToken.None)).ToList());

        CollectionAssert.AreEqual(new long[] { 0, 1 }, transport.Published.Select(m => m.Sequence).ToArray());
        var failed = log.Records.Single(r => !r.Accepted);
        Assert.AreEqual(2, failed.Sequence);
        StringAssert.Contains(failed.Error, "earlier publishes of its session", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Options_outside_what_the_path_can_run_are_refused()
    {
        PipelineOptions.Default.Validate();
        Assert.Throws<LoadTestException>(() => (PipelineOptions.Default with { PayloadBytes = 300 * 1024 }).Validate());
        Assert.Throws<LoadTestException>(() => (PipelineOptions.Default with { SinkSessions = 0 }).Validate());
        Assert.Throws<LoadTestException>(() => (PipelineOptions.Default with { Sessions = -1 }).Validate());
    }

    private static async Task<FakePipelineTransport> Started()
    {
        var transport = new FakePipelineTransport();
        await transport.StartAsync(PipelineOptions.Default, (_, _) => Task.CompletedTask, CancellationToken.None);
        return transport;
    }

    private static PipelineInjector Injector(FakePipelineTransport transport, PipelineOptions options, RequestLog log) =>
        new(transport, "r1", options, new Dictionary<int, int>(), new ManualClock(), log, () => Now, 8, TimeSpan.FromSeconds(30));

    private static SendSlot Slot(long sequence) => new(sequence, 0, default, default);
}

[TestClass]
public sealed class KeyedSendOrderTests
{
    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Units_of_one_key_run_one_after_another_and_a_failure_does_not_stop_the_next()
    {
        var order = new KeyedSendOrder();
        var ran = new List<int>();
        var gate = new TaskCompletionSource();

        var first = order.Enqueue("a", async () =>
        {
            await gate.Task;
            lock (ran) ran.Add(1);
            throw new InvalidOperationException("the first unit failed");
        });
        var second = order.Enqueue("a", () =>
        {
            lock (ran) ran.Add(2);
            return Task.CompletedTask;
        });
        var other = order.Enqueue("b", () =>
        {
            lock (ran) ran.Add(3);
            return Task.CompletedTask;
        });

        await other;
        CollectionAssert.AreEqual(new[] { 3 }, ran, "Another key does not wait.");
        gate.SetResult();
        await second;
        CollectionAssert.AreEqual(new[] { 3, 1, 2 }, ran);
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
    }
}

[TestClass]
public sealed class PipelineCheckTests
{
    [TestMethod]
    public void A_clean_pipeline_run_passes_and_has_no_account_or_outbox_checks()
    {
        var checks = CorrectnessChecks.Evaluate(Input(new PipelineResult(100, 0, 0, 0, 100, [])));

        Assert.IsTrue(checks.All(c => c.Passed), string.Join("; ", checks.Where(c => !c.Passed).Select(c => c.Name)));
        CollectionAssert.AreEqual(
            new[]
            {
                "the broker accepted publishes", "drained", "every published message was handled", "no message was handled twice",
                "every session was handled in order", "no dead-lettered messages", "no Failed messages",
            },
            checks.Select(c => c.Name).ToArray());
    }

    [TestMethod]
    public void A_lost_a_repeated_and_an_overtaken_message_each_fail_their_own_check()
    {
        var lost = CorrectnessChecks.Evaluate(Input(new PipelineResult(99, 0, 0, 0, 99, [])));
        var repeated = CorrectnessChecks.Evaluate(Input(new PipelineResult(100, 2, 0, 0, 100, ["message 4 of session s was handled again"])));
        var overtaken = CorrectnessChecks.Evaluate(Input(new PipelineResult(100, 0, 1, 0, 4, ["session s: message 2 was handled after message 3"])));

        Assert.IsFalse(lost.Single(c => c.Name == "every published message was handled").Passed);
        var twice = repeated.Single(c => c.Name == "no message was handled twice");
        Assert.IsFalse(twice.Passed);
        StringAssert.Contains(twice.Detail, "message 4", StringComparison.Ordinal);
        var order = overtaken.Single(c => c.Name == "every session was handled in order");
        Assert.IsFalse(order.Passed);
        StringAssert.Contains(order.Detail, "message 2 was handled after message 3", StringComparison.Ordinal);
        Assert.IsTrue(overtaken.Single(c => c.Name == "no message was handled twice").Passed);
    }

    [TestMethod]
    public void An_accepted_message_that_never_arrived_fails_even_when_the_counts_are_equal()
    {
        // Message 3 was accepted and lost; message 5 was handled although its publish timed out.
        // 99 accepted, 99 handled.
        var accepted = Enumerable.Range(0, 100).Where(i => i != 5).Select(i => (long)i);
        var handled = Enumerable.Range(0, 100).Where(i => i != 3).Select(i => (long)i).ToList();
        var result = new PipelineResult(99, 0, 0, 0, 99, []).ComparedWith(accepted, handled);

        var check = CorrectnessChecks.Evaluate(Input(result) with { Accepted = 99, FailedRequests = 1 })
            .Single(c => c.Name == "every published message was handled");

        CollectionAssert.AreEqual(new long[] { 3 }, result.Missing!.ToArray());
        Assert.AreEqual(1, result.HandledUnaccepted);
        Assert.IsFalse(check.Passed);
        StringAssert.Contains(check.Detail, "1 accepted messages never reached the sink (numbers 3)", StringComparison.Ordinal);
        StringAssert.Contains(check.Detail, "1 handled although their publish reported a failure", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_run_that_did_not_do_what_it_planned_fails_and_says_what_is_missing()
    {
        var clean = CorrectnessChecks.Evaluate(Input(new PipelineResult(100, 0, 0, 0, 100, [])) with { Incomplete = [] });
        var cut = CorrectnessChecks.Evaluate(Input(new PipelineResult(100, 0, 0, 0, 100, [])) with
        {
            Incomplete = ["the queues did not empty within the drain timeout after step 1 (fill to 100); step 2 did not run"],
        });

        Assert.IsFalse(clean.Any(c => c.Name == "the run did everything it planned"), "A complete run has nothing to say here.");
        var check = cut.Single(c => c.Name == "the run did everything it planned");
        Assert.IsFalse(check.Passed);
        StringAssert.Contains(check.Detail, "step 2 did not run", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_pipeline_smoke_run_needs_every_publish_accepted()
    {
        var input = Input(new PipelineResult(99, 0, 0, 0, 99, [])) with { Accepted = 99, FailedRequests = 1, EveryRequestMustBeAccepted = true };

        Assert.IsFalse(CorrectnessChecks.Evaluate(input).Single(c => c.Name == "the broker accepted every publish").Passed);
    }

    private static CorrectnessInput Input(PipelineResult pipeline) =>
        new(100, null, null, 0, 0, 0, 0, true, null) { Pipeline = pipeline };
}

[TestClass]
public sealed class ScenarioCheckTests
{
    private static readonly Guid[] Accounts = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();
    private static readonly Guid[] Customers = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();

    [TestMethod]
    public void In_a_failure_storm_an_unlinked_account_with_no_ERP_customer_is_fine_when_it_is_a_Failed_message()
    {
        // Ten accounts; the storm failed the last three before they reached ERP.
        var (crm, erp) = Run(linked: 7);

        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(10, crm, erp, 0, 0, NewFailed: 3, 0, true, 0) { FailuresInjected = true });

        Assert.IsTrue(checks.All(c => c.Passed), string.Join("; ", checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}")));
        StringAssert.Contains(checks.Single(c => c.Name == "every failed account is a Failed message").Detail, "3 new Failed, 3 expected", StringComparison.Ordinal);
        Assert.IsFalse(checks.Any(c => c.Name == "created = linked"), "The storm leaves accounts unlinked on purpose.");
    }

    [TestMethod]
    public void In_a_failure_storm_an_unlinked_account_that_is_not_a_Failed_message_was_lost()
    {
        var (crm, erp) = Run(linked: 7);

        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(10, crm, erp, 0, 0, NewFailed: 2, 0, true, 0) { FailuresInjected = true });

        Assert.IsFalse(checks.Single(c => c.Name == "every failed account is a Failed message").Passed);
    }

    [TestMethod]
    public void In_a_failure_storm_an_account_with_an_ERP_customer_but_no_link_still_fails()
    {
        // Account 7 reached ERP, but its link never came back: that is not a storm failure.
        var (crm, erp) = Run(linked: 7);
        erp = erp with { Links = [.. erp.Links, new ErpLink(Customers[7], Accounts[7])] };

        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(10, crm, erp, 0, 0, NewFailed: 2, 0, true, 0) { FailuresInjected = true });

        Assert.IsFalse(checks.Single(c => c.Name == "every account is linked, or failed before it reached ERP").Passed);
        Assert.IsFalse(checks.Single(c => c.Name == "exactly one ERP customer per CRM account, and the link names it").Passed);
    }

    [TestMethod]
    public void Outside_a_storm_the_same_run_fails_as_before()
    {
        var (crm, erp) = Run(linked: 7);

        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(10, crm, erp, 0, 0, NewFailed: 3, 0, true, 0));

        Assert.IsFalse(checks.Single(c => c.Name == "created = linked").Passed);
        Assert.IsFalse(checks.Single(c => c.Name == "no Failed messages").Passed);
    }

    [TestMethod]
    public void Hot_session_counts_the_accounts_created_not_every_accepted_request()
    {
        var (crm, erp) = Run(linked: 10);

        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(500, crm, erp, 0, 0, 0, 0, true, 0) { ExpectedCreated = 10 });

        Assert.IsTrue(checks.Single(c => c.Name == "every accepted request created an account").Passed);
    }

    [TestMethod]
    public void Hot_session_fails_when_a_customer_did_not_end_at_its_last_version()
    {
        var expected = new Dictionary<Guid, string> { [Accounts[0]] = "lt-r1-0-v9", [Accounts[1]] = "lt-r1-1-v9" };

        var held = CorrectnessChecks.FinalNames(expected, new Dictionary<Guid, string>(expected));
        var stale = CorrectnessChecks.FinalNames(expected, new Dictionary<Guid, string> { [Accounts[0]] = "lt-r1-0-v9", [Accounts[1]] = "lt-r1-1-v8" });
        var unread = CorrectnessChecks.FinalNames(expected, null);

        Assert.IsTrue(held.Passed);
        Assert.IsFalse(stale.Passed);
        StringAssert.Contains(stale.Detail, "expected 'lt-r1-1-v9', ERP has 'lt-r1-1-v8'", StringComparison.Ordinal);
        Assert.IsFalse(unread.Passed);
    }

    private static (CrmRunReport Crm, ErpRunReport Erp) Run(int linked)
    {
        var crmLinks = Accounts.Select((account, i) => new CrmLink(account, i < linked ? Customers[i] : null)).ToList();
        var erpLinks = Enumerable.Range(0, linked).Select(i => new ErpLink(Customers[i], Accounts[i])).ToList();
        return (
            new CrmRunReport("r1", Accounts.Length, linked, [], crmLinks),
            new ErpRunReport("r1", linked, linked, 0, 0, [], new OutboxDepth(0, 0, null), erpLinks));
    }
}

[TestClass]
public sealed class LatencyOverTimeTests
{
    [TestMethod]
    public void Latency_is_grouped_by_when_each_transaction_was_due()
    {
        // 100 s of sending in four parts; latency doubles in the last one.
        var due = Enumerable.Range(0, 100).Select(i => (TimeSpan.FromSeconds(10 + i), i < 75 ? 100.0 : 200.0)).ToList();

        var windows = RunAnalysis.LatencyOverTime(due, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(110), parts: 4);

        Assert.HasCount(4, windows);
        CollectionAssert.AreEqual(new[] { 0.0, 25, 50, 75 }, windows.Select(w => w.FromSeconds).ToArray());
        CollectionAssert.AreEqual(new[] { 25, 25, 25, 25 }, windows.Select(w => w.Latency!.Count).ToArray());
        CollectionAssert.AreEqual(new[] { 100.0, 100, 100, 200 }, windows.Select(w => w.Latency!.P50).ToArray());
    }

    [TestMethod]
    public void A_part_with_no_finished_transaction_has_no_latency_and_a_run_that_sent_nothing_has_no_parts()
    {
        var windows = RunAnalysis.LatencyOverTime([(TimeSpan.FromSeconds(1), 5.0)], TimeSpan.Zero, TimeSpan.FromSeconds(20), parts: 2);

        Assert.IsNotNull(windows[0].Latency);
        Assert.IsNull(windows[1].Latency);
        Assert.IsEmpty(RunAnalysis.LatencyOverTime([], TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    public void Peak_outcomes_are_the_largest_count_of_each_kind_any_sample_saw()
    {
        Sample At(double seconds, params EndpointOutcome[] outcomes) =>
            new(TimeSpan.FromSeconds(seconds), "send", 0, 1, 0, 0, 0, null, 0, 0, outcomes);

        var peaks = RunAnalysis.PeakOutcomes(
        [
            At(0, new EndpointOutcome("ErpEndpoint", 0, 0, 0, 0, 0)),
            At(5, new EndpointOutcome("ErpEndpoint", 4, 9, 0, 0, 4), new EndpointOutcome("CrmEndpoint", 0, 0, 2, 0, null)),
            At(10, new EndpointOutcome("ErpEndpoint", 6, 3, 0, 0, 2)),
            new Sample(TimeSpan.FromSeconds(15), "send", 0, 1, 0, 0, 0, null, 0, 0, null),
        ]);

        Assert.AreEqual(new EndpointOutcome("CrmEndpoint", 0, 0, 2, 0, null), peaks[0]);
        Assert.AreEqual(new EndpointOutcome("ErpEndpoint", 6, 9, 0, 0, 4), peaks[1]);
    }

    [TestMethod]
    public void Peak_outcomes_leave_out_what_was_unresolved_before_the_run()
    {
        // 60 messages were already Failed, with their sessions blocked, when the run started.
        var before = new[] { new EndpointOutcome("ErpEndpoint", 60, 0, 0, 0, 60) };
        var samples = new[]
        {
            new Sample(TimeSpan.Zero, "send", 0, 1, 0, 0, 0, null, 0, 0, [new EndpointOutcome("ErpEndpoint", 60, 0, 3, 0, 60)]),
            new Sample(TimeSpan.FromSeconds(5), "send", 0, 1, 0, 0, 0, null, 0, 0, [new EndpointOutcome("ErpEndpoint", 72, 5, 0, 0, 71)]),
        };

        Assert.AreEqual(new EndpointOutcome("ErpEndpoint", 12, 5, 3, 0, 11), RunAnalysis.PeakOutcomes(samples, before).Single());
    }
}

[TestClass]
public sealed class PipelineReportTests
{
    [TestMethod]
    public void A_pipeline_report_speaks_of_publishes_and_the_sink_and_has_no_outbox_line()
    {
        var markdown = ReportWriter.Markdown(new RunSummary
        {
            RunId = "p1", Scenario = "steady", Path = "pipeline", Profile = "local", Valid = true,
            Issued = 600, Accepted = 600, Handled = 600, SendSeconds = 60, AchievedRate = 10, DrainSeconds = 5,
            RoundTripLatency = new LatencySummary(600, 40, 90, 120, 300, 45),
            HttpLatency = new LatencySummary(600, 1, 2, 9, 150, 1.2),
            PipelineMessages = PipelineOptions.Default.DescribeMessages(),
            PipelineSink = PipelineOptions.Default.DescribeSink(),
        });

        StringAssert.Contains(markdown, "Published 600 messages in 60 s; the broker accepted 600 (10/s), 0 failed; the sink handled 600.", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "| End to end: published → handled by the sink (tool clock) | 600 | 40 | 90 | 120 | 300 |", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "| Publish call | 600 |", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "| Sink | sessions 64, idle 00:00:01, prefetch 0 |", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "Drained in 5 s after the last publish.", StringComparison.Ordinal);
        Assert.IsFalse(markdown.Contains("outbox", StringComparison.OrdinalIgnoreCase), "The pipeline path has no outbox.");
    }

    [TestMethod]
    public void A_run_of_one_step_says_whether_its_rate_was_sustained()
    {
        // One step has no steps table. A slow-consumer run that fell behind, drained and passed
        // every check used to say nowhere that it had fallen behind.
        RunSummary Run(StepVerdict verdict) => new()
        {
            RunId = "v1", Scenario = "slow-consumer", Path = "pipeline", Profile = "local", Valid = true, DrainSeconds = 170,
            Steps = [new StepSummary(0, 5, 900, 900, 0, 0, 5, verdict, null)],
        };
        var behind = new StepVerdict(0, 5, false, "LoadSinkEndpoint/LoadSinkEndpoint", 410, 25, 0, 0, 36, ["LoadSinkEndpoint/LoadSinkEndpoint grew by 410 messages; the limit is 25"]);
        var kept = new StepVerdict(0, 5, true, null, 0, 25, 0, 0, 36, []);

        StringAssert.Contains(
            ReportWriter.Markdown(Run(behind)),
            "- **The rate was not sustained**: LoadSinkEndpoint/LoadSinkEndpoint grew by 410 messages; the limit is 25.", StringComparison.Ordinal);
        StringAssert.Contains(ReportWriter.Markdown(Run(kept)), "- The rate was sustained", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Labelled_steps_a_storm_and_peak_counts_are_shown()
    {
        var markdown = ReportWriter.Markdown(new RunSummary
        {
            RunId = "s1", Scenario = "failure-storm", Path = "roundtrip", Profile = "local", Valid = true, SendSeconds = 360,
            Storm = new StormSummary(120, 240.5, 0.5, null),
            Steps =
            [
                new StepSummary(0, 2, 240, 240, 0, 0, 2, null, new LatencySummary(240, 900, 2000, 2500, 2600, 1000)) { Label = "before the storm", PeakBacklog = 6 },
                new StepSummary(1, 2, 240, 240, 0, 0, 2, null, null) { Label = "storm: ERP error mode on", PeakBacklog = 11 },
            ],
            PeakOutcomes = [new EndpointOutcome("ErpEndpoint", 118, 0, 0, 0, 118), new EndpointOutcome("CrmEndpoint", 0, 0, 0, 0, 0)],
        });

        StringAssert.Contains(markdown, "ERP error mode was on from 120 s to 240.5 s, failing 50% of the messages", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "| 1: before the storm | 2 | 240 | 240 | 0 | 0 | 2 | 900 | 2000 | 6 |", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "| 2: storm: ERP error mode on | 2 | 240 | 240 | 0 | 0 | 2 | – | – | 11 |", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "## Peak unresolved during the run (Monitor feed)", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "| ErpEndpoint | 118 | 0 | 0 | 0 | 118 |", StringComparison.Ordinal);
        Assert.IsFalse(markdown.Contains("| CrmEndpoint | 0 |", StringComparison.Ordinal), "An endpoint that never held anything is left out.");
    }

    [TestMethod]
    public void Latency_over_the_run_is_shown_for_a_run_of_two_minutes_or_more()
    {
        RunSummary Run(double sendSeconds) => new()
        {
            RunId = "d1", Scenario = "soak", Path = "pipeline", Profile = "local", Valid = true, SendSeconds = sendSeconds,
            LatencyOverTime =
            [
                new LatencyWindow(0, 60, new LatencySummary(300, 50, 80, 90, 95, 55)),
                new LatencyWindow(60, 120, new LatencySummary(300, 70, 160, 170, 180, 80)),
            ],
        };

        StringAssert.Contains(ReportWriter.Markdown(Run(120)), "| 60 to 120 | 300 | 70 | 160 | 180 |", StringComparison.Ordinal);
        Assert.IsFalse(ReportWriter.Markdown(Run(60)).Contains("over the run", StringComparison.Ordinal));
    }

    [TestMethod]
    public void The_csv_gains_the_Monitor_read_time_and_the_sinks_count_only_when_a_sample_has_them()
    {
        var broker = new BrokerSnapshot([new QueueDepth("T", "S", 3, 0)], new Dictionary<string, long>());
        var plain = new Sample(TimeSpan.FromSeconds(5), "send", 0, 4, 20, 18, 0, broker, 0, 0, null);
        var timed = plain with { MonitorReadMs = 12.34, SinkHandled = 17 };

        var without = ReportWriter.Csv([plain]).Split('\n');
        var with = ReportWriter.Csv([plain, timed]).Split('\n');

        Assert.IsFalse(without[0].Contains("monitor_read_ms", StringComparison.Ordinal));
        Assert.EndsWith(",monitor_read_ms,sink_handled", with[0]);
        Assert.EndsWith(",,", with[1]);
        Assert.EndsWith(",12.3,17", with[2]);
    }

    [TestMethod]
    public void Two_pipeline_runs_are_compared_as_end_to_end_latency()
    {
        RunSummary Run(string id, string path) => new()
        {
            RunId = id, Scenario = "steady", Path = path, Profile = "local", Valid = true,
            RoundTripLatency = new LatencySummary(10, 40, 90, 120, 300, 45),
        };

        var both = ReportComparer.Compare(Run("a", "pipeline"), Run("b", "pipeline")).Select(r => r.Metric).ToList();
        var mixed = ReportComparer.Compare(Run("a", "pipeline"), Run("b", "roundtrip")).Select(r => r.Metric).ToList();

        CollectionAssert.Contains(both, "End to end p95 ms");
        CollectionAssert.Contains(both, "Publish p95 ms");
        CollectionAssert.Contains(mixed, "Latency p95 ms");
    }
}

[TestClass]
public sealed class ProblemLogTests
{
    [TestMethod]
    public void Failures_of_one_kind_are_one_line_with_a_count_and_their_cause()
    {
        // Found by the 128-session sweep: 71 messages failed for one reason, and the report showed
        // five lines of one failure each, with message ids and no cause.
        using var log = new ProblemLog();
        var logger = log.CreateLogger("NimBus.Core.Messages.StrictMessageHandler");
        var cause = new InvalidOperationException("Cannot allocate more handles. The maximum number of handles is 255.\nTrackingId: 1");

#pragma warning disable CA1848 // The test logs the way a library might; a LoggerMessage delegate would add nothing here.
        for (var i = 0; i < 71; i++)
            logger.LogError(cause, "Unexpected Error. Failed to handle message. MessageId:{MessageId}", $"lt-run-{i}");
        logger.LogWarning("Session receiver restarted");
        logger.LogInformation("Not a problem");
#pragma warning restore CA1848

        var summary = log.Summary();
        Assert.HasCount(2, summary);
        Assert.AreEqual(
            "Error from StrictMessageHandler: Unexpected Error. Failed to handle message. MessageId:{MessageId} " +
            "[InvalidOperationException: Cannot allocate more handles. The maximum number of handles is 255.] (71×)",
            summary[0]);
        Assert.AreEqual("Warning from StrictMessageHandler: Session receiver restarted (1×)", summary[1]);
    }
}

[TestClass]
public sealed class PipelineCredentialWarmUpTests
{
    [TestMethod]
    public async Task Warm_up_acquires_a_Service_Bus_token_for_namespace_profiles()
    {
        var fake = new CountingCredential(() => DateTimeOffset.UtcNow.AddHours(1));
        var profile = new TargetProfile("azure", new Uri("https://crm.test"), new Uri("https://erp.test"), new Uri("https://ops.test"),
            null, "demo.servicebus.windows.net", "key", "token");
        await using var transport = new ServiceBusPipelineTransport(profile, fake);

        await transport.WarmUpCredentialAsync(CancellationToken.None);

        Assert.AreEqual(1, fake.Calls);
        CollectionAssert.AreEqual(new[] { ServiceBusPipelineTransport.ServiceBusScope }, fake.LastScopes);
    }

    [TestMethod]
    public async Task Warm_up_does_nothing_for_connection_string_profiles()
    {
        var fake = new CountingCredential(() => DateTimeOffset.UtcNow.AddHours(1));
        var profile = new TargetProfile("local", new Uri("http://crm.test"), new Uri("http://erp.test"), new Uri("http://ops.test"),
            "Endpoint=sb://localhost:17672;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=nimbus-local;UseDevelopmentEmulator=true",
            null, null, null);
        await using var transport = new ServiceBusPipelineTransport(profile, fake);

        await transport.WarmUpCredentialAsync(CancellationToken.None);

        Assert.AreEqual(0, fake.Calls);
    }

    [TestMethod]
    public async Task Caching_credential_reuses_a_warmed_token_until_near_expiry_then_refreshes()
    {
        var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        var fake = new CountingCredential(() => now.AddHours(1));
        using var caching = new CachingTokenCredential(fake, () => now, TimeSpan.FromMinutes(5));
        var context = new TokenRequestContext([ServiceBusPipelineTransport.ServiceBusScope]);

        var first = await caching.GetTokenAsync(context, CancellationToken.None);
        now = now.AddMinutes(50);
        var second = await caching.GetTokenAsync(context, CancellationToken.None);
        now = now.AddMinutes(6);
        var refreshed = await caching.GetTokenAsync(context, CancellationToken.None);

        Assert.AreEqual("token-1", first.Token);
        Assert.AreEqual("token-1", second.Token);
        Assert.AreEqual("token-2", refreshed.Token);
        Assert.AreEqual(2, fake.Calls);
    }

    private sealed class CountingCredential(Func<DateTimeOffset> expiresOn) : TokenCredential
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public string[] LastScopes { get; private set; } = [];

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            LastScopes = requestContext.Scopes;
            var n = Interlocked.Increment(ref _calls);
            return new AccessToken($"token-{n}", expiresOn());
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
