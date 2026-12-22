namespace NimBus.WebApp.Services.AgentApiKeys;

/// <summary>Canonical wire reason codes for agent API anomalies.</summary>
public static class AgentApiAnomalyReasons
{
    /// <summary>Authenticated agent key sent a mismatched <c>X-Agent-Id</c> header (HTTP 403).</summary>
    public const string AgentIdMismatch = "agent_id_mismatch";

    /// <summary>Presented key was unknown, wrong secret, or issued for MCP rather than the Agent API (HTTP 401).</summary>
    public const string UnknownKey = "unknown_key";

    /// <summary>Presented key failed format parsing (HTTP 401).</summary>
    public const string MalformedKey = "malformed_key";

    /// <summary>Presented key has been revoked (HTTP 401).</summary>
    public const string RevokedKey = "revoked_key";

    /// <summary>Presented key has expired (HTTP 401).</summary>
    public const string ExpiredKey = "expired_key";

    /// <summary>Agent request was rejected by a rate limiter (HTTP 429).</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>Agent polled <c>/api/v1/agent/receive</c> in a tight empty-receive loop (HTTP 204).</summary>
    public const string RapidEmptyPolls = "rapid_empty_polls";
}

/// <summary>Severity of an active agent API anomaly.</summary>
public enum AgentApiAnomalySeverity
{
    /// <summary>Elevated anomalous activity worth operator attention.</summary>
    Warning,

    /// <summary>Severe or persistent anomalous traffic storm requiring immediate action.</summary>
    Critical,
}

/// <summary>Configuration for <see cref="AgentApiAnomalyTracker"/>.</summary>
public sealed class AgentApiAnomalyOptions
{
    /// <summary>Length of the sliding window, in 1-minute buckets.</summary>
    public int WindowMinutes { get; set; } = 5;

    /// <summary>Maximum number of tracked <c>(keyId, reason)</c> entries held in memory.</summary>
    public int MaxEntries { get; set; } = 256;

    /// <summary>Maximum length of sanitized <c>claimedAgentId</c> values.</summary>
    public int MaxClaimedAgentIdLength { get; set; } = 64;

    /// <summary>General warning threshold over the sliding window.</summary>
    public int WarningThreshold { get; set; } = 10;

    /// <summary>General critical threshold over the sliding window (default 60 = 12/min).</summary>
    public int CriticalThreshold { get; set; } = 60;

    /// <summary>Warning threshold for deterministic configuration errors (<c>agent_id_mismatch</c>, <c>revoked_key</c>, <c>expired_key</c>).</summary>
    public int DeterministicConfigWarningThreshold { get; set; } = 3;

    /// <summary>Critical threshold for deterministic configuration errors (<c>agent_id_mismatch</c>, <c>revoked_key</c>, <c>expired_key</c>).</summary>
    public int DeterministicConfigCriticalThreshold { get; set; } = 15;

    /// <summary>Critical threshold for <c>rate_limited</c> rejections.</summary>
    public int RateLimitedCriticalThreshold { get; set; } = 5;

    /// <summary>
    /// Per-minute empty-receive threshold above which even long-poll requests (<c>waitSeconds &gt; 1</c>)
    /// are recorded as <see cref="AgentApiAnomalyReasons.RapidEmptyPolls"/>. Normal healthy 5s–20s
    /// long-polling produces at most 3–12 empty receives per minute.
    /// </summary>
    public int HighFrequencyEmptyPollsPerMinuteThreshold { get; set; } = 30;
}

/// <summary>One active anomaly over the current sliding window.</summary>
/// <param name="Id">Stable identifier for this anomaly bucket (<c>&lt;keyId|anonymous&gt;:&lt;reason&gt;</c>).</param>
/// <param name="KeyId">Issued key id when known, or null for unauthenticated / unrecognized key traffic.</param>
/// <param name="AgentId">Issued agent id when known, or null.</param>
/// <param name="ClaimedAgentId">Sanitized <c>X-Agent-Id</c> header sent on a mismatch, or null.</param>
/// <param name="Reason">Canonical reason code from <see cref="AgentApiAnomalyReasons"/>.</param>
/// <param name="HttpStatus">HTTP status code associated with the anomaly.</param>
/// <param name="Severity">Computed severity (<see cref="AgentApiAnomalySeverity.Warning"/> or <see cref="AgentApiAnomalySeverity.Critical"/>).</param>
/// <param name="CountInWindow">Number of anomalous occurrences in the sliding window.</param>
/// <param name="RatePerMinute">Average occurrences per minute across the sliding window.</param>
/// <param name="FirstSeenUtc">Timestamp of the earliest active occurrence in the window.</param>
/// <param name="LastSeenUtc">Timestamp of the most recent occurrence in the window.</param>
public sealed record AgentApiAnomalyEntry(
    string Id,
    string? KeyId,
    string? AgentId,
    string? ClaimedAgentId,
    string Reason,
    int HttpStatus,
    AgentApiAnomalySeverity Severity,
    int CountInWindow,
    double RatePerMinute,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc);

/// <summary>Snapshot of active agent API anomalies on this WebApp instance.</summary>
/// <param name="WindowMinutes">Sliding window duration in minutes.</param>
/// <param name="HasCritical">True when at least one active anomaly has <see cref="AgentApiAnomalySeverity.Critical"/> severity.</param>
/// <param name="Anomalies">Active anomalies sorted by severity descending, then count descending.</param>
public sealed record AgentApiAnomalySnapshot(
    int WindowMinutes,
    bool HasCritical,
    IReadOnlyList<AgentApiAnomalyEntry> Anomalies);

/// <summary>
/// Tracks misbehaving agent API traffic in a bounded in-memory sliding window and exposes active
/// anomalies for the management UI and OpenTelemetry.
/// </summary>
public interface IAgentApiAnomalyTracker
{
    /// <summary>Records an anomalous agent API event.</summary>
    /// <param name="keyId">Public key id when known; null for unknown or malformed keys.</param>
    /// <param name="agentId">Issued agent id when known; null otherwise.</param>
    /// <param name="claimedAgentId">Raw <c>X-Agent-Id</c> header value on a mismatch, if present (sanitized before storing).</param>
    /// <param name="reason">Canonical reason code from <see cref="AgentApiAnomalyReasons"/>.</param>
    /// <param name="httpStatus">HTTP status code returned to the caller.</param>
    void Record(string? keyId, string? agentId, string? claimedAgentId, string reason, int httpStatus);

    /// <summary>
    /// Records an empty <c>/api/v1/agent/receive</c> response (HTTP 204) for an agent caller.
    /// Tight polls (<paramref name="waitSeconds"/> &lt;= 1) are recorded immediately as
    /// <see cref="AgentApiAnomalyReasons.RapidEmptyPolls"/>; longer polls are only recorded when
    /// the per-caller empty-receive rate exceeds the high-frequency threshold.
    /// </summary>
    /// <param name="keyId">Public key id when authenticated by an agent API key, or null.</param>
    /// <param name="agentId">Authenticated agent id.</param>
    /// <param name="waitSeconds">Clamped wait duration in seconds used for the receive call.</param>
    void RecordEmptyReceive(string? keyId, string? agentId, int waitSeconds);

    /// <summary>Returns all anomalies currently above the warning threshold in the sliding window.</summary>
    AgentApiAnomalySnapshot GetSnapshot();
}
