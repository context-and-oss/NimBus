#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using NimBus.Core.Messages;
using NimBus.Core.Outbox;

namespace NimBus.Core.Tests;

/// <summary>
/// Rerunnable call-count and throughput harness for <see cref="OutboxDispatcher"/> against a
/// claiming in-memory outbox and a sender with simulated per-call latency, without Docker or
/// Azure.
/// </summary>
/// <remarks>
/// <para>Run the counting checks (default, fast, zero simulated wait for the matrix):</para>
/// <code>
/// dotnet test tests/NimBus.Core.Tests -c Release --filter "FullyQualifiedName~OutboxDispatchThroughputBenchmark" --logger "console;verbosity=detailed"
/// </code>
/// <para>Run the timed many-sessions matrix by hand (sleeps for the assumed per-call delays):</para>
/// <code>
/// NIMBUS_OUTBOX_BENCH_TIMED=1 dotnet test tests/NimBus.Core.Tests -c Release --filter "FullyQualifiedName~Batched_dispatch_across_many_sessions" --logger "console;verbosity=detailed"
/// </code>
/// <para>
/// The suite contains:
/// (1) exact call-count tests across 100 and 1,000 rows over 1, 10 and 100 sessions (interleaved
/// in turn across rows, plus contiguous session runs for 1,000 rows / 100 sessions) at zero delay
/// on a frozen test clock, using one destination and an unlimited-capacity batch, so CI runs fast
/// and any change to batching or confirmation coalescing shows up in the counts immediately;
/// (2) the many-sessions matrix test, which checks counts and computed time in CI (on the frozen
/// clock) and adds timed wall-clock repetitions only when <c>NIMBUS_OUTBOX_BENCH_TIMED=1</c> is
/// set (never asserts wall-clock time); and
/// (3) a per-row versus batched comparison.
/// </para>
/// <para>
/// Latency is simulated with <see cref="Task.Delay(TimeSpan, CancellationToken)"/>; no Service Bus
/// namespace or database is used. On Windows, the default system timer resolution is ~15.6 ms
/// (unless another process raises it), so a 2 ms or 5 ms <c>Task.Delay</c> can take ~15 ms in
/// wall-clock time. Counted calls and computed time (from assumed 5 ms send / 2 ms DB delays) are
/// therefore primary; measured wall-clock time is secondary and printed alongside a live timer
/// probe. To keep a timed run on Windows to about a minute, the largest cell (1,000 interleaved
/// rows across 100 sessions = 2,010 waits) defaults to 1 repetition while the smaller cells run 3.
/// </para>
/// <para>
/// Environment overrides: <c>NIMBUS_OUTBOX_BENCH_TIMED</c> (<c>1</c> to enable simulated delays in
/// the many-sessions matrix; off by default), <c>NIMBUS_OUTBOX_BENCH_ROWS</c> (500, per-row
/// comparison only), <c>NIMBUS_OUTBOX_BENCH_SESSIONS</c> (10, per-row comparison only),
/// <c>NIMBUS_OUTBOX_BENCH_BATCH</c> (100, claim batch size),
/// <c>NIMBUS_OUTBOX_BENCH_SENDER_MS</c> (2 for per-row comparison; 5 assumed for the many-sessions
/// matrix), <c>NIMBUS_OUTBOX_BENCH_STORE_MS</c> (1 for per-row comparison; 2 assumed for the
/// many-sessions matrix), <c>NIMBUS_OUTBOX_BENCH_REPS</c> (3 repetitions for smaller cells in timed
/// mode), and <c>NIMBUS_OUTBOX_BENCH_LARGE_REPS</c> (1 repetition for cells with over 500 waits in
/// timed mode).
/// </para>
/// </remarks>
[TestClass]
public sealed class OutboxDispatchThroughputBenchmark
{
    private const int LargeWaitThreshold = 500;

    private static readonly MatrixCase[] ManySessionMatrix =
    [
        new(100, 1, SessionLayout.Interleaved),
        new(100, 10, SessionLayout.Interleaved),
        new(100, 100, SessionLayout.Interleaved),
        new(1000, 1, SessionLayout.Interleaved),
        new(1000, 10, SessionLayout.Interleaved),
        new(1000, 100, SessionLayout.Contiguous),
        new(1000, 100, SessionLayout.Interleaved),
    ];

    /// <summary>MSTest context, used to write the results.</summary>
    public TestContext TestContext { get; set; } = null!;

