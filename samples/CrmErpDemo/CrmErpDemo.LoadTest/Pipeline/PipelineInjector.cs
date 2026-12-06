using System.Text;
using CrmErpDemo.Contracts.LoadTest;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Injection;
using Newtonsoft.Json;

namespace CrmErpDemo.LoadTest.Pipeline;

/// <summary>
/// The <c>pipeline</c> path: one <see cref="LoadTestMessage"/> published on
/// <see cref="LoadSourceEndpoint"/> per transaction. The message id is <c>lt-{runId}-{n}</c>.
/// </summary>
/// <remarks>
/// At most <c>maxInFlight</c> publishes run at a time, and a publish waits here for its turn, where
/// the wait is measured, as <see cref="RoundTripInjector"/> does for requests. With a fixed number of
/// sessions, the publishes of one session also go out one after another: sent side by side they
/// could reach the broker in either order, and the ordering check would then report the tool's own
/// race. A session is therefore offered at most one publish at a time, and a rate one session
/// cannot take shows up as send lag.
/// </remarks>
internal sealed class PipelineInjector : ILoadInjector
{
    private readonly IPipelineTransport _transport;
    private readonly string _runId;
    private readonly PipelineOptions _options;
    private readonly IReadOnlyDictionary<int, int> _payloadByStep;
    private readonly ILoadClock _clock;
    private readonly RequestLog _log;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SemaphoreSlim _admission;
    private readonly TimeSpan _admissionTimeout;
    private readonly KeyedSendOrder _order = new();
    private readonly Dictionary<int, string?> _paddings = [];
    private readonly int _baseBytes;

    /// <summary>Creates the injector.</summary>
    /// <param name="transport">The started transport.</param>
    /// <param name="runId">The run id that tags every message.</param>
    /// <param name="options">Sessions, payload size and handler delay.</param>
    /// <param name="payloadByStep">Payload sizes for the steps that set their own (the <c>payload</c> scenario).</param>
    /// <param name="clock">The run clock.</param>
    /// <param name="log">Where every publish and its outcome is recorded.</param>
    /// <param name="utcNow">The clock <see cref="LoadTestMessage.SentAtUtc"/> is stamped with; the sink's recorder uses the same one.</param>
    /// <param name="maxInFlight">Most publishes in flight at once.</param>
    /// <param name="admissionTimeout">How long a publish waits for its turn before it is given up.</param>
    public PipelineInjector(
        IPipelineTransport transport, string runId, PipelineOptions options, IReadOnlyDictionary<int, int> payloadByStep,
        ILoadClock clock, RequestLog log, Func<DateTimeOffset> utcNow, int maxInFlight, TimeSpan admissionTimeout)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInFlight, 1);
        _transport = transport;
        _runId = runId;
        _options = options;
        _payloadByStep = payloadByStep;
        _clock = clock;
        _log = log;
        _utcNow = utcNow;
        _admission = new SemaphoreSlim(maxInFlight, maxInFlight);
        _admissionTimeout = admissionTimeout;
        _baseBytes = Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(Build(new SendSlot(999_999, 0, default, default), null)));
    }

    /// <summary>The session of the <paramref name="sequence"/>th message.</summary>
    public string SessionFor(long sequence) => _options.Sessions == 0
        ? LoadTestSettings.NamePrefix(_runId) + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : LoadTestSettings.NamePrefix(_runId) + "s" + (sequence % _options.Sessions).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The position of the <paramref name="sequence"/>th message within its session, from one.</summary>
    public long SessionSequenceFor(long sequence) => _options.Sessions == 0 ? 1 : (sequence / _options.Sessions) + 1;

    /// <inheritdoc />
    public Task Fire(SendSlot slot, CancellationToken cancellationToken)
    {
        _log.OnIssued(slot);
        // One deadline from the moment it is issued covers the wait for the session's earlier
        // publishes and the wait for a publish slot.
        var deadline = _clock.Elapsed + _admissionTimeout;
        // Queued here, on the scheduler's thread, so a session's publishes keep their fire order.
        return _options.Sessions == 0
            ? SendAsync(slot, deadline, cancellationToken)
            : _order.Enqueue(SessionFor(slot.Sequence), () => SendAsync(slot, deadline, cancellationToken));
    }

    /// <inheritdoc />
    public void Dispose() => _admission.Dispose();

    private async Task SendAsync(SendSlot slot, TimeSpan deadline, CancellationToken cancellationToken)
    {
        // Leave the scheduler's thread at once, so issuing the next publish never waits on this one.
        await Task.Yield();
        var remaining = deadline - _clock.Elapsed;
        if (remaining <= TimeSpan.Zero)
        {
            Fail(slot, _clock.Elapsed, $"waited {_admissionTimeout.TotalSeconds:0} s for the earlier publishes of its session");
            return;
        }

        bool admitted;
        try
        {
            admitted = await _admission.WaitAsync(remaining, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Fail(slot, _clock.Elapsed, "cancelled before it was sent");
            return;
        }

        if (!admitted)
        {
            Fail(slot, _clock.Elapsed, $"no free publish slot within {_admissionTimeout.TotalSeconds:0} s");
            return;
        }

        var sent = _clock.Elapsed;
        try
        {
            var message = Build(slot, PaddingFor(slot.StepIndex));
            message.SentAtUtc = _utcNow();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_admissionTimeout);
            await _transport.PublishAsync(message, LoadTestSettings.AccountName(_runId, slot.Sequence), timeout.Token);
            _log.OnCompleted(new RequestRecord(slot.Sequence, slot.StepIndex, slot.Due, sent, _clock.Elapsed, true, 0, null));
        }
        catch (OperationCanceledException)
        {
            Fail(slot, sent, "timeout or cancelled");
        }
#pragma warning disable CA1031 // Any failure to publish is one failed unit of load, whatever the transport threw.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            Fail(slot, sent, $"{exception.GetType().Name}: {FirstLine(exception.Message)}");
        }
        finally
        {
            _admission.Release();
        }
    }

    private LoadTestMessage Build(SendSlot slot, string? padding) => new()
    {
        RunId = _runId,
        Sequence = slot.Sequence,
        SessionKey = SessionFor(slot.Sequence),
        SessionSequence = SessionSequenceFor(slot.Sequence),
        HandlerMs = _options.HandlerMs,
        Padding = padding,
    };

    // The padding brings the serialized event to the payload size; it is ASCII, one byte a character.
    private string? PaddingFor(int stepIndex)
    {
        var bytes = _payloadByStep.TryGetValue(stepIndex, out var forStep) ? forStep : _options.PayloadBytes;
        lock (_paddings)
        {
            if (_paddings.TryGetValue(bytes, out var cached)) return cached;
            var padding = bytes > _baseBytes ? new string('x', bytes - _baseBytes) : null;
            _paddings[bytes] = padding;
            return padding;
        }
    }

    private void Fail(SendSlot slot, TimeSpan sent, string reason) =>
        _log.OnCompleted(new RequestRecord(slot.Sequence, slot.StepIndex, slot.Due, sent, _clock.Elapsed, false, 0, reason));

    private static string FirstLine(string text)
    {
        var end = text.AsSpan().IndexOfAny('\r', '\n');
        return end < 0 ? text : text[..end];
    }
}
