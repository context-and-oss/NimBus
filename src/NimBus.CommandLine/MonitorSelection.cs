using System.Globalization;
using System.Text.RegularExpressions;

namespace NimBus.CommandLine;

/// <summary>How much the diagnostic settings send to Log Analytics (<c>--monitor-diagnostics</c>).</summary>
internal enum MonitorDiagnosticsLevel
{
    Off,
    Audit,
    All,
}

/// <summary>
/// The Azure Monitor options (<c>--monitor-*</c>, production hardening). Null values leave the
/// template defaults, or the values the existing resources have, in place.
/// </summary>
internal sealed record MonitorDeployment(
    MonitorDiagnosticsLevel? Diagnostics = null,
    int? RetentionDays = null,
    string? WorkspaceId = null,
    bool? Alerts = null,
    string? ActionGroupId = null,
    string? AlertEmail = null,
    IReadOnlyDictionary<string, int>? AlertThresholds = null)
{
    public static MonitorDeployment None { get; } = new();
}

/// <summary>
/// Parses the <c>--monitor-*</c> options. They are named for Azure Monitor so they do not collide
/// with the <c>--alert-*</c> options, which configure NimBus's own endpoint alerts. Malformed
/// values fail before login or any Azure call.
/// </summary>
internal static partial class MonitorSelection
{
    internal const string DiagnosticsOption = "--monitor-diagnostics";
    internal const string RetentionDaysOption = "--monitor-retention-days";
    internal const string WorkspaceIdOption = "--monitor-workspace-id";

    internal const string AlertsOption = "--monitor-alerts";
    internal const string ActionGroupOption = "--monitor-action-group";
    internal const string AlertEmailOption = "--monitor-alert-email";
    internal const string AlertThresholdOption = "--monitor-alert-threshold";

