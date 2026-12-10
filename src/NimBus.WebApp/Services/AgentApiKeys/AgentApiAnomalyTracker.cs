using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace NimBus.WebApp.Services.AgentApiKeys;

/// <summary>
/// Bounded, thread-safe sliding-window tracker for anomalous agent API traffic.
/// Keeps five 1-minute buckets (by default) per <c>(keyId, reason)</c>, caps tracked entries to
/// prevent memory exhaustion from unauthenticated floods, emits the
/// <c>nimbus.agent_api.anomalies</c> OpenTelemetry counter, and logs a rate-limited warning at
/// most once per <c>(key, reason)</c> per window.
/// </summary>
public sealed partial class AgentApiAnomalyTracker : IAgentApiAnomalyTracker
{
    private readonly TimeProvider _time;
    private readonly ILogger<AgentApiAnomalyTracker> _logger;
    private readonly AgentApiAnomalyOptions _options;
    private readonly Lock _gate = new();
    private readonly Dictionary<EntryKey, WindowBucket> _entries = new();
    private readonly Dictionary<string, MinuteCounter> _emptyReceiveRate = new(StringComparer.Ordinal);

    /// <summary>Creates the anomaly tracker.</summary>
    public AgentApiAnomalyTracker(
        TimeProvider time,
        ILogger<AgentApiAnomalyTracker> logger,
        IOptions<AgentApiAnomalyOptions>? options = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _time = time;
        _logger = logger;
        _options = options?.Value ?? new AgentApiAnomalyOptions();
    }

    /// <inheritdoc />
    public void Record(string? keyId, string? agentId, string? claimedAgentId, string reason, int httpStatus)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return;

        var safeKeyId = Sanitize(keyId, _options.MaxClaimedAgentIdLength);
        var safeAgentId = Sanitize(agentId, _options.MaxClaimedAgentIdLength);
        var safeClaimed = Sanitize(claimedAgentId, _options.MaxClaimedAgentIdLength);
        var now = _time.GetUtcNow();
        var windowMinutes = Math.Max(1, _options.WindowMinutes);
        var currentMinute = now.ToUnixTimeSeconds() / 60;

        AgentApiAnomalySeverity? severity;
        int countInWindow;
        double ratePerMinute;
        bool shouldLog = false;

        lock (_gate)
        {
            var entryKey = new EntryKey(safeKeyId ?? string.Empty, reason);
            if (!_entries.TryGetValue(entryKey, out var bucket))
            {
                EnsureCapacityLocked(currentMinute, windowMinutes);
                bucket = new WindowBucket(windowMinutes, safeKeyId, reason, httpStatus);
                _entries[entryKey] = bucket;
            }

            bucket.Add(now, currentMinute, safeAgentId, safeClaimed, httpStatus);
            countInWindow = bucket.CountInWindow(currentMinute, windowMinutes);
            severity = ComputeSeverity(reason, countInWindow);
            ratePerMinute = Math.Round((double)countInWindow / windowMinutes, 1);

            if (severity is not null)
            {
                var logInterval = TimeSpan.FromMinutes(windowMinutes);
                if (bucket.LastLoggedUtc is null || now - bucket.LastLoggedUtc.Value >= logInterval)
                {
                    bucket.LastLoggedUtc = now;
                    shouldLog = true;
                }
            }
        }

