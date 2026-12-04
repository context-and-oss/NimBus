using System.Globalization;

namespace CrmErpDemo.LoadTest.Pipeline;

/// <summary>What the command line says about the <c>pipeline</c> path: the messages and the sink that handles them.</summary>
/// <param name="Sessions">
/// How many session keys the messages rotate over. Zero gives every message a session of its own,
/// which is what the demo's adapters do (one session per account).
/// </param>
/// <param name="PayloadBytes">The size each message is padded to; zero for no padding.</param>
/// <param name="HandlerMs">How long the sink's handler waits before it returns.</param>
/// <param name="SinkSessions">The sink receiver's <c>MaxConcurrentSessions</c>.</param>
/// <param name="SinkPrefetch">The sink receiver's <c>PrefetchCount</c>.</param>
/// <param name="SinkIdle">The sink receiver's <c>SessionIdleTimeout</c>.</param>
internal sealed record PipelineOptions(int Sessions, int PayloadBytes, int HandlerMs, int SinkSessions, int SinkPrefetch, TimeSpan SinkIdle)
{
    /// <summary>The largest payload the tool sends: under the emulator's and Service Bus Standard's 256 KiB message limit.</summary>
    public const int MaxPayloadBytes = 200 * 1024;

    /// <summary>
    /// The defaults: a session per message, no padding, a no-op handler, and a sink with the
    /// <c>tuned</c> preset's receiver settings (64 sessions, 1 s idle timeout, prefetch 0).
    /// </summary>
    public static readonly PipelineOptions Default = new(0, 0, 0, 64, 0, TimeSpan.FromSeconds(1));

    /// <summary>Refuses values the path cannot run with.</summary>
    public void Validate()
    {
        if (Sessions < 0) throw new LoadTestException("--sessions must be 0 (a session per message) or more.");
        if (PayloadBytes is < 0 or > MaxPayloadBytes)
            throw new LoadTestException($"--payload-bytes must be between 0 and {MaxPayloadBytes} (200 KiB): a message has a 256 KiB limit on the emulator and on Service Bus Standard.");
        if (HandlerMs is < 0 or > 600_000) throw new LoadTestException("--handler-ms must be between 0 and 600000.");
        if (SinkSessions < 1) throw new LoadTestException("--sink-sessions must be 1 or more.");
        if (SinkPrefetch < 0) throw new LoadTestException("--sink-prefetch must be 0 or more.");
        if (SinkIdle <= TimeSpan.Zero) throw new LoadTestException("--sink-idle-ms must be more than 0.");
    }

    /// <summary>The messages, for the report: sessions, payload and handler time.</summary>
    public string DescribeMessages() => string.Create(
        CultureInfo.InvariantCulture,
        $"{(Sessions == 0 ? "a session per message" : $"{Sessions} sessions")}, payload {(PayloadBytes == 0 ? "not padded" : $"{PayloadBytes} bytes")}, handler {HandlerMs} ms");

    /// <summary>The sink's receiver settings, for the report.</summary>
    public string DescribeSink() => string.Create(
        CultureInfo.InvariantCulture, $"sessions {SinkSessions}, idle {SinkIdle:c}, prefetch {SinkPrefetch}");

    /// <summary>Both, one per line, for the console.</summary>
    public string Describe() => $"Messages: {DescribeMessages()}\nSink: {DescribeSink()}";
}