    /// <summary>
    /// The platform alert thresholds a deployment can override, with the template defaults. Kept in step
    /// with defaultMonitorAlertThresholds in deploy/bicep/templates/monitorThresholds.bicep by a test.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, int> DefaultAlertThresholds = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["deadLetteredMessages"] = 0,
        ["resolverBacklog"] = 1000,
        ["resolverSilentMinutes"] = 15,
        ["serviceBusServerErrors"] = 10,
        ["serviceBusThrottledRequests"] = 10,
        ["cosmosThrottledRequests"] = 100,
        ["cosmosNormalizedRuPercent"] = 90,
        ["sqlDtuPercent"] = 80,
        ["sqlStoragePercent"] = 85,
        ["storageAvailabilityPercent"] = 99,
        ["webAppHttp5xx"] = 10,
        ["webAppHealthCheckPercent"] = 100,
        ["outboxParked"] = 0,
        ["storeOperationFailed"] = 10,
        ["publishFailed"] = 10,
        ["resolverStoreRetry"] = 100,
        ["circuitBreakerOpened"] = 0,
    };

    private static readonly int[] SilentWindowMinutes = [5, 15, 30, 60];

    internal const int MinRetentionDays = 30;
    internal const int MaxRetentionDays = 730;

    public static MonitorDeployment Parse(
        string? diagnostics,
        string? retentionDays,
        string? workspaceId,
        string? alerts = null,
        string? actionGroupId = null,
        string? alertEmail = null,
        IEnumerable<string?>? alertThresholds = null) => new(
        ParseDiagnostics(diagnostics),
        ParseRetentionDays(retentionDays),
        ParseWorkspaceId(workspaceId),
        ParseAlerts(alerts),
        ParseActionGroupId(actionGroupId),
        ParseAlertEmail(alertEmail),
        ParseAlertThresholds(alertThresholds));

    /// <summary>on | off. Null leaves the template default: on unless the environment setting is dev or development.</summary>
    public static bool? ParseAlerts(string? value) => Trimmed(value)?.ToLowerInvariant() switch
    {
        null => null,
        "on" => true,
        "off" => false,
        _ => throw new CommandException($"Unknown {AlertsOption} value '{value}'. Expected 'on' or 'off'."),
    };

    public static string? ParseActionGroupId(string? value)
    {
        var trimmed = Trimmed(value)?.TrimEnd('/');
        if (trimmed is null) return null;
        if (!ActionGroupIdPattern().IsMatch(trimmed))
        {
            throw new CommandException(
                $"Invalid {ActionGroupOption} value '{value}'. Expected an action group resource id: " +
                "/subscriptions/<id>/resourceGroups/<name>/providers/Microsoft.Insights/actionGroups/<name>.");
        }

        return trimmed;
    }

    public static string? ParseAlertEmail(string? value)
    {
        var trimmed = Trimmed(value);
        if (trimmed is null) return null;
        if (!System.Net.Mail.MailAddress.TryCreate(trimmed, out var address) || !string.Equals(address.Address, trimmed, StringComparison.Ordinal))
        {
            throw new CommandException($"Invalid {AlertEmailOption} value '{value}'. Expected one email address.");
        }

        return trimmed;
    }

    /// <summary>Parses repeated <c>name=value</c> overrides. Null when none are given.</summary>
    public static IReadOnlyDictionary<string, int>? ParseAlertThresholds(IEnumerable<string?>? values)
    {
        var overrides = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var raw in values ?? [])
        {
            var entry = Trimmed(raw);
            if (entry is null) continue;

            var separator = entry.IndexOf('=', StringComparison.Ordinal);
            var name = separator > 0 ? entry[..separator].Trim() : string.Empty;
            var text = separator > 0 ? entry[(separator + 1)..].Trim() : string.Empty;
            if (!DefaultAlertThresholds.ContainsKey(name))
            {
                throw new CommandException(
                    $"Invalid {AlertThresholdOption} value '{raw}'. Expected <name>=<value> with one of: {string.Join(", ", DefaultAlertThresholds.Keys)}.");
            }

            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var threshold) || threshold < 0)
            {
                throw new CommandException($"Invalid {AlertThresholdOption} value '{raw}'. The threshold must be a whole number of at least 0.");
            }

            if (name == "resolverSilentMinutes" && !SilentWindowMinutes.Contains(threshold))
            {
                throw new CommandException($"Invalid {AlertThresholdOption} value '{raw}'. resolverSilentMinutes must be 5, 15, 30 or 60.");
            }

            overrides[name] = threshold;
        }

        return overrides.Count == 0 ? null : overrides;
    }

    public static MonitorDiagnosticsLevel? ParseDiagnostics(string? value) => Trimmed(value)?.ToLowerInvariant() switch
    {
        null => null,
        "off" => MonitorDiagnosticsLevel.Off,
        "audit" => MonitorDiagnosticsLevel.Audit,
        "all" => MonitorDiagnosticsLevel.All,
        _ => throw new CommandException($"Unknown {DiagnosticsOption} value '{value}'. Expected 'off', 'audit' or 'all'."),
    };

    public static int? ParseRetentionDays(string? value)
    {
        var trimmed = Trimmed(value);
        if (trimmed is null) return null;
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) && days >= MinRetentionDays && days <= MaxRetentionDays)
        {
            return days;
        }

        throw new CommandException($"Invalid {RetentionDaysOption} value '{value}'. Expected an integer from {MinRetentionDays} to {MaxRetentionDays}.");
    }

    public static string? ParseWorkspaceId(string? value)
    {
        var trimmed = Trimmed(value)?.TrimEnd('/');
        if (trimmed is null) return null;
        if (!WorkspaceIdPattern().IsMatch(trimmed))
        {
            throw new CommandException(
                $"Invalid {WorkspaceIdOption} value '{value}'. Expected a Log Analytics workspace resource id: " +
                "/subscriptions/<id>/resourceGroups/<name>/providers/Microsoft.OperationalInsights/workspaces/<name>.");
        }

        return trimmed;
    }

    /// <summary>The value the templates take for <c>monitorDiagnostics</c>.</summary>
    public static string ToParameterValue(MonitorDiagnosticsLevel level) => level switch
    {
        MonitorDiagnosticsLevel.Off => "off",
        MonitorDiagnosticsLevel.All => "all",
        _ => "audit",
    };

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex("^/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\\.OperationalInsights/workspaces/[^/]+$", RegexOptions.IgnoreCase)]
    private static partial Regex WorkspaceIdPattern();

    [GeneratedRegex("^/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\\.Insights/actionGroups/[^/]+$", RegexOptions.IgnoreCase)]
    private static partial Regex ActionGroupIdPattern();
}
