using System.Diagnostics;

namespace CrmErpDemo.LoadTest.Engine;

/// <summary>Time as the scheduler sees it. Tests substitute a manual clock.</summary>
internal interface ILoadClock
{
    /// <summary>Time since the clock started.</summary>
    TimeSpan Elapsed { get; }

    /// <summary>Returns once <see cref="Elapsed"/> has reached <paramref name="due"/>; at once if it has.</summary>
    ValueTask WaitUntilAsync(TimeSpan due, CancellationToken cancellationToken);
}

/// <summary>The real clock: a <see cref="Stopwatch"/> and <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</summary>
internal sealed class StopwatchClock : ILoadClock
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

    /// <inheritdoc />
    public TimeSpan Elapsed => _stopwatch.Elapsed;

    /// <inheritdoc />
    public async ValueTask WaitUntilAsync(TimeSpan due, CancellationToken cancellationToken)
    {
        var remaining = due - _stopwatch.Elapsed;
        if (remaining > TimeSpan.FromMilliseconds(1))
            await Task.Delay(remaining, cancellationToken);
    }
}

/// <summary>A request the scheduler issued.</summary>
/// <param name="Sequence">Run-wide request number, from zero.</param>
/// <param name="StepIndex">The step the request belongs to.</param>
/// <param name="Due">When it was due, on the run clock.</param>
/// <param name="Issued">When it was actually issued.</param>
internal readonly record struct SendSlot(long Sequence, int StepIndex, TimeSpan Due, TimeSpan Issued);

/// <summary>What happened while one step was dispatched.</summary>
/// <param name="StepIndex">The step.</param>
/// <param name="StartedAt">The step's start on the run clock.</param>
/// <param name="EndedAt">The step's end on the run clock.</param>
/// <param name="Issued">Requests issued.</param>
/// <param name="Lagged">Requests issued later than the lag tolerance allows.</param>
/// <param name="MaxLag">The largest delay between a request's due time and its issue.</param>
/// <param name="FirstSequence">The sequence number of the step's first request.</param>
/// <param name="Stopped">True when the step was cut short.</param>
internal sealed record StepDispatch(
    int StepIndex, TimeSpan StartedAt, TimeSpan EndedAt, long Issued, long Lagged, TimeSpan MaxLag, long FirstSequence, bool Stopped)
{
    /// <summary>Lagged requests as a percentage of issued ones.</summary>
    public double LagPercent => Issued == 0 ? 0 : 100.0 * Lagged / Issued;
}

/// <summary>
/// Issues requests at the scheduled rate whether or not earlier ones have finished (open-loop, plan
/// Decision 3). Due times are absolute, so a slow moment does not shift later requests: the
/// scheduler catches up, and counts every request it issued later than the tolerance. That is the
/// scheduler's share of send lag; the run's send lag is counted where each request was sent, after
/// any wait for a free connection (<see cref="RequestRecord.Lag"/>).
/// </summary>
/// <param name="clock">The run clock.</param>
/// <param name="lagTolerance">How late a request may be issued and still count as on time.</param>
internal sealed class OpenLoopScheduler(ILoadClock clock, TimeSpan lagTolerance)
{
    /// <summary>
    /// Dispatches one step. <paramref name="fire"/> must start the request and return without
    /// waiting for it. A rate step then waits out its full duration, so the next step starts on time.
    /// Cancelling <paramref name="stop"/> ends the step early without an exception.
    /// </summary>
    public async Task<StepDispatch> RunStepAsync(RateStep step, long firstSequence, Action<SendSlot> fire, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(fire);

        var start = clock.Elapsed;
        long issued = 0, lagged = 0;
        var maxLag = TimeSpan.Zero;
        var count = step.RequestCount;
        var stopped = false;
        try
        {
            for (long i = 0; i < count; i++)
            {
                stop.ThrowIfCancellationRequested();
                var due = start + step.DueOffset(i);
                await clock.WaitUntilAsync(due, stop);
                var now = clock.Elapsed;
                var lag = now - due;
                if (lag > maxLag) maxLag = lag;
                // A burst has no schedule to keep, so it has no lag.
                if (!step.IsBurst && lag > lagTolerance) lagged++;
                fire(new SendSlot(firstSequence + i, step.Index, due, now));
                issued++;
            }

            if (!step.IsBurst)
                await clock.WaitUntilAsync(start + step.Duration, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            stopped = true;
        }

        return new StepDispatch(step.Index, start, clock.Elapsed, issued, lagged, maxLag, firstSequence, stopped);
    }
}
