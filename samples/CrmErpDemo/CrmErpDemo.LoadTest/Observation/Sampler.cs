using System.Collections.Concurrent;
using CrmErpDemo.LoadTest.Engine;

namespace CrmErpDemo.LoadTest.Observation;

/// <summary>
/// Takes a <see cref="Sample"/> every interval (5 s by default) while a run sends and drains: the
/// broker's queues, erp-api's outbox and the Monitor feed, read side by side. An observer that fails
/// or times out leaves its part of the sample empty; the run goes on.
/// </summary>
internal sealed class Sampler : IAsyncDisposable
{
    private readonly ILoadClock _clock;
    private readonly TimeSpan _interval;
    private readonly IBrokerObserver _broker;
    private readonly TargetApiClient _api;
    private readonly MonitorFeedClient _monitor;
    private readonly RequestLog _log;
    private readonly Action<Sample>? _onSample;
    private readonly Func<long>? _sinkHandled;
    private readonly ConcurrentQueue<Sample> _samples = new();
    private readonly ConcurrentDictionary<string, string> _lastErrors = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private volatile State _state = new("send", null, 0);

    /// <summary>Creates the sampler; <see cref="Start"/> begins sampling.</summary>
    public Sampler(
        ILoadClock clock, TimeSpan interval, IBrokerObserver broker, TargetApiClient api, MonitorFeedClient monitor,
        RequestLog log, Action<Sample>? onSample, Func<long>? sinkHandled = null)
    {
        _sinkHandled = sinkHandled;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        _clock = clock;
        _interval = interval;
        _broker = broker;
        _api = api;
        _monitor = monitor;
        _log = log;
        _onSample = onSample;
    }

    /// <summary>Every sample so far, oldest first.</summary>
    public IReadOnlyList<Sample> Samples => _samples.ToArray();

    /// <summary>The last error of each observer that failed at least once.</summary>
    public IReadOnlyDictionary<string, string> ObserverErrors => new Dictionary<string, string>(_lastErrors, StringComparer.Ordinal);

    /// <summary>Marks the samples that follow as taken during a step.</summary>
    public void SetSending(int stepIndex, double rate) => _state = new State("send", stepIndex, rate);

    /// <summary>Marks the samples that follow as taken during the drain.</summary>
    public void SetDraining() => _state = new State("drain", null, 0);

    /// <summary>Marks the samples that follow as taken while the run waits for the queues to empty between two steps.</summary>
    public void SetSettling() => _state = new State("settle", null, 0);

    /// <summary>Starts sampling on the interval.</summary>
    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    /// <summary>Stops sampling and waits for the sample in progress.</summary>
    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            try
            {
                await _loop;
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
        }
    }

    /// <summary>Takes one sample now (also used for the baseline before a run).</summary>
    public async Task<Sample> TakeAsync(CancellationToken cancellationToken)
    {
        var state = _state;
        var at = _clock.Elapsed;
        var timeout = _interval < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : _interval;
        var broker = ObserveAsync("broker", ct => _broker.ReadAsync(ct), timeout, cancellationToken);
        var outbox = ObserveAsync("outbox", ct => _api.GetOutboxAsync(ct), timeout, cancellationToken);
        var monitorStarted = _clock.Elapsed;
        var monitorDone = TimeSpan.Zero;
        var monitor = ObserveAsync(
            "monitor",
            async ct =>
            {
                var status = await _monitor.GetStatusAsync(ct);
                monitorDone = _clock.Elapsed;
                return status;
            },
            timeout,
            cancellationToken);
        await Task.WhenAll(broker, outbox, monitor);
        return new Sample(
            at, state.Phase, state.StepIndex, state.Rate,
            _log.Issued, _log.Completed, _log.Failed,
            broker.Result, outbox.Result?.Pending, outbox.Result?.Parked, monitor.Result?.Endpoints)
        {
            MonitorReadMs = monitor.Result is null ? null : (monitorDone - monitorStarted).TotalMilliseconds,
            SinkHandled = _sinkHandled?.Invoke(),
        };
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stop.Dispose();
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        var next = _clock.Elapsed;
        while (!cancellationToken.IsCancellationRequested)
        {
            await _clock.WaitUntilAsync(next, cancellationToken);
            var sample = await TakeAsync(cancellationToken);
            _samples.Enqueue(sample);
            _onSample?.Invoke(sample);

            // Keep to the grid; skip slots a slow read overran instead of sampling twice in a row.
            next += _interval;
            while (next <= _clock.Elapsed) next += _interval;
        }
    }

    private async Task<T?> ObserveAsync<T>(string name, Func<CancellationToken, Task<T>> read, TimeSpan timeout, CancellationToken cancellationToken)
        where T : class
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);
        try
        {
            return await read(linked.Token);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _lastErrors[name] = exception is OperationCanceledException ? $"no answer within {timeout.TotalSeconds:0} s" : exception.Message;
            return null;
        }
    }

    private sealed record State(string Phase, int? StepIndex, double Rate);
}
