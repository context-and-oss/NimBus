#pragma warning disable CA1707, CA2007
using System.Collections.Concurrent;
using CrmErpDemo.Contracts.Demo.Traffic;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// The engine both demo APIs run: it follows the selected pattern, never has more than two
/// actions in flight, counts what happened and keeps going when an action fails.
/// </summary>
[TestClass]
public sealed class TrafficGeneratorTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero));

    [TestMethod]
    public void A_stopped_generator_does_nothing()
    {
        var (state, actions, generator) = Create();

        generator.Tick(CancellationToken.None);

        Assert.IsEmpty(actions.Runs);
        Assert.AreEqual("Stopped", state.Snapshot().Phase);
    }

    [TestMethod]
    public async Task A_running_generator_acts_and_waits_for_the_pattern_rate()
    {
        var (state, actions, generator) = Create();
        // Bursts start at the peak: 120/min is one action every 0.5 s, ±30% jitter.
        state.Apply(new TrafficUpdate(true, new TrafficSettings { Pattern = TrafficPattern.Bursts, PeakPerMinute = 120 }));

        var wait = generator.Tick(CancellationToken.None);
        await generator.WhenIdleAsync();

        Assert.HasCount(1, actions.Runs);
        Assert.IsTrue(wait >= TimeSpan.FromSeconds(0.35) && wait <= TimeSpan.FromSeconds(0.65), wait.ToString());
        var status = state.Snapshot();
        Assert.AreEqual(1, status.Actions);
        Assert.AreEqual(120, status.CurrentPerMinute, 0.01);
        Assert.AreEqual("Burst", status.Phase);
        Assert.IsNotNull(status.LastAction);
    }

    [TestMethod]
    public async Task Batch_import_creates_exactly_the_batch_then_waits_for_the_next_cycle()
    {
        var (state, actions, generator) = Create();
        state.Apply(new TrafficUpdate(true, new TrafficSettings
        {
            Pattern = TrafficPattern.BatchImport, PeakPerMinute = 300, BatchSize = 5, BatchEveryMinutes = 2,
        }));

        for (var i = 0; i < 10; i++)
        {
            generator.Tick(CancellationToken.None);
            await generator.WhenIdleAsync();
        }

        Assert.HasCount(5, actions.Runs);
        Assert.IsTrue(actions.Runs.All(k => k is TrafficActionKind.AccountCreate or TrafficActionKind.ContactCreate),
            string.Join(", ", actions.Runs));
        Assert.AreEqual("Waiting for next import", state.Snapshot().Phase);

        _time.Advance(TimeSpan.FromMinutes(2));
        generator.Tick(CancellationToken.None);
        await generator.WhenIdleAsync();

        Assert.HasCount(6, actions.Runs);
    }

    [TestMethod]
    public void No_more_than_two_actions_are_in_flight()
    {
        var (state, actions, generator) = Create(blocking: true);
        state.Apply(new TrafficUpdate(true, new TrafficSettings { Pattern = TrafficPattern.Bursts, PeakPerMinute = 300 }));

        generator.Tick(CancellationToken.None);
        generator.Tick(CancellationToken.None);
        var third = generator.Tick(CancellationToken.None);

        Assert.AreEqual(2, actions.Started);
        Assert.AreEqual(TimeSpan.FromMilliseconds(100), third);
        actions.Release();
    }

    [TestMethod]
    public async Task A_failed_action_is_counted_and_the_generator_keeps_going()
    {
        var (state, actions, generator) = Create();
        actions.FailWith = new HttpRequestException("Response status code does not indicate success: 404 (Not Found).");
        state.Apply(new TrafficUpdate(true, new TrafficSettings { Pattern = TrafficPattern.Bursts, PeakPerMinute = 120 }));

        generator.Tick(CancellationToken.None);
        await generator.WhenIdleAsync();
        actions.FailWith = null;
        generator.Tick(CancellationToken.None);
        await generator.WhenIdleAsync();

        var status = state.Snapshot();
        Assert.AreEqual(1, status.Failures);
        Assert.AreEqual(1, status.Actions);
        StringAssert.Contains(status.LastError!, "404", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Stopping_halts_new_actions()
    {
        var (state, actions, generator) = Create();
        state.Apply(new TrafficUpdate(true, new TrafficSettings { Pattern = TrafficPattern.Bursts, PeakPerMinute = 120 }));
        generator.Tick(CancellationToken.None);
        await generator.WhenIdleAsync();

        state.Apply(new TrafficUpdate(false, null));
        generator.Tick(CancellationToken.None);
        await generator.WhenIdleAsync();

        Assert.HasCount(1, actions.Runs);
        Assert.IsFalse(state.Snapshot().Running);
    }

    [TestMethod]
    public void Starting_clamps_the_settings_and_resets_the_counters()
    {
        var state = new TrafficState(_time);
        state.Apply(new TrafficUpdate(true, new TrafficSettings()));
        state.RecordSuccess("Created account A");
        state.Apply(new TrafficUpdate(false, null));

        var status = state.Apply(new TrafficUpdate(true, new TrafficSettings { PeakPerMinute = 9999 }));

        Assert.IsTrue(status.Running);
        Assert.AreEqual(0, status.Actions);
        Assert.AreEqual(TrafficSettings.MaxPeakPerMinute, status.Settings.PeakPerMinute);
        Assert.AreEqual(_time.GetUtcNow(), status.StartedAt);
    }

    [TestMethod]
    public void Starting_answers_with_the_pattern_s_first_phase_not_stopped()
    {
        var state = new TrafficState(_time);

        var status = state.Apply(new TrafficUpdate(true, new TrafficSettings { Pattern = TrafficPattern.BatchImport, BatchSize = 20 }));

        Assert.AreEqual("Importing 0/20", status.Phase);
        Assert.AreEqual(status.Settings.PeakPerMinute, status.CurrentPerMinute, 0.01);
    }

    [TestMethod]
    public void The_status_places_now_in_the_cycle_for_the_preview()
    {
        var state = new TrafficState(_time);
        state.Apply(new TrafficUpdate(true, new TrafficSettings { Pattern = TrafficPattern.BusinessDay, CycleMinutes = 10 }));

        _time.Advance(TimeSpan.FromMinutes(12.5));
        var status = state.Snapshot();

        Assert.AreEqual(0.25, status.CyclePosition, 0.0001);
        Assert.HasCount(48, status.Preview);
    }

    private (TrafficState State, RecordingActions Actions, TrafficGenerator Generator) Create(bool blocking = false)
    {
        var state = new TrafficState(_time);
        var actions = new RecordingActions(blocking);
        var generator = new TrafficGenerator(state, actions, _time, NullLogger<TrafficGenerator>.Instance, new Random(42));
        return (state, actions, generator);
    }

    private sealed class RecordingActions(bool blocking) : ITrafficActions
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;

        public ConcurrentQueue<TrafficActionKind> Queue { get; } = new();

        public IReadOnlyList<TrafficActionKind> Runs => [.. Queue];

        public int Started => _started;

        public Exception? FailWith { get; set; }

        public void Release() => _gate.TrySetResult();

        public async Task<string> RunAsync(TrafficActionKind kind, TrafficSettings settings, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _started);
            if (blocking) await _gate.Task;
            if (FailWith is { } failure) throw failure;
            Queue.Enqueue(kind);
            return $"{kind} done";
        }
    }
}
