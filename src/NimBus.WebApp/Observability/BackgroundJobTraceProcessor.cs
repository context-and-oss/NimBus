using System;
using System.Diagnostics;
using NimBus.Core.Diagnostics;
using OpenTelemetry;

namespace NimBus.WebApp.Observability;

/// <summary>
/// Drops spans started inside a background job tick unless tracing is enabled for that job in
/// <see cref="BackgroundJobTracePolicy"/>. Runs in <see cref="OnStart"/> so <c>Recorded</c> is
/// cleared before any pre-registered export processor (such as Azure Monitor's
/// <c>BatchActivityExportProcessor</c>) inspects it in <c>OnEnd</c>, and before outbound
/// instrumentations propagate <c>traceparent</c>.
/// </summary>
internal sealed class BackgroundJobTraceProcessor : BaseProcessor<Activity>
{
    private readonly BackgroundJobTracePolicy _policy;

    public BackgroundJobTraceProcessor(BackgroundJobTracePolicy policy)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    public override void OnStart(Activity data)
    {
        if (data is null)
            return;

        if (NimBusBackgroundJobTelemetry.CurrentJob is { } jobName
            && !_policy.IsEnabled(jobName))
        {
            // Clear only Recorded: BaseExportProcessor<Activity> (Azure Monitor, OTLP) drops
            // non-recorded spans in OnEnd, while leaving IsAllDataRequested intact ensures
            // metric-extracting processors (such as Azure Monitor standard metrics) still
            // receive OnEnd callbacks.
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
        }
    }
}
