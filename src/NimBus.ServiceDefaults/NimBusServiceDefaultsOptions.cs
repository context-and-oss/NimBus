namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Options for <see cref="ServiceDefaultsExtensions.AddServiceDefaults"/> and
/// <see cref="ServiceDefaultsExtensions.ConfigureOpenTelemetry(IHostApplicationBuilder, Action{NimBusServiceDefaultsOptions})"/>.
/// </summary>
public sealed class NimBusServiceDefaultsOptions
{
    /// <summary>
    /// Gets or sets whether every <c>IHttpClientFactory</c> client gets the standard HTTP resilience
    /// handler (retries, circuit breaker and timeouts). Defaults to <c>false</c>.
    /// </summary>
    /// <remarks>
    /// The handler retries inside a single NimBus delivery attempt. That hides failures from the
    /// NimBus retry rules and circuit breaker and can outlast the Service Bus message lock, so leave
    /// it off for an adapter's external-system client. Turn it on for hosts whose outbound calls are
    /// not part of message handling.
    /// </remarks>
    public bool UseStandardResilienceHandler { get; set; }

    /// <summary>
    /// Gets or sets whether built-in infrastructure meters (ASP.NET Core, <c>HttpClient</c>, and
    /// .NET Runtime) are registered for metrics export. NimBus meters are always exported.
    /// </summary>
    /// <remarks>
    /// When <c>null</c> (the default), checks <c>NimBus:Telemetry:ExportInfrastructureMetrics</c>
    /// (or <c>NimBus:Telemetry:ExportRuntimeMetrics</c>) and falls back to <c>false</c> when
    /// <c>APPLICATIONINSIGHTS_CONNECTION_STRING</c> is configured (avoiding high-volume
    /// <c>AppMetrics</c> ingestion costs in Azure Monitor) and <c>true</c> otherwise (keeping full
    /// runtime and HTTP metrics on the local OTLP / Aspire dashboard).
    /// </remarks>
    public bool? ExportInfrastructureMetrics { get; set; }

    /// <summary>
    /// Gets or sets whether Azure Monitor Live Metrics is enabled when exporting to Application
    /// Insights. When <c>null</c> (the default), checks <c>NimBus:Telemetry:EnableLiveMetrics</c>
    /// and defaults to <c>false</c>.
    /// </summary>
    public bool? EnableLiveMetrics { get; set; }

    /// <summary>
    /// Gets or sets whether Azure Monitor performance counters are collected when exporting to
    /// Application Insights. When <c>null</c> (the default), checks
    /// <c>NimBus:Telemetry:EnablePerformanceCounters</c> and defaults to <c>false</c>.
    /// </summary>
    public bool? EnablePerformanceCounters { get; set; }

    /// <summary>
    /// Gets or sets the fixed-percentage trace sampling ratio (<c>0.0</c> to <c>1.0</c>) for Azure
    /// Monitor when <see cref="AzureMonitorTracesPerSecond"/> is not configured.
    /// </summary>
    /// <remarks>
    /// When <c>null</c> (the default), checks <c>NimBus:Telemetry:SamplingRatio</c> and defaults to
    /// <c>0.2</c> (20% of distributed traces). Application logs (<c>AppTraces</c>, including
    /// <c>NimBus.EventId</c> entries queried by the management WebApp) are unaffected unless
    /// <see cref="EnableTraceBasedLogsSampler"/> is explicitly enabled.
    /// </remarks>
    public float? AzureMonitorSamplingRatio { get; set; }

    /// <summary>
    /// Gets or sets the optional rate-limited trace sampling target (traces per second) for Azure
    /// Monitor. When set (either here or via <c>NimBus:Telemetry:TracesPerSecond</c>), this takes
    /// precedence over <see cref="AzureMonitorSamplingRatio"/>.
    /// </summary>
    public double? AzureMonitorTracesPerSecond { get; set; }

    /// <summary>
    /// Gets or sets whether Azure Monitor filters application logs (<c>AppTraces</c>) using trace
    /// sampling decisions.
    /// </summary>
    /// <remarks>
    /// When <c>null</c> (the default), checks <c>NimBus:Telemetry:EnableTraceBasedLogsSampler</c>
    /// and defaults to <c>false</c> (overriding the Azure Monitor SDK default of <c>true</c>) so
    /// that sampling distributed traces does not drop <c>ILogger</c> entries carrying
    /// <c>NimBus.EventId</c>.
    /// </remarks>
    public bool? EnableTraceBasedLogsSampler { get; set; }
}
