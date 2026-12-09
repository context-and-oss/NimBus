using System.Diagnostics.Metrics;

namespace NimBus.WebApp.Services.AgentApiKeys;

/// <summary>OpenTelemetry meters for agent API anomaly detection.</summary>
public static class AgentApiAnomalyTelemetry
{
    /// <summary>Meter name.</summary>
    public const string Name = "NimBus.AgentApiAnomalies";

    /// <summary>Meter.</summary>
    public static readonly Meter Meter = new(Name);

    /// <summary>Anomalous agent API events observed once an entry crosses its warning threshold, tagged with reason, http_status and severity.</summary>
    public static readonly Counter<long> Anomalies = Meter.CreateCounter<long>("nimbus.agent_api.anomalies");
}
