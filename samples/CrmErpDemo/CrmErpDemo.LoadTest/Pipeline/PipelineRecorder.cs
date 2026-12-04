using CrmErpDemo.Contracts.LoadTest;

namespace CrmErpDemo.LoadTest.Pipeline;

/// <summary>What the sink saw of a run, read after the drain.</summary>
/// <param name="Handled">Distinct messages of the run the sink handled.</param>
/// <param name="Duplicates">Deliveries of a message the sink had already handled.</param>
/// <param name="OutOfOrder">Messages handled before an earlier message of their session.</param>
/// <param name="Foreign">Messages of another run the sink received (left over on the subscription).</param>
/// <param name="Sessions">Distinct sessions seen.</param>
/// <param name="Examples">The first few duplicates and ordering faults, for the report.</param>
internal sealed record PipelineResult(long Handled, long Duplicates, long OutOfOrder, long Foreign, int Sessions, IReadOnlyList<string> Examples)
{
    /// <summary>
    /// Sequence numbers of publishes the broker accepted that the sink never handled, lowest first.
    /// Null when the two were not compared one by one; the counts are then all there is.
    /// </summary>
    public IReadOnlyList<long>? Missing { get; init; }

    /// <summary>
    /// Messages the sink handled although their publish reported a failure, such as a timeout after
    /// the broker had taken the message. Not a loss, but equal counts can hide a loss behind one.
    /// </summary>
    public long HandledUnaccepted { get; init; }

    /// <summary>Sets <see cref="Missing"/> and <see cref="HandledUnaccepted"/> from the publishes the broker accepted.</summary>
    public PipelineResult ComparedWith(IEnumerable<long> acceptedSequences, IReadOnlyCollection<long> handledSequences)
    {
        ArgumentNullException.ThrowIfNull(acceptedSequences);
        ArgumentNullException.ThrowIfNull(handledSequences);
        var handled = handledSequences.ToHashSet();
        var accepted = acceptedSequences.ToHashSet();
        return this with
        {
            Missing = accepted.Where(sequence => !handled.Contains(sequence)).Order().ToList(),
            HandledUnaccepted = handled.Count(sequence => !accepted.Contains(sequence)),
        };
    }
}

/// <summary>
/// Records every message the sink handles: its latency from the publish, whether it was handled
/// before, and whether its session reached it in order. Publisher and sink share this process, so
/// both timestamps come from one clock.
/// </summary>
/// <param name="runId">The run whose messages count; any other is a leftover.</param>
/// <param name="utcNow">The clock the publisher stamped <see cref="LoadTestMessage.SentAtUtc"/> with.</param>
internal sealed class PipelineRecorder(string runId, Func<DateTimeOffset> utcNow)
{
    private const int MaxExamples = 5;
    private readonly Lock _lock = new();
    private readonly Dictionary<long, double> _latencyBySequence = [];
    private readonly Dictionary<string, long> _lastBySession = new(StringComparer.Ordinal);
    private readonly List<string> _examples = [];
    private long _duplicates;
    private long _outOfOrder;
    private long _foreign;

    /// <summary>Distinct messages of the run handled so far.</summary>
    public long Handled
    {
        get
        {
            lock (_lock) return _latencyBySequence.Count;
        }
    }

    /// <summary>Records one handled message. Call it when the handler is about to return.</summary>
    public void OnHandled(LoadTestMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var latencyMs = (utcNow() - message.SentAtUtc).TotalMilliseconds;
        lock (_lock)
        {
            if (!string.Equals(message.RunId, runId, StringComparison.Ordinal))
            {
                _foreign++;
                return;
            }

            if (!_latencyBySequence.TryAdd(message.Sequence, latencyMs))
            {
                _duplicates++;
                Example($"message {message.Sequence} of session {message.SessionKey} was handled again");
                return;
            }

            // A session's messages carry 1, 2, 3, … in publish order. One that arrives below the
            // highest seen was overtaken by a later message.
            var last = _lastBySession.GetValueOrDefault(message.SessionKey);
            if (message.SessionSequence < last)
            {
                _outOfOrder++;
                Example($"session {message.SessionKey}: message {message.SessionSequence} was handled after message {last}");
            }
            else
            {
                _lastBySession[message.SessionKey] = message.SessionSequence;
            }
        }
    }

    /// <summary>Latency from publish to the end of the handler, per message of the run, in milliseconds.</summary>
    public Dictionary<long, double> Latencies()
    {
        lock (_lock) return new Dictionary<long, double>(_latencyBySequence);
    }

    /// <summary>The counts so far.</summary>
    public PipelineResult Result()
    {
        lock (_lock)
            return new PipelineResult(_latencyBySequence.Count, _duplicates, _outOfOrder, _foreign, _lastBySession.Count, [.. _examples]);
    }

    private void Example(string text)
    {
        if (_examples.Count < MaxExamples) _examples.Add(text);
    }
}
