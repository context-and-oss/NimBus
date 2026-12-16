using System;

namespace NimBus.SDK.Hosting;

/// <summary>
/// Configuration options for the NimBus receiver hosted service.
/// </summary>
public class NimBusReceiverOptions
{
    /// <summary>
    /// The Service Bus topic name to receive messages from.
    /// </summary>
    public string TopicName { get; set; } = string.Empty;

    /// <summary>
    /// The subscription name within the topic.
    /// </summary>
    public string SubscriptionName { get; set; } = string.Empty;

    /// <summary>
    /// Restricts this receiver to an allow-list of event types and refuses operator commands and
    /// redelivery state. Set it on every receiver that reads a topic other than the endpoint's own,
    /// where senders outside the platform decide what arrives. Default: <c>null</c>, which hands
    /// every message to the subscriber pipeline as the endpoint's own subscription does.
    /// </summary>
    /// <remarks>See <see cref="ExternalIngressOptions"/> for what is accepted.</remarks>
    public ExternalIngressOptions? ExternalIngress { get; set; }

    /// <summary>
    /// Maximum number of concurrent sessions to process. Default: 8.
    /// </summary>
    public int MaxConcurrentSessions { get; set; } = 8;

    /// <summary>
    /// Maximum duration for automatic lock renewal. Default: 5 minutes.
    /// </summary>
    public TimeSpan MaxAutoLockRenewalDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a session receiver waits for the next message on a drained session before it
    /// releases the session and takes another one. Default: 30 seconds.
    /// </summary>
    /// <remarks>
    /// An event without a session key gets a session of its own, so most sessions hold a single
    /// message, and each one keeps its slot for this long after its last message. With short
    /// sessions, throughput is therefore about <see cref="MaxConcurrentSessions"/> / (handler time
    /// + this timeout): at the default, 8 sessions come to roughly 0.3 messages per second. Set
    /// about 1 second for such workloads. Keep a longer timeout only for long-lived sessions whose
    /// messages arrive further apart than this, where holding the session is cheaper than accepting
    /// it again. The default becomes 1 second in the next major version.
    /// </remarks>
    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Number of messages fetched into memory ahead of processing. Default: 0 (disabled).
    /// </summary>
    /// <remarks>
    /// Prefetch removes a broker round-trip per message and is the largest remaining
    /// throughput win for small, fast-handler workloads. It is opt-in because prefetched
    /// messages hold their locks while queued locally: with slow handlers the locks expire
    /// before the message is processed and it is redelivered, which makes throughput worse.
    /// Leave at 0 for handlers slower than roughly one second or for large payloads.
    /// A common starting point is 10-20x <see cref="MaxConcurrentSessions"/>.
    /// See <c>docs/throughput-tuning.md</c> for per-workload guidance.
    /// </remarks>
    public int PrefetchCount { get; set; }

    /// <summary>
    /// Number of consecutive recoverable processor errors before the session processor is recreated. Default: 5.
    /// </summary>
    public int RecoverableErrorRestartThreshold { get; set; } = 5;

    /// <summary>
    /// Window used when counting consecutive recoverable processor errors. Default: 2 minutes.
    /// </summary>
    public TimeSpan RecoverableErrorWindow { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Initial delay applied inside the processor error callback for recoverable infrastructure errors. Default: 1 second.
    /// </summary>
    public TimeSpan RecoverableErrorDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Maximum delay applied inside the processor error callback for recoverable infrastructure errors. Default: 30 seconds.
    /// </summary>
    public TimeSpan MaxRecoverableErrorDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Delay before creating a replacement processor after the current processor is stopped and disposed. Default: 5 seconds.
    /// </summary>
    public TimeSpan ProcessorRestartDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Maximum time recovery waits for a failed processor to stop and dispose
    /// before creating its replacement. Default: 30 seconds.
    /// </summary>
    public TimeSpan ProcessorShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);
}
