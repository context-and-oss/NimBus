using System.Collections.Concurrent;

namespace CrmErpDemo.LoadTest.Engine;

/// <summary>The outcome of one injected request.</summary>
/// <param name="Sequence">Run-wide request number.</param>
/// <param name="StepIndex">The step that issued it.</param>
/// <param name="Issued">When it was issued, on the run clock.</param>
/// <param name="Completed">When its response (or failure) arrived, on the run clock.</param>
/// <param name="Accepted">True when the target accepted it.</param>
/// <param name="Status">The HTTP status, or 0 when no response arrived.</param>
/// <param name="Error">Why it failed, when it did.</param>
internal sealed record RequestRecord(long Sequence, int StepIndex, TimeSpan Issued, TimeSpan Completed, bool Accepted, int Status, string? Error)
{
    /// <summary>Milliseconds from issue to response.</summary>
    public double DurationMs => (Completed - Issued).TotalMilliseconds;
}

/// <summary>Request counts for one step, or for the run.</summary>
internal sealed record RequestStats(long Issued, long Completed, long Accepted, long Failed)
{
    /// <summary>Failed requests as a percentage of completed ones.</summary>
    public double FailedPercent => Completed == 0 ? 0 : 100.0 * Failed / Completed;
}

/// <summary>Thread-safe record of every request the run issued and how it ended.</summary>
internal sealed class RequestLog
{
    private readonly ConcurrentQueue<RequestRecord> _records = new();
    private readonly ConcurrentDictionary<int, long> _issuedPerStep = new();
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
        _issuedPerStep.AddOrUpdate(slot.StepIndex, 1, (_, n) => n + 1);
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

    /// <summary>Counts for one step.</summary>
    public RequestStats StatsFor(int stepIndex)
    {
        var records = _records.Where(r => r.StepIndex == stepIndex).ToList();
        var accepted = records.Count(r => r.Accepted);
        return new RequestStats(
            _issuedPerStep.GetValueOrDefault(stepIndex),
            records.Count,
            accepted,
            records.Count - accepted);
    }

    /// <summary>Counts for the whole run.</summary>
    public RequestStats Totals() => new(Issued, Completed, Completed - Failed, Failed);
}
