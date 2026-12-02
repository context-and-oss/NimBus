using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CrmErpDemo.Contracts.Demo.Traffic;

/// <summary>
/// Plays simulated users against one demo API: follows the selected pattern's rate with a human
/// ±30% jitter, keeps at most two actions in flight, and records what happened in
/// <see cref="TrafficState"/>. Runs whether or not a browser is open.
/// </summary>
public sealed partial class TrafficGenerator(
    TrafficState state,
    ITrafficActions actions,
    TimeProvider time,
    ILogger<TrafficGenerator> logger,
    Random random) : BackgroundService
{
    private const int MaxInFlight = 2;
    private static readonly TimeSpan Stopped = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Paused = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Busy = TimeSpan.FromMilliseconds(100);

    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private long _version = -1;
    private long _cycle = -1;
    private int _actionsThisCycle;

    /// <summary>Creates the generator with a shared random source.</summary>
    public TrafficGenerator(TrafficState state, ITrafficActions actions, TimeProvider time, ILogger<TrafficGenerator> logger)
        : this(state, actions, time, logger, Random.Shared)
    {
    }

    /// <summary>
    /// Takes one scheduling step: starts an action when the pattern asks for one and a slot is free,
    /// and returns how long to wait before the next step.
    /// </summary>
    public TimeSpan Tick(CancellationToken cancellationToken)
    {
        var run = state.Current;
        if (run.Version != _version)
        {
            _version = run.Version;
            _cycle = -1;
            LogChanged(logger, run.Running ? "running" : "stopped", run.Settings.Pattern, run.Settings.PeakPerMinute);
        }

        if (!run.Running) return Stopped;

        var elapsed = time.GetUtcNow() - run.StartedAt;
        var cycle = TrafficCurve.CycleIndex(run.Settings, elapsed);
        if (cycle != _cycle)
        {
            _cycle = cycle;
            _actionsThisCycle = 0;
        }

        var rate = TrafficCurve.RateAt(run.Settings, elapsed, _actionsThisCycle);
        state.ReportRate(rate);
        if (rate.PerMinute <= 0) return Paused;
        if (_inFlight.Count >= MaxInFlight) return Busy;

        _actionsThisCycle++;
        var kind = TrafficMix.Pick(run.Settings.Pattern, random.NextDouble());
        var task = RunAsync(kind, run.Settings, cancellationToken);
        _inFlight.TryAdd(task, 0);
        _ = task.ContinueWith(t => _inFlight.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        return TimeSpan.FromMinutes(1 / rate.PerMinute) * (0.7 + random.NextDouble() * 0.6);
    }

    /// <summary>Completes when every action started so far has finished.</summary>
    public Task WhenIdleAsync() => Task.WhenAll(_inFlight.Keys);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // Wake early when the panel changes the run, so a new pattern applies at once.
            var changed = state.Changed;
            var wait = Tick(stoppingToken);
            await Task.WhenAny(changed, Task.Delay(wait, time, stoppingToken)).ConfigureAwait(false);
        }

        await WhenIdleAsync().ConfigureAwait(false);
    }

    private async Task RunAsync(TrafficActionKind kind, TrafficSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            state.RecordSuccess(await actions.RunAsync(kind, settings, cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down.
        }
#pragma warning disable CA1031 // A simulated user's failed action must never stop the traffic.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // Expected now and then: two actions racing to delete the same row answer 404, and
            // erp-web's service mode answers 503. Recorded for the panel, logged quietly.
            state.RecordFailure($"{kind}: {exception.Message}");
            LogFailed(logger, kind, exception.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Simulated traffic {State}: {Pattern} up to {PeakPerMinute}/min")]
    private static partial void LogChanged(ILogger logger, string state, TrafficPattern pattern, int peakPerMinute);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Simulated {Kind} failed: {Error}")]
    private static partial void LogFailed(ILogger logger, TrafficActionKind kind, string error);
}
