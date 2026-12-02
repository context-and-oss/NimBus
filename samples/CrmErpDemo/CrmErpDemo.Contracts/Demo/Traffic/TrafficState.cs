namespace CrmErpDemo.Contracts.Demo.Traffic;

/// <summary>A change from the admin panel: start or stop, optionally with new settings.</summary>
/// <param name="Running">Whether the traffic should run.</param>
/// <param name="Settings">New settings, or null to keep the current ones.</param>
public sealed record TrafficUpdate(bool Running, TrafficSettings? Settings);

/// <summary>What the admin panel shows about one API's simulated traffic.</summary>
/// <param name="Running">Whether the traffic runs.</param>
/// <param name="Settings">The settings in effect.</param>
/// <param name="StartedAt">When the current run (or its latest settings) started.</param>
/// <param name="Actions">Actions completed in the current run.</param>
/// <param name="Failures">Actions the API rejected in the current run.</param>
/// <param name="CurrentPerMinute">The rate the pattern asks for now.</param>
/// <param name="Phase">Where the pattern is now, such as "10:24 Morning peak".</param>
/// <param name="LastAction">The latest completed action.</param>
/// <param name="LastError">The latest rejection.</param>
/// <param name="Preview">The pattern over one cycle, for the panel's chart.</param>
/// <param name="CyclePosition">How far into the current cycle now is, from 0 to 1.</param>
public sealed record TrafficStatus(
    bool Running,
    TrafficSettings Settings,
    DateTimeOffset? StartedAt,
    long Actions,
    long Failures,
    double CurrentPerMinute,
    string Phase,
    string? LastAction,
    string? LastError,
    IReadOnlyList<double> Preview,
    double CyclePosition);

/// <summary>
/// One API's simulated traffic: the settings the admin panel chose and what the generator did.
/// Held in memory, so an API restart stops the traffic, like the demo's other toggles.
/// </summary>
public sealed class TrafficState(TimeProvider time)
{
    private readonly object _gate = new();
    private TrafficSettings _settings = new();
    private bool _running;
    private DateTimeOffset? _startedAt;
    private long _version;
    private long _actions;
    private long _failures;
    private string? _lastAction;
    private string? _lastError;
    private TrafficRate _rate = new(0, "Stopped");
    private TaskCompletionSource _changed = NewSignal();

    /// <summary>The settings and run the generator follows.</summary>
    /// <param name="Running">Whether the traffic runs.</param>
    /// <param name="Settings">The settings in effect.</param>
    /// <param name="StartedAt">The start of the current cycle count.</param>
    /// <param name="Version">Changes whenever the run or the settings change.</param>
    public readonly record struct Run(bool Running, TrafficSettings Settings, DateTimeOffset StartedAt, long Version);

    /// <summary>Completes when the next change is applied; the generator waits on it.</summary>
    public Task Changed
    {
        get
        {
            lock (_gate) return _changed.Task;
        }
    }

    /// <summary>The run the generator follows.</summary>
    public Run Current
    {
        get
        {
            lock (_gate) return new Run(_running, _settings, _startedAt ?? time.GetUtcNow(), _version);
        }
    }

    /// <summary>
    /// Applies a change from the admin panel. Starting, or new settings while running, restarts
    /// the pattern's cycle; starting from stopped also resets the counters.
    /// </summary>
    public TrafficStatus Apply(TrafficUpdate update)
    {
        TaskCompletionSource changed;
        lock (_gate)
        {
            var settings = update.Settings?.Clamped() ?? _settings;
            if (update.Running && (!_running || settings != _settings))
            {
                // The cycle starts now; answer with its first phase until the generator's next step.
                _startedAt = time.GetUtcNow();
                _rate = TrafficCurve.RateAt(settings, TimeSpan.Zero);
            }

            if (update.Running && !_running)
            {
                _actions = 0;
                _failures = 0;
                _lastAction = null;
                _lastError = null;
            }

            if (!update.Running) _rate = new TrafficRate(0, "Stopped");
            _settings = settings;
            _running = update.Running;
            _version++;
            changed = _changed;
            _changed = NewSignal();
        }

        changed.TrySetResult();
        return Snapshot();
    }

    /// <summary>The current status for the admin panel.</summary>
    public TrafficStatus Snapshot()
    {
        lock (_gate)
        {
            var position = 0.0;
            if (_running && _startedAt is { } startedAt)
            {
                var cycle = TrafficCurve.CycleLength(_settings);
                position = (double)((time.GetUtcNow() - startedAt).Ticks % cycle.Ticks) / cycle.Ticks;
            }

            return new TrafficStatus(
                _running, _settings, _startedAt, _actions, _failures, _rate.PerMinute, _rate.Phase,
                _lastAction, _lastError, TrafficCurve.Preview(_settings), position);
        }
    }

    /// <summary>Records the rate the pattern asks for now.</summary>
    public void ReportRate(TrafficRate rate)
    {
        lock (_gate) _rate = rate;
    }

    /// <summary>Records a completed action.</summary>
    public void RecordSuccess(string description)
    {
        lock (_gate)
        {
            _actions++;
            _lastAction = description;
        }
    }

    /// <summary>Records an action the API rejected.</summary>
    public void RecordFailure(string error)
    {
        lock (_gate)
        {
            _failures++;
            _lastError = error;
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