    /// <summary>How session identifiers are distributed across rows in claim order.</summary>
    public enum SessionLayout
    {
        /// <summary>Sessions alternate in turn (round-robin: <c>session-{index % sessions}</c>).</summary>
        Interleaved,

        /// <summary>Each session's rows appear one after the other in contiguous runs (<c>session-{index * sessions / rows}</c>).</summary>
        Contiguous,
    }

    [TestMethod]
    [DataRow(100, 1, SessionLayout.Interleaved, 1, 1, 1)]
    [DataRow(100, 10, SessionLayout.Interleaved, 1, 10, 10)]
    [DataRow(100, 100, SessionLayout.Interleaved, 1, 100, 100)]
    [DataRow(1000, 1, SessionLayout.Interleaved, 10, 10, 10)]
    [DataRow(1000, 10, SessionLayout.Interleaved, 10, 100, 100)]
    [DataRow(1000, 100, SessionLayout.Contiguous, 10, 100, 100)]
    [DataRow(1000, 100, SessionLayout.Interleaved, 10, 1000, 1000)]
    public async Task Batched_dispatch_call_counts_match_current_per_session_behavior(
        int rows,
        int sessions,
        SessionLayout layout,
        int expectedClaims,
        int expectedBrokerSends,
        int expectedConfirmations)
    {
        const int batchSize = 100;
        var setup = new BenchmarkSetup(rows, sessions, batchSize, layout, TimeSpan.Zero, TimeSpan.Zero);

        var result = await RunAsync(setup, batching: true, timeProvider: FrozenTimeProvider.Instance);

        Assert.AreEqual(rows, result.Dispatched);
        Assert.AreEqual(rows, result.SentMessages);
        Assert.AreEqual(expectedClaims, result.Claims);
        Assert.AreEqual(expectedBrokerSends, result.BrokerCalls);
        Assert.AreEqual(expectedConfirmations, result.Confirmations);
        Assert.AreEqual(0, result.Failures);
        Assert.AreEqual(0, result.Releases);
        Assert.AreEqual(expectedClaims + expectedConfirmations, result.StoreRoundTrips);

        // Assumed 5 ms per broker send and 2 ms per database call.
        var computed = result.ComputedTime(TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(2));
        var expectedMs = (expectedClaims * 2L) + (expectedBrokerSends * 5L) + (expectedConfirmations * 2L);
        Assert.AreEqual(TimeSpan.FromMilliseconds(expectedMs), computed);
    }

