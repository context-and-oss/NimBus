using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using NimBus.Core.Diagnostics;
using OpenTelemetry.Trace;

namespace NimBus.WebApp.Observability;

/// <summary>
/// Resolves whether distributed tracing is enabled for each NimBus background job from
/// <c>NimBus:Telemetry:TraceBackgroundJobs</c>. Defaults to <see langword="false"/> for every
/// job; supports both a top-level boolean (or <c>Default</c> child key for JSON) and per-job
/// overrides such as <c>NimBus:Telemetry:TraceBackgroundJobs:Heartbeat</c>.
/// </summary>
internal sealed class BackgroundJobTracePolicy
{
    internal const string ConfigurationKey = "NimBus:Telemetry:TraceBackgroundJobs";
    internal const string DefaultChildKey = "Default";

    private readonly bool _defaultEnabled;
    private readonly Dictionary<string, bool> _overrides;

    private BackgroundJobTracePolicy(bool defaultEnabled, Dictionary<string, bool> overrides)
    {
        _defaultEnabled = defaultEnabled;
        _overrides = overrides;
    }

    internal bool DefaultEnabled => _defaultEnabled;

    internal static BackgroundJobTracePolicy FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(ConfigurationKey);
        var overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool? defaultChild = null;

        foreach (var child in section.GetChildren())
        {
            if (!bool.TryParse(child.Value, out var parsed))
                continue;

            if (string.Equals(child.Key, DefaultChildKey, StringComparison.OrdinalIgnoreCase))
            {
                defaultChild = parsed;
            }
            else
            {
                overrides[child.Key] = parsed;
            }
        }

        var defaultEnabled = TryParseBool(section.Value) ?? defaultChild ?? false;
        return new BackgroundJobTracePolicy(defaultEnabled, overrides);
    }

    internal bool IsEnabled(string jobName)
    {
        if (string.IsNullOrWhiteSpace(jobName))
            return _defaultEnabled;

        return _overrides.TryGetValue(jobName, out var enabled) ? enabled : _defaultEnabled;
    }

    internal void RegisterEnabledSources(TracerProviderBuilder tracing)
    {
        ArgumentNullException.ThrowIfNull(tracing);

        // When every job is enabled with no per-job opt-outs, subscribe with a wildcard so
        // any future background job is traced automatically too. Otherwise subscribe only to
        // the explicitly enabled job sources so disabled jobs never allocate a root Activity
        // (leaving Activity.Current null and keeping logs safe under EnableTraceBasedLogsSampler).
        if (_defaultEnabled && !_overrides.Values.Any(static enabled => !enabled))
        {
            tracing.AddSource($"{NimBusBackgroundJobTelemetry.ActivitySourceNamePrefix}.*");
            return;
        }

        var registered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var jobName in NimBusBackgroundJobs.All)
        {
            if (IsEnabled(jobName) && registered.Add(jobName))
            {
                tracing.AddSource(NimBusBackgroundJobTelemetry.GetActivitySourceName(jobName));
            }
        }

        foreach (var (jobName, enabled) in _overrides)
        {
            if (enabled && registered.Add(jobName))
            {
                tracing.AddSource(NimBusBackgroundJobTelemetry.GetActivitySourceName(jobName));
            }
        }
    }

    private static bool? TryParseBool(string? value) =>
        bool.TryParse(value, out var parsed) ? parsed : null;
}
