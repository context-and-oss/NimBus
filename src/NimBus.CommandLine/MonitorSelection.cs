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
    string? WorkspaceId = null)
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

    internal const int MinRetentionDays = 30;
    internal const int MaxRetentionDays = 730;

    public static MonitorDeployment Parse(string? diagnostics, string? retentionDays, string? workspaceId) => new(
        ParseDiagnostics(diagnostics),
        ParseRetentionDays(retentionDays),
        ParseWorkspaceId(workspaceId));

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
}
