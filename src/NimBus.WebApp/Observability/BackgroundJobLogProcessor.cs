using System;
using System.Diagnostics;
using NimBus.Core.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace NimBus.WebApp.Observability;

/// <summary>
/// Preserves logs emitted inside a suppressed background job tick when trace-based log sampling
/// (<c>NimBus:Telemetry:EnableTraceBasedLogsSampler</c>) is enabled. While a suppressed dependency
/// span is active, <see cref="Activity.Current"/> carries an unsampled <see cref="ActivityTraceId"/>
/// that Azure Monitor's trace-based log filter would otherwise drop; clearing the suppressed trace
/// context before downstream log processors run ensures tick diagnostics and warnings still export.
/// </summary>
internal sealed class BackgroundJobLogProcessor : BaseProcessor<LogRecord>
{
    private readonly BackgroundJobTracePolicy _policy;

    public BackgroundJobLogProcessor(BackgroundJobTracePolicy policy)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    public override void OnEnd(LogRecord data)
    {
        if (data is null)
            return;

        if (NimBusBackgroundJobTelemetry.CurrentJob is { } jobName
            && !_policy.IsEnabled(jobName)
            && data.TraceId != default
            && !data.TraceFlags.HasFlag(ActivityTraceFlags.Recorded))
        {
            data.TraceId = default;
            data.SpanId = default;
            data.TraceFlags = ActivityTraceFlags.None;
        }
    }
}