    [TestMethod]
    public async Task Batched_dispatch_across_many_sessions_reports_calls_and_timings()
    {
        var timedMode = IsEnabled("NIMBUS_OUTBOX_BENCH_TIMED");
        var batchSize = ReadSetting("NIMBUS_OUTBOX_BENCH_BATCH", 100);
        var assumedSenderLatency = TimeSpan.FromMilliseconds(ReadNonNegativeSetting("NIMBUS_OUTBOX_BENCH_SENDER_MS", 5));
        var assumedStoreLatency = TimeSpan.FromMilliseconds(ReadNonNegativeSetting("NIMBUS_OUTBOX_BENCH_STORE_MS", 2));
        var defaultReps = ReadSetting("NIMBUS_OUTBOX_BENCH_REPS", 3);
        var largeCaseReps = ReadSetting("NIMBUS_OUTBOX_BENCH_LARGE_REPS", 1);

        var effectiveSenderLatency = timedMode ? assumedSenderLatency : TimeSpan.Zero;
        var effectiveStoreLatency = timedMode ? assumedStoreLatency : TimeSpan.Zero;

        TestContext.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Many-sessions outbox dispatch benchmark (batched, claiming in-memory store, single destination, unlimited batch capacity, claim batch size {batchSize}, mode {(timedMode ? "timed" : "counts-only")})."));
        TestContext.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Assumed latencies for computed time{(timedMode ? " and Task.Delay waits" : "")}: {assumedSenderLatency.TotalMilliseconds:F0} ms per broker send, {assumedStoreLatency.TotalMilliseconds:F0} ms per database call (not measured from Azure/SQL)."));
        TestContext.WriteLine(
            "Session layouts: interleaved = sessions alternate in turn (index % sessions); contiguous = each session's rows appear one after the other.");

        if (timedMode)
        {
            var storeProbe = await ProbeDelayMedianAsync(effectiveStoreLatency, samples: 5);
            var senderProbe = await ProbeDelayMedianAsync(effectiveSenderLatency, samples: 5);
            TestContext.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Timer probe on this host ({Environment.OSVersion}): Task.Delay({effectiveStoreLatency.TotalMilliseconds:F0} ms) median {storeProbe.TotalMilliseconds:F1} ms; " +
                $"Task.Delay({effectiveSenderLatency.TotalMilliseconds:F0} ms) median {senderProbe.TotalMilliseconds:F1} ms. " +
                $"Windows defaults to a ~15.6 ms clock tick (a 2 ms wait can take ~15 ms), so counted calls and computed time are primary and measured wall-clock time is secondary."));
            TestContext.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Repetitions: {defaultReps} per cell, reduced to {largeCaseReps} when a cell exceeds {LargeWaitThreshold} waits (keeps a Windows timed run near one minute)."));
        }
        else
        {
            TestContext.WriteLine(
                "Timed waits are off by default so CI runs only the fast counting checks (0 ms delay, 1 pass). Set NIMBUS_OUTBOX_BENCH_TIMED=1 to run the timed repetitions by hand.");
        }

        TestContext.WriteLine(
            "Rows | Sessions | Layout      | Claims | Sends | Confirms | DB Calls | Computed ms | Computed msg/s | Reps | Measured median ms | Spread (min-max ms)");
        TestContext.WriteLine(
            "---- | -------- | ----------- | ------ | ----- | -------- | -------- | ----------- | -------------- | ---- | ------------------ | -------------------");

        foreach (var entry in ManySessionMatrix)
        {
            var (expectedClaims, expectedBatches) = ExpectedBatchCounts(entry.Rows, entry.Sessions, batchSize, entry.Layout);
            var waitsPerRep = expectedClaims + expectedBatches + expectedBatches;
            var repetitions = !timedMode ? 1 : waitsPerRep > LargeWaitThreshold ? largeCaseReps : defaultReps;
            var setup = new BenchmarkSetup(entry.Rows, entry.Sessions, batchSize, entry.Layout, effectiveSenderLatency, effectiveStoreLatency);
            var samples = new List<BenchmarkResult>(repetitions);

            for (var rep = 0; rep < repetitions; rep++)
            {
                var result = await RunAsync(setup, batching: true, timeProvider: timedMode ? null : FrozenTimeProvider.Instance);
                Assert.AreEqual(entry.Rows, result.Dispatched);
                Assert.AreEqual(entry.Rows, result.SentMessages);
                Assert.AreEqual(expectedClaims, result.Claims);
                Assert.AreEqual(expectedBatches, result.BrokerCalls);
                Assert.AreEqual(expectedBatches, result.Confirmations);
                Assert.AreEqual(0, result.Failures);
                Assert.AreEqual(0, result.Releases);
                samples.Add(result);
            }

            var first = samples[0];
            var computed = first.ComputedTime(assumedSenderLatency, assumedStoreLatency);
            var computedRate = computed > TimeSpan.Zero ? entry.Rows / computed.TotalSeconds : double.PositiveInfinity;
            var layoutLabel = entry.Layout == SessionLayout.Interleaved ? "interleaved" : "contiguous";

            if (timedMode)
            {
                var elapsedMs = samples.Select(sample => sample.Elapsed.TotalMilliseconds).OrderBy(ms => ms).ToArray();
                var medianMs = Median(elapsedMs);
                var minMs = elapsedMs[0];
                var maxMs = elapsedMs[^1];
                var spread = repetitions > 1
                    ? string.Create(CultureInfo.InvariantCulture, $"{maxMs - minMs:F1} ({minMs:F1}-{maxMs:F1})")
                    : "n/a (1 rep)";

                TestContext.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{entry.Rows,4} | {entry.Sessions,8} | {layoutLabel,-11} | {first.Claims,6} | {first.BrokerCalls,5} | {first.Confirmations,8} | {first.StoreRoundTrips,8} | " +
                    $"{computed.TotalMilliseconds,11:F0} | {computedRate,14:F0} | {repetitions,4} | {medianMs,18:F1} | {spread}"));
            }
            else
            {
                TestContext.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{entry.Rows,4} | {entry.Sessions,8} | {layoutLabel,-11} | {first.Claims,6} | {first.BrokerCalls,5} | {first.Confirmations,8} | {first.StoreRoundTrips,8} | " +
                    $"{computed.TotalMilliseconds,11:F0} | {computedRate,14:F0} | {repetitions,4} | {"(timed off)",18} | -"));
            }
        }
    }

    [TestMethod]
    public async Task Batched_dispatch_needs_fewer_store_round_trips_per_message_than_per_row_dispatch()
    {
        var setup = new BenchmarkSetup(
            Rows: ReadSetting("NIMBUS_OUTBOX_BENCH_ROWS", 500),
            Sessions: ReadSetting("NIMBUS_OUTBOX_BENCH_SESSIONS", 10),
            BatchSize: ReadSetting("NIMBUS_OUTBOX_BENCH_BATCH", 100),
            Layout: SessionLayout.Interleaved,
            SenderLatency: TimeSpan.FromMilliseconds(ReadSetting("NIMBUS_OUTBOX_BENCH_SENDER_MS", 2)),
            StoreLatency: TimeSpan.FromMilliseconds(ReadSetting("NIMBUS_OUTBOX_BENCH_STORE_MS", 1)));

        var perRow = await RunAsync(setup, batching: false);
        var batched = await RunAsync(setup, batching: true);

        TestContext.WriteLine(
            $"Outbox dispatch throughput: {setup.Rows} rows interleaved over {setup.Sessions} session(s), claim batch size {setup.BatchSize}, " +
            $"simulated sender latency {setup.SenderLatency.TotalMilliseconds} ms per broker call, store latency {setup.StoreLatency.TotalMilliseconds} ms per round trip.");
        TestContext.WriteLine(perRow.Describe("per-row"));
        TestContext.WriteLine(batched.Describe("batched"));

        Assert.AreEqual(setup.Rows, perRow.Dispatched);
        Assert.AreEqual(setup.Rows, batched.Dispatched);
        if (setup.Rows > setup.Sessions)
        {
            Assert.IsTrue(
                batched.StoreRoundTripsPerMessage < perRow.StoreRoundTripsPerMessage,
                $"Batched dispatch needs {batched.StoreRoundTripsPerMessage:F3} store round trips per message, per-row {perRow.StoreRoundTripsPerMessage:F3}.");
        }
    }

    private static async Task<BenchmarkResult> RunAsync(BenchmarkSetup setup, bool batching, TimeProvider? timeProvider = null)
    {
        var outbox = new LatencyOutbox(setup.StoreLatency);
        await outbox.StoreBatchAsync(Enumerable.Range(0, setup.Rows).Select(index => CreateRow(index, setup.Rows, setup.Sessions, setup.Layout)).ToList());
        LatencySender sender = batching ? new LatencyBatchingSender(setup.SenderLatency) : new LatencySender(setup.SenderLatency);
        var dispatcher = timeProvider is null
            ? new OutboxDispatcher(outbox, sender)
            : new OutboxDispatcher(outbox, sender, new OutboxDispatcherOptions { TimeProvider = timeProvider }, logger: null);

        var stopwatch = Stopwatch.StartNew();
        var dispatched = 0;
        for (var poll = 0; poll < setup.Rows * 2 && dispatched < setup.Rows; poll++)
            dispatched += await dispatcher.DispatchPendingAsync(setup.BatchSize);
        stopwatch.Stop();

        return new BenchmarkResult(
            Dispatched: dispatched,
            SentMessages: sender.SentMessages,
            Elapsed: stopwatch.Elapsed,
            Claims: outbox.Claims,
            Confirmations: outbox.Confirmations,
            Failures: outbox.Failures,
            Releases: outbox.Releases,
            BrokerCalls: sender.BrokerCalls);
    }

    private static int SessionNumber(int index, int rows, int sessions, SessionLayout layout) =>
        layout == SessionLayout.Interleaved
            ? index % sessions
            : (int)((long)index * sessions / rows);

    private static (int Claims, int Batches) ExpectedBatchCounts(int rows, int sessions, int batchSize, SessionLayout layout)
    {
        var claims = 0;
        var batches = 0;
        for (var start = 0; start < rows; start += batchSize)
        {
            claims++;
            var end = Math.Min(rows, start + batchSize);
            var distinct = new HashSet<int>();
            for (var index = start; index < end; index++)
                distinct.Add(SessionNumber(index, rows, sessions, layout));
            batches += distinct.Count;
        }

        return (claims, batches);
    }

    private static async Task<TimeSpan> ProbeDelayMedianAsync(TimeSpan delay, int samples)
    {
        if (delay <= TimeSpan.Zero)
            return TimeSpan.Zero;

        var durations = new double[samples];
        for (var index = 0; index < samples; index++)
        {
            var started = Stopwatch.GetTimestamp();
            await Task.Delay(delay);
            durations[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        Array.Sort(durations);
        return TimeSpan.FromMilliseconds(Median(durations));
    }

    private static double Median(double[] sorted) =>
        sorted.Length % 2 == 1
            ? sorted[sorted.Length / 2]
            : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2.0;

    private static OutboxMessage CreateRow(int index, int rows, int sessions, SessionLayout layout)
    {
        var sessionId = $"session-{SessionNumber(index, rows, sessions, layout)}";
        var messageId = $"bench-{index:D6}";
        return new OutboxMessage
        {
            Id = $"outbox-{messageId}",
            MessageId = messageId,
            To = "Benchmark",
            SessionId = sessionId,
            Payload = JsonConvert.SerializeObject(new Message
            {
                MessageId = messageId,
                To = "Benchmark",
                SessionId = sessionId,
                MessageContent = new MessageContent { EventContent = new EventContent { EventTypeId = "OrderPlaced", EventJson = "{}" } },
            }),
            CreatedAtUtc = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(index),
        };
    }

    private static bool IsEnabled(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.Equals(value, "1", StringComparison.Ordinal)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static int ReadSetting(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : fallback;

    private static int ReadNonNegativeSetting(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : fallback;

    private sealed record MatrixCase(int Rows, int Sessions, SessionLayout Layout);

    private sealed record BenchmarkSetup(int Rows, int Sessions, int BatchSize, SessionLayout Layout, TimeSpan SenderLatency, TimeSpan StoreLatency);

    private sealed record BenchmarkResult(
        int Dispatched,
        int SentMessages,
        TimeSpan Elapsed,
        int Claims,
        int Confirmations,
        int Failures,
        int Releases,
        int BrokerCalls)
    {
        public int StoreRoundTrips => Claims + Confirmations + Failures + Releases;
        public double MessagesPerSecond => Dispatched / Elapsed.TotalSeconds;
        public double StoreRoundTripsPerMessage => (double)StoreRoundTrips / Dispatched;
        public double BrokerCallsPerMessage => (double)BrokerCalls / Dispatched;

        public TimeSpan ComputedTime(TimeSpan senderLatency, TimeSpan storeLatency) =>
            TimeSpan.FromTicks((StoreRoundTrips * storeLatency.Ticks) + (BrokerCalls * senderLatency.Ticks));

        public string Describe(string mode) => string.Create(
            CultureInfo.InvariantCulture,
            $"{mode,-8}: {Dispatched} messages in {Elapsed.TotalMilliseconds:F0} ms = {MessagesPerSecond:F0} msg/s; " +
            $"{StoreRoundTrips} store round trips ({Claims} claims, {Confirmations} confirms; {StoreRoundTripsPerMessage:F3} per message); " +
            $"{BrokerCalls} broker calls ({BrokerCallsPerMessage:F3} per message)");
    }

    /// <summary>A claiming outbox that adds a fixed latency to, and counts by kind, every store round trip.</summary>
    private sealed class LatencyOutbox(TimeSpan latency) : IOutbox, IOutboxClaiming
    {
        private readonly ConformanceInMemoryOutbox _inner = new();
        private int _claims;
        private int _confirmations;
        private int _failures;
        private int _releases;

        public int Claims => Volatile.Read(ref _claims);
        public int Confirmations => Volatile.Read(ref _confirmations);
        public int Failures => Volatile.Read(ref _failures);
        public int Releases => Volatile.Read(ref _releases);

        public Task StoreAsync(OutboxMessage message, CancellationToken cancellationToken = default) => _inner.StoreAsync(message, cancellationToken);

        public Task StoreBatchAsync(IEnumerable<OutboxMessage> messages, CancellationToken cancellationToken = default) => _inner.StoreBatchAsync(messages, cancellationToken);

        public Task<IReadOnlyList<OutboxMessage>> GetPendingAsync(int batchSize, CancellationToken cancellationToken = default) => _inner.GetPendingAsync(batchSize, cancellationToken);

        public Task MarkAsDispatchedAsync(string id, CancellationToken cancellationToken = default) => _inner.MarkAsDispatchedAsync(id, cancellationToken);

        public Task MarkAsDispatchedAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default) => _inner.MarkAsDispatchedAsync(ids, cancellationToken);

        public async Task<IReadOnlyList<OutboxMessage>> ClaimPendingAsync(int batchSize, string claimantId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
        {
            await RoundTripAsync(ref _claims, cancellationToken);
            return await _inner.ClaimPendingAsync(batchSize, claimantId, leaseDuration, cancellationToken);
        }

        public async Task<IReadOnlyCollection<string>> MarkClaimedAsDispatchedAsync(string claimantId, IEnumerable<string> ids, CancellationToken cancellationToken = default)
        {
            await RoundTripAsync(ref _confirmations, cancellationToken);
            return await _inner.MarkClaimedAsDispatchedAsync(claimantId, ids, cancellationToken);
        }

        public async Task RecordDispatchFailureAsync(string id, string claimantId, string error, TimeSpan retryDelay, bool park, CancellationToken cancellationToken = default)
        {
            await RoundTripAsync(ref _failures, cancellationToken);
            await _inner.RecordDispatchFailureAsync(id, claimantId, error, retryDelay, park, cancellationToken);
        }

        public async Task ReleaseClaimsAsync(string claimantId, IEnumerable<string> ids, CancellationToken cancellationToken = default)
        {
            await RoundTripAsync(ref _releases, cancellationToken);
            await _inner.ReleaseClaimsAsync(claimantId, ids, cancellationToken);
        }

        private Task RoundTripAsync(ref int counter, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref counter);
            return latency > TimeSpan.Zero ? Task.Delay(latency, cancellationToken) : Task.CompletedTask;
        }
    }

    /// <summary>A sender that sends one message per broker call, each with a fixed latency.</summary>
    private class LatencySender(TimeSpan latency) : ISender
    {
        private int _brokerCalls;
        private int _sentMessages;

        public int BrokerCalls => Volatile.Read(ref _brokerCalls);
        public int SentMessages => Volatile.Read(ref _sentMessages);

        public Task Send(IMessage message, int messageEnqueueDelay = 0, CancellationToken cancellationToken = default) =>
            BrokerCallAsync(1, cancellationToken);

        public Task Send(IEnumerable<IMessage> messages, int messageEnqueueDelay = 0, CancellationToken cancellationToken = default) =>
            BrokerCallAsync(messages.Count(), cancellationToken);

        public Task<long> ScheduleMessage(IMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default) =>
            BrokerCallAsync(1, cancellationToken).ContinueWith(_ => 0L, cancellationToken, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

        public Task CancelScheduledMessage(long sequenceNumber, CancellationToken cancellationToken = default) =>
            BrokerCallAsync(0, cancellationToken);

        protected Task BrokerCallAsync(int messageCount, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _brokerCalls);
            if (messageCount > 0)
                Interlocked.Add(ref _sentMessages, messageCount);
            return latency > TimeSpan.Zero ? Task.Delay(latency, cancellationToken) : Task.CompletedTask;
        }
    }

    /// <summary>
    /// A <see cref="LatencySender"/> that also sends batches: creating a batch is local, and
    /// sending it is one broker call with the same latency as a single send.
    /// </summary>
    private sealed class LatencyBatchingSender(TimeSpan latency) : LatencySender(latency), IBatchingSender
    {
        public Task<ISenderBatch> CreateBatchAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<ISenderBatch>(new Batch(this));

        private sealed class Batch(LatencyBatchingSender owner) : ISenderBatch
        {
            private int _count;

            public int Count => _count;

            public bool TryAdd(IMessage message, int messageEnqueueDelay)
            {
                _count++;
                return true;
            }

            public Task SendAsync(CancellationToken cancellationToken = default) => owner.BrokerCallAsync(_count, cancellationToken);

            public void Dispose()
            {
            }
        }
    }

    /// <summary>
    /// A frozen clock whose timestamp never advances and whose timers never fire, removing any
    /// real-clock lease-budget dependency from the zero-delay counting tests.
    /// </summary>
    private sealed class FrozenTimeProvider : TimeProvider
    {
        public static FrozenTimeProvider Instance { get; } = new();

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => 0;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => NoopTimer.Instance;

        private sealed class NoopTimer : ITimer
        {
            public static NoopTimer Instance { get; } = new();

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
