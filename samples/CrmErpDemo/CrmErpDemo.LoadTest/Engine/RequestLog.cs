using System.Collections.Concurrent;

namespace CrmErpDemo.LoadTest.Engine;

/// <summary>The outcome of one injected request.</summary>
/// <param name="Sequence">Run-wide request number.</param>
/// <param name="StepIndex">The step that issued it.</param>
/// <param name="Due">When the schedule wanted it sent, on the run clock.</param>
/// <param name="Sent">
/// When it was handed to the HTTP client, after any wait for a free connection; for a request that
/// never got one, when it gave up.
/// </param>
/// <param name="Completed">When its response (or failure) arrived, on the run clock.</param>
/// <param name="Accepted">True when the target accepted it.</param>
/// <param name="Status">The HTTP status, or 0 when no response arrived.</param>
/// <param name="Error">Why it failed, when it did.</param>
internal sealed record RequestRecord(long Sequence, int StepIndex, TimeSpan Due, TimeSpan Sent, TimeSpan Completed, bool Accepted, int Status, string? Error)
{
    /// <summary>Milliseconds from sending to the response: the target's response time, without the tool's own queue.</summary>
    public double DurationMs => (Completed - Sent).TotalMilliseconds;

    /// <summary>How long after its due time the request was sent: the scheduler's delay plus the wait for a free connection.</summary>
    public TimeSpan Lag => Sent - Due;
}

/// <summary>Request counts for one step, part of a step, or the run.</summary>
/// <param name="Issued">Requests the scheduler issued.</param>
/// <param name="Completed">Requests with an outcome.</param>
/// <param name="Accepted">Requests the target accepted.</param>
/// <param name="Failed">Requests that failed.</param>
/// <param name="Lagged">Requests sent later than the lag tolerance after their due time.</param>
internal sealed record RequestStats(long Issued, long Completed, long Accepted, long Failed, long Lagged = 0)
{
    /// <summary>Failed requests as a percentage of completed ones.</summary>
    public double FailedPercent => Completed == 0 ? 0 : 100.0 * Failed / Completed;

    /// <summary>Requests sent late as a percentage of issued ones.</summary>
    public double LagPercent => Issued == 0 ? 0 : 100.0 * Lagged / Issued;

    /// <summary>Requests issued that have no outcome yet.</summary>
    public long Unresolved => Issued - Completed;
}

/// <summary>Thread-safe record of every request the run issued and how it ended.</summary>
internal sealed class RequestLog
{
    private readonly ConcurrentQueue<RequestRecord> _records = new();
    private readonly ConcurrentQueue<SendSlot> _slots = new();
    private readonly ConcurrentDictionary<string, int> _errors = new(StringComparer.Ordinal);
    private long _issued;
    private long _completed;
    private long _failed;

    /// <summary>Requests issued so far.</summary>
    public long Issued => Interlocked.Read(ref _issued);

    /// <summary>Requests with an outcome so far.</summary>
    public long Completed => Interlocked.Read(ref _completed);

    /// <summary>Requests that failed so far.</summary>
    public long Failed => Interlocked.Read(ref _failed);

    /// <summary>Requests issued and not yet finished.</summary>
    public long InFlight => Issued - Completed;

    /// <summary>Counts a request as issued.</summary>
    public void OnIssued(SendSlot slot)
    {
        Interlocked.Increment(ref _issued);
        _slots.Enqueue(slot);
    }

    /// <summary>Records a request's outcome.</summary>
    public void OnCompleted(RequestRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _records.Enqueue(record);
        if (!record.Accepted)
        {
            Interlocked.Increment(ref _failed);
            var reason = record.Error ?? $"HTTP {record.Status}";
            _errors.AddOrUpdate(reason, 1, (_, n) => n + 1);
        }

        Interlocked.Increment(ref _completed);
    }

    /// <summary>Every finished request so far.</summary>
    public IReadOnlyList<RequestRecord> Records => _records.ToArray();

    /// <summary>Failure reasons and how often each occurred.</summary>
    public IReadOnlyDictionary<string, int> Errors => new Dictionary<string, int>(_errors, StringComparer.Ordinal);

    /// <summary>
    /// Counts for one step: all of it, or only the requests due at or after <paramref name="dueFrom"/>
    /// (the part the stop rule judges). <paramref name="lagTolerance"/> is how late a request may be
    /// sent and still count as on time; null counts no lag, as for a burst, which has no schedule.
    /// </summary>
    public RequestStats StatsFor(int stepIndex, TimeSpan? dueFrom = null, TimeSpan? lagTolerance = null)
    {
        var from = dueFrom ?? TimeSpan.MinValue;
        var records = _records.Where(r => r.StepIndex == stepIndex && r.Due >= from).ToList();
        var accepted = records.Count(r => r.Accepted);
        return new RequestStats(
            _slots.Count(s => s.StepIndex == stepIndex && s.Due >= from),
            records.Count,
            accepted,
            records.Count - accepted,
            lagTolerance is { } tolerance ? records.Count(r => r.Lag > tolerance) : 0);
    }

    /// <summary>Counts for the whole run.</summary>
    public RequestStats Totals() => new(Issued, Completed, Completed - Failed, Failed);
}
