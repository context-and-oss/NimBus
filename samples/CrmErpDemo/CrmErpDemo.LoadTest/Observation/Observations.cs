namespace CrmErpDemo.LoadTest.Observation;

/// <summary>One subscription's counts, read from the broker's runtime properties.</summary>
/// <param name="Topic">The topic.</param>
/// <param name="Subscription">The subscription.</param>
/// <param name="Active">Messages waiting or being handled.</param>
/// <param name="DeadLetter">Messages in the dead-letter queue.</param>
internal sealed record QueueDepth(string Topic, string Subscription, long Active, long DeadLetter)
{
    /// <summary><c>Topic/Subscription</c>.</summary>
    public string Key => $"{Topic}/{Subscription}";
}

/// <summary>What the broker holds at one moment.</summary>
/// <param name="Queues">Every subscription of every topic.</param>
/// <param name="ScheduledByTopic">Messages scheduled for later delivery, per topic (Service Bus keeps them on the topic).</param>
internal sealed record BrokerSnapshot(IReadOnlyList<QueueDepth> Queues, IReadOnlyDictionary<string, long> ScheduledByTopic);

/// <summary>One endpoint's unresolved messages, from the nimbus-ops Monitor feed.</summary>
/// <param name="EndpointId">The endpoint.</param>
/// <param name="Failed">Messages currently Failed.</param>
/// <param name="Deferred">Messages currently Deferred (parked behind a failure in their session).</param>
/// <param name="Pending">Messages currently Pending (hand-off).</param>
/// <param name="DeadLettered">Messages currently dead-lettered.</param>
/// <param name="BlockedSessions">Estimated blocked sessions; null when the store cannot tell.</param>
internal sealed record EndpointOutcome(string EndpointId, long Failed, long Deferred, long Pending, long DeadLettered, long? BlockedSessions);

/// <summary>One point of the 5-second series a run records (written to <c>samples.csv</c>).</summary>
/// <param name="Elapsed">Time since the run started.</param>
/// <param name="Phase"><c>send</c> or <c>drain</c>.</param>
/// <param name="StepIndex">The step being sent, or null while draining.</param>
/// <param name="TargetRate">The step's rate, or 0 while draining.</param>
/// <param name="Issued">Requests issued so far.</param>
/// <param name="Completed">Requests finished so far.</param>
/// <param name="Failed">Requests failed so far.</param>
/// <param name="Broker">Every subscription's counts, or null when the broker could not be read.</param>
/// <param name="OutboxPending">erp-api's pending outbox rows, or null when unread.</param>
/// <param name="OutboxParked">erp-api's parked outbox rows (the dispatcher gave up on them), or null when unread.</param>
/// <param name="Endpoints">The Monitor feed's outcomes, or null when unread.</param>
internal sealed record Sample(
    TimeSpan Elapsed,
    string Phase,
    int? StepIndex,
    double TargetRate,
    long Issued,
    long Completed,
    long Failed,
    BrokerSnapshot? Broker,
    long? OutboxPending,
    long? OutboxParked,
    IReadOnlyList<EndpointOutcome>? Endpoints)
{
    /// <summary>How long the Monitor feed took to answer this sample's read, in milliseconds; null when it gave no answer.</summary>
    public double? MonitorReadMs { get; init; }

    /// <summary>Messages the pipeline path's sink has handled so far; null on the roundtrip path.</summary>
    public long? SinkHandled { get; init; }

    /// <summary>The sum of every subscription's active count, or null when the broker was unread.</summary>
    public long? TotalActive => Broker?.Queues.Sum(q => q.Active);

    /// <summary>The sum of every topic's scheduled count, or null when the broker was unread.</summary>
    public long? TotalScheduled => Broker?.ScheduledByTopic.Values.Sum();
}