        if (severity is { } activeSeverity)
        {
            var severityLabel = activeSeverity == AgentApiAnomalySeverity.Critical ? "critical" : "warning";
            AgentApiAnomalyTelemetry.Anomalies.Add(
                1,
                new KeyValuePair<string, object?>("reason", reason),
                new KeyValuePair<string, object?>("http_status", httpStatus),
                new KeyValuePair<string, object?>("severity", severityLabel));

            if (shouldLog)
            {
                LogAgentApiAnomaly(
                    _logger,
                    severityLabel,
                    reason,
                    httpStatus,
                    safeKeyId ?? "-",
                    safeAgentId ?? "-",
                    safeClaimed ?? "-",
                    countInWindow,
                    windowMinutes,
                    ratePerMinute);
            }
        }
    }

    /// <inheritdoc />
    public void RecordEmptyReceive(string? keyId, string? agentId, int waitSeconds)
    {
        if (waitSeconds <= 1)
        {
            Record(keyId, agentId, claimedAgentId: null, AgentApiAnomalyReasons.RapidEmptyPolls, StatusCodes.Status204NoContent);
            return;
        }

        var safeKeyId = Sanitize(keyId, _options.MaxClaimedAgentIdLength);
        var safeAgentId = Sanitize(agentId, _options.MaxClaimedAgentIdLength);
        var rateKey = safeKeyId ?? (safeAgentId is not null ? "agent:" + safeAgentId : "anonymous");
        var now = _time.GetUtcNow();
        var currentMinute = now.ToUnixTimeSeconds() / 60;
        var threshold = Math.Max(1, _options.HighFrequencyEmptyPollsPerMinuteThreshold);

        bool exceeded;
        lock (_gate)
        {
            if (!_emptyReceiveRate.TryGetValue(rateKey, out var counter))
            {
                EnsureRateCapacityLocked(currentMinute);
                counter = new MinuteCounter(currentMinute);
                _emptyReceiveRate[rateKey] = counter;
            }

            if (counter.Minute != currentMinute)
            {
                counter.Minute = currentMinute;
                counter.Count = 0;
            }

            counter.Count++;
            counter.LastSeenUtc = now;
            exceeded = counter.Count > threshold;
        }

        if (exceeded)
        {
            Record(safeKeyId, safeAgentId, claimedAgentId: null, AgentApiAnomalyReasons.RapidEmptyPolls, StatusCodes.Status204NoContent);
        }
    }

    /// <inheritdoc />
    public AgentApiAnomalySnapshot GetSnapshot()
    {
        var now = _time.GetUtcNow();
        var windowMinutes = Math.Max(1, _options.WindowMinutes);
        var currentMinute = now.ToUnixTimeSeconds() / 60;
        var active = new List<AgentApiAnomalyEntry>();

        lock (_gate)
        {
            List<EntryKey>? expired = null;

            foreach (var (key, bucket) in _entries)
            {
                var summary = bucket.Summarize(currentMinute, windowMinutes);
                if (summary.Count == 0)
                {
                    expired ??= [];
                    expired.Add(key);
                    continue;
                }

                var severity = ComputeSeverity(bucket.Reason, summary.Count);
                if (severity is null)
                    continue;

                var idPrefix = string.IsNullOrEmpty(bucket.KeyId) ? "anonymous" : bucket.KeyId;
                active.Add(new AgentApiAnomalyEntry(
                    Id: $"{idPrefix}:{bucket.Reason}",
                    KeyId: bucket.KeyId,
                    AgentId: bucket.AgentId,
                    ClaimedAgentId: bucket.ClaimedAgentId,
                    Reason: bucket.Reason,
                    HttpStatus: bucket.HttpStatus,
                    Severity: severity.Value,
                    CountInWindow: summary.Count,
                    RatePerMinute: Math.Round((double)summary.Count / windowMinutes, 1),
                    FirstSeenUtc: summary.FirstSeenUtc,
                    LastSeenUtc: summary.LastSeenUtc));
            }

            if (expired is not null)
            {
                foreach (var key in expired)
                    _entries.Remove(key);
            }
        }

        active.Sort(static (a, b) =>
        {
            var sev = b.Severity.CompareTo(a.Severity);
            if (sev != 0) return sev;
            var count = b.CountInWindow.CompareTo(a.CountInWindow);
            if (count != 0) return count;
            return b.LastSeenUtc.CompareTo(a.LastSeenUtc);
        });

        var hasCritical = active.Any(a => a.Severity == AgentApiAnomalySeverity.Critical);
        return new AgentApiAnomalySnapshot(windowMinutes, hasCritical, active);
    }

    private AgentApiAnomalySeverity? ComputeSeverity(string reason, int countInWindow)
    {
        var isDeterministicConfig = reason is
            AgentApiAnomalyReasons.AgentIdMismatch
            or AgentApiAnomalyReasons.RevokedKey
            or AgentApiAnomalyReasons.ExpiredKey;

        if (countInWindow >= _options.CriticalThreshold
            || (string.Equals(reason, AgentApiAnomalyReasons.RateLimited, StringComparison.Ordinal)
                && countInWindow >= _options.RateLimitedCriticalThreshold)
            || (isDeterministicConfig && countInWindow >= _options.DeterministicConfigCriticalThreshold))
        {
            return AgentApiAnomalySeverity.Critical;
        }

        if (countInWindow >= _options.WarningThreshold
            || (isDeterministicConfig && countInWindow >= _options.DeterministicConfigWarningThreshold))
        {
            return AgentApiAnomalySeverity.Warning;
        }

        return null;
    }

    private void EnsureCapacityLocked(long currentMinute, int windowMinutes)
    {
        var maxEntries = Math.Max(1, _options.MaxEntries);
        if (_entries.Count < maxEntries)
            return;

        // First evict entries whose sliding window has completely expired.
        List<EntryKey>? expired = null;
        foreach (var (key, bucket) in _entries)
        {
            if (bucket.CountInWindow(currentMinute, windowMinutes) == 0)
            {
                expired ??= [];
                expired.Add(key);
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
                _entries.Remove(key);
        }

        if (_entries.Count < maxEntries)
            return;

        // Still at capacity: evict the lowest-activity entry (ties broken by oldest last-seen).
        EntryKey? victimKey = null;
        int victimCount = int.MaxValue;
        DateTimeOffset victimLastSeen = DateTimeOffset.MaxValue;

        foreach (var (key, bucket) in _entries)
        {
            var count = bucket.CountInWindow(currentMinute, windowMinutes);
            if (count < victimCount || (count == victimCount && bucket.LastSeenUtc < victimLastSeen))
            {
                victimKey = key;
                victimCount = count;
                victimLastSeen = bucket.LastSeenUtc;
            }
        }

        if (victimKey is { } toRemove)
            _entries.Remove(toRemove);
    }

    private void EnsureRateCapacityLocked(long currentMinute)
    {
        var maxEntries = Math.Max(1, _options.MaxEntries);
        if (_emptyReceiveRate.Count < maxEntries)
            return;

        List<string>? stale = null;
        foreach (var (key, counter) in _emptyReceiveRate)
        {
            if (counter.Minute < currentMinute)
            {
                stale ??= [];
                stale.Add(key);
            }
        }

        if (stale is not null)
        {
            foreach (var key in stale)
                _emptyReceiveRate.Remove(key);
        }

        if (_emptyReceiveRate.Count < maxEntries)
            return;

        string? victimKey = null;
        int victimCount = int.MaxValue;
        DateTimeOffset victimLastSeen = DateTimeOffset.MaxValue;
        foreach (var (key, counter) in _emptyReceiveRate)
        {
            if (counter.Count < victimCount || (counter.Count == victimCount && counter.LastSeenUtc < victimLastSeen))
            {
                victimKey = key;
                victimCount = counter.Count;
                victimLastSeen = counter.LastSeenUtc;
            }
        }

        if (victimKey is not null)
            _emptyReceiveRate.Remove(victimKey);
    }

    /// <summary>
    /// Escapes control characters (including CR/LF) as <c>\uXXXX</c>, trims surrounding spaces,
    /// and truncates to <paramref name="maxLength"/> without splitting an escape. Escaping rather
    /// than stripping keeps an invisible difference visible: an agent id with a trailing newline
    /// reads as <c>enrichment-agent\u000A</c>, so a mismatch never looks like "x ≠ x". The output
    /// never contains a line break, so it is safe in logs. Never accepts or returns secrets.
    /// </summary>
    internal static string? Sanitize(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        // Trim only whitespace that renders, such as spaces; control characters are kept for escaping.
        int start = 0, end = value.Length;
        while (start < end && char.IsWhiteSpace(value[start]) && !char.IsControl(value[start]))
            start++;
        while (end > start && char.IsWhiteSpace(value[end - 1]) && !char.IsControl(value[end - 1]))
            end--;

        var limit = Math.Max(1, maxLength);
        var sb = new StringBuilder(Math.Min(end - start, limit));
        for (var i = start; i < end; i++)
        {
            var ch = value[i];
            var piece = char.IsControl(ch)
                ? "\\u" + ((int)ch).ToString("X4", CultureInfo.InvariantCulture)
                : null;
            var length = piece?.Length ?? 1;
            if (sb.Length + length > limit)
                break;

            if (piece is null)
                sb.Append(ch);
            else
                sb.Append(piece);
        }

        return sb.Length == 0 ? null : sb.ToString();
    }

    private readonly record struct EntryKey(string KeyId, string Reason);

    private readonly record struct WindowSummary(int Count, DateTimeOffset FirstSeenUtc, DateTimeOffset LastSeenUtc);

    private sealed class MinuteCounter
    {
        public MinuteCounter(long minute)
        {
            Minute = minute;
        }

        public long Minute { get; set; }
        public int Count { get; set; }
        public DateTimeOffset LastSeenUtc { get; set; }
    }

    private sealed class WindowBucket
    {
        private readonly long[] _minutes;
        private readonly int[] _counts;
        private readonly DateTimeOffset[] _firstSeen;
        private readonly DateTimeOffset[] _lastSeen;

        public WindowBucket(int windowMinutes, string? keyId, string reason, int httpStatus)
        {
            _minutes = new long[windowMinutes];
            Array.Fill(_minutes, long.MinValue);
            _counts = new int[windowMinutes];
            _firstSeen = new DateTimeOffset[windowMinutes];
            _lastSeen = new DateTimeOffset[windowMinutes];
            KeyId = keyId;
            Reason = reason;
            HttpStatus = httpStatus;
        }

        public string? KeyId { get; }
        public string Reason { get; }
        public string? AgentId { get; private set; }
        public string? ClaimedAgentId { get; private set; }
        public int HttpStatus { get; private set; }
        public DateTimeOffset LastSeenUtc { get; private set; }
        public DateTimeOffset? LastLoggedUtc { get; set; }

        public void Add(DateTimeOffset now, long currentMinute, string? agentId, string? claimedAgentId, int httpStatus)
        {
            var slot = (int)(((currentMinute % _minutes.Length) + _minutes.Length) % _minutes.Length);
            if (_minutes[slot] != currentMinute)
            {
                _minutes[slot] = currentMinute;
                _counts[slot] = 0;
                _firstSeen[slot] = now;
            }

            _counts[slot]++;
            _lastSeen[slot] = now;
            LastSeenUtc = now;
            HttpStatus = httpStatus;

            if (agentId is not null)
                AgentId = agentId;
            if (claimedAgentId is not null)
                ClaimedAgentId = claimedAgentId;
        }

        public int CountInWindow(long currentMinute, int windowMinutes)
        {
            var minMinute = currentMinute - (windowMinutes - 1);
            int total = 0;
            for (int i = 0; i < _minutes.Length; i++)
            {
                if (_minutes[i] >= minMinute && _minutes[i] <= currentMinute)
                    total += _counts[i];
            }

            return total;
        }

        public WindowSummary Summarize(long currentMinute, int windowMinutes)
        {
            var minMinute = currentMinute - (windowMinutes - 1);
            int total = 0;
            var first = DateTimeOffset.MaxValue;
            var last = DateTimeOffset.MinValue;

            for (int i = 0; i < _minutes.Length; i++)
            {
                if (_minutes[i] >= minMinute && _minutes[i] <= currentMinute && _counts[i] > 0)
                {
                    total += _counts[i];
                    if (_firstSeen[i] < first)
                        first = _firstSeen[i];
                    if (_lastSeen[i] > last)
                        last = _lastSeen[i];
                }
            }

            return total == 0
                ? new WindowSummary(0, DateTimeOffset.MinValue, DateTimeOffset.MinValue)
                : new WindowSummary(total, first, last);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Agent API anomaly ({Severity}): {Reason} (HTTP {HttpStatus}) for key {KeyId} (agent {AgentId}, claimed {ClaimedAgentId}) — {CountInWindow} in last {WindowMinutes} min ({RatePerMinute}/min)")]
    private static partial void LogAgentApiAnomaly(
        ILogger logger,
        string severity,
        string reason,
        int httpStatus,
        string keyId,
        string agentId,
        string claimedAgentId,
        int countInWindow,
        int windowMinutes,
        double ratePerMinute);
}
