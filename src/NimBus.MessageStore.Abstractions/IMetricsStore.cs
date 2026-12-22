using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NimBus.MessageStore.States;

namespace NimBus.MessageStore.Abstractions;

/// <summary>
/// Aggregated metrics queries: endpoint throughput, latency, failed-message insights,
/// and time-series buckets. Implemented per storage provider; SQL providers may use
/// indexed views or precomputed tables behind these methods.
/// </summary>
/// <remarks>
/// Queries cover messages enqueued in <c>[from, to)</c>.
/// </remarks>
public interface IMetricsStore
{
    /// <summary>
    /// Published, handled and failed counts per endpoint and event type for messages enqueued in
    /// [<paramref name="from"/>, <paramref name="to"/>).
    /// </summary>
    Task<EndpointMetricsResult> GetEndpointMetrics(DateTime from, DateTime to);

    /// <summary>
    /// Queue and processing latency aggregates per endpoint and event type for messages enqueued in
    /// [<paramref name="from"/>, <paramref name="to"/>).
    /// </summary>
    Task<EndpointLatencyMetricsResult> GetEndpointLatencyMetrics(DateTime from, DateTime to);

    /// <summary>Error details of the failed messages enqueued in [<paramref name="from"/>, <paramref name="to"/>).</summary>
    Task<List<FailedMessageInfo>> GetFailedMessageInsights(DateTime from, DateTime to);

    /// <summary>
    /// Published, handled and failed counts per time bucket for messages enqueued in
    /// [<paramref name="from"/>, <paramref name="to"/>), zero-filled across that window. Bucket keys
    /// are the bucket start as ISO-8601 UTC truncated to <paramref name="substringLength"/>.
    /// </summary>
    Task<TimeSeriesResult> GetTimeSeriesMetrics(DateTime from, DateTime to, int substringLength, string bucketLabel);

    /// <summary>
    /// Time-series buckets of published (EventRequest), handled (ResolutionResponse) and failed
    /// (ErrorResponse) counts grouped by event type for messages enqueued in
    /// [<paramref name="from"/>, <paramref name="to"/>). Series are sorted by published total desc;
    /// a type with only outcomes in the window has a total of 0. Buckets are sparse (no zero-fill)
    /// and sorted ascending. Bucket key contract matches
    /// <see cref="GetTimeSeriesMetrics(DateTime, DateTime, int, string)"/>.
    /// </summary>
    Task<EventTypeTimeSeriesResult> GetEventTypeTimeSeriesMetrics(DateTime from, DateTime to, int substringLength, string bucketLabel);
}
