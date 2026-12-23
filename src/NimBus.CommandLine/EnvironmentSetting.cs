using System.Text.Json;
using System.Text.RegularExpressions;

namespace NimBus.CommandLine;

/// <summary>
/// What the management WebApp's <c>Environment</c> app setting is before a run.
/// </summary>
/// <param name="SiteExists">Whether the site exists; null when that could not be established.</param>
/// <param name="Value">The live value. Null on a site without the setting, and when it could not be read.</param>
/// <param name="Problem">Why the site or its value could not be read; null when it could.</param>
internal sealed record LiveEnvironment(bool? SiteExists, string? Value, string? Problem)
{
    /// <summary>The site does not exist yet.</summary>
    public static LiveEnvironment Absent { get; } = new(false, null, null);

    /// <summary>The site exists; <paramref name="value"/> is null when it has no such setting.</summary>
    public static LiveEnvironment Of(string? value) => new(true, value, null);

    public static LiveEnvironment Unreadable(string problem, bool? siteExists = null) => new(siteExists, null, problem);

    /// <summary>
    /// Reads the live value strictly: a failed or malformed answer is reported as unreadable, never
    /// as an absent site. Asks the Web resource provider for the site, which refuses a caller
    /// without permission where the generic resource list can answer with fewer resources.
    /// </summary>
    public static async Task<LiveEnvironment> ReadAsync(IAzureCliRunner az, string resourceGroupName, string webAppName, CancellationToken cancellationToken)
    {
        var (sites, sitesProblem) = await ReadArrayAsync(
            az,
            ["webapp", "list", "--resource-group", resourceGroupName, "--query", "[].{name:name}", "--output", "json"],
            $"the WebApps in '{resourceGroupName}'",
            cancellationToken).ConfigureAwait(false);
        if (sites is null)
        {
            return Unreadable(sitesProblem!);
        }

        var names = sites.Select(site => StringOf(site, "name")).ToList();
        if (names.Contains(null))
        {
            return Unreadable($"az returned an unexpected answer for the WebApps in '{resourceGroupName}'");
        }

        if (!names.Contains(webAppName, StringComparer.OrdinalIgnoreCase))
        {
            return Absent;
        }

        // Only this setting is asked for: the others hold secrets.
        var (settings, settingsProblem) = await ReadArrayAsync(
            az,
            ["webapp", "config", "appsettings", "list", "--resource-group", resourceGroupName, "--name", webAppName, "--query", "[?name=='Environment'].{name:name, value:value}", "--output", "json"],
            $"the Environment app setting of '{webAppName}'",
            cancellationToken).ConfigureAwait(false);
        if (settings is null)
        {
            return Unreadable(settingsProblem!, siteExists: true);
        }

        if (settings.Count == 0)
        {
            return Of(null);
        }

        return settings.Count == 1 && StringOf(settings[0], "value")?.Trim() is { } value && EnvironmentSetting.IsValid(value)
            ? Of(value)
            : Unreadable($"the Environment app setting of '{webAppName}' is blank or not a plain value", siteExists: true);
    }

    private static async Task<(IReadOnlyList<JsonElement>? Elements, string? Problem)> ReadArrayAsync(
        IAzureCliRunner az,
        IReadOnlyList<string> arguments,
        string subject,
        CancellationToken cancellationToken)
    {
        var result = await az.TryRunAsync(arguments, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return (null, $"az could not read {subject}: {result.StandardError.Trim()}");
        }

        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                return (document.RootElement.EnumerateArray().Select(element => element.Clone()).ToList(), null);
            }
        }
        catch (JsonException)
        {
            // Reported below.
        }

        return (null, $"az returned an unexpected answer for {subject}");
    }

    private static string? StringOf(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>What decides the alert lines of the report.</summary>
/// <param name="Explicit">The <c>--monitor-alerts</c> value; null when the environment setting decides.</param>
/// <param name="Notifies">An action group or a mail address is given.</param>
/// <param name="ExternalSql">The store is an external SQL Server, which gets no store alert rules.</param>
internal sealed record EnvironmentAlertImpact(bool? Explicit, bool Notifies, bool ExternalSql);

/// <summary>
/// The environment setting of a run: the value of the WebApp's <c>Environment</c> app setting,
/// which the alert default and the development diagnostics follow too. It defaults to the
/// deployment name (<c>--environment</c>), which alone decides the resource names and the plan
/// size. The record of a value set earlier is the site itself, so a run without
/// <c>--environment-setting</c> keeps a live value other than dev or development.
/// </summary>
/// <param name="Value">The value in force after the run.</param>
/// <param name="Parameter">The template parameter to pass; null when the name applies.</param>
/// <param name="Report">What to print before anything is deployed.</param>
internal sealed partial record EnvironmentSetting(string Value, string? Parameter, IReadOnlyList<string> Report)
{
    internal const string Option = "--environment-setting";
    internal const string OptionTemplate = $"{Option} <VALUE>";

    internal const string OptionDescription =
        "Value of the WebApp's 'Environment' app setting when it differs from --environment, e.g. 'prod'. The default for the platform alerts and the development diagnostics " +
        "follow it; resource names and the plan size follow --environment. Default: an existing WebApp keeps its value unless that is dev or development, otherwise the --environment value.";

    /// <summary>Trims the option value. Blank counts as not given; anything but a short plain value fails.</summary>
    public static string? ParseOption(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return IsValid(trimmed)
            ? trimmed
            : throw new CommandException(
                $"Invalid {Option} value '{value}'. Use 1 to 64 letters, digits, spaces, '-', '_' or '.', starting and ending with a letter or digit.");
    }

    public static bool IsValid(string value) => ValuePattern().IsMatch(value);

    /// <summary>
    /// The value to deploy: the option, else a live value other than dev or development, else the
    /// name. Stops when the live value is needed and cannot be read, because the name could then
    /// replace a value somebody set.
    /// </summary>
    public static EnvironmentSetting Resolve(string? explicitValue, string name, LiveEnvironment live, EnvironmentAlertImpact alerts)
    {
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(alerts);

        if (explicitValue is null && live.Problem is not null)
        {
            throw new CommandException(
                $"Could not establish the WebApp's current environment setting, so nothing was deployed: {live.Problem}. " +
                $"Fix that and rerun, or pass {Option} <value> to state it.");
        }

        var keepsLive = explicitValue is null
            && live.Value is not null
            && !IsDevelopment(live.Value)
            && !string.Equals(live.Value, name, StringComparison.Ordinal);
        var value = explicitValue ?? (keepsLive ? live.Value! : name);
        var source = explicitValue is not null ? Option
            : keepsLive ? $"kept from the WebApp; pass {Option} to change it"
            : "the deployment name";

        var report = new List<string> { $"Environment setting: '{value}' ({source})." };
        if (live.Problem is not null)
        {
            report.Add($"The WebApp's current value could not be read: {live.Problem}.");
        }
        else if (live.Value is not null && !string.Equals(live.Value, value, StringComparison.Ordinal))
        {
            report.Add($"The WebApp's Environment app setting changes: '{live.Value}' -> '{value}'.");
        }

        // A site without the setting runs on the 'dev' in the WebApp's own appsettings.json.
        var leavesDevelopment = live.SiteExists != false && (live.Value is null || IsDevelopment(live.Value)) && !IsDevelopment(value);
        if (leavesDevelopment)
        {
            report.AddRange(DescribeLeavingDevelopment(alerts, certain: live.Problem is null));
        }
        else if (live.SiteExists != false && IsDevelopment(name) && !IsDevelopment(value))
        {
            // The value may have been set by hand, which turned no alerts on.
            report.AddRange(DescribeAlertRules(alerts, "Where they do not exist yet, "));
        }

        if (explicitValue is not null && IsDevelopment(value) && !IsDevelopment(name))
        {
            report.Add($"A later run without {Option} sets '{name}' again: only a value other than dev or development is kept. Pass {Option} {value} on every run.");
        }

        return new EnvironmentSetting(value, explicitValue is not null || keepsLive ? value : null, report);
    }

    /// <summary>How many rules monitorAlerts.bicep and webAppAlerts.bicep create; a test keeps it in step.</summary>
    public static int AlertRuleCount(bool externalSql) => externalSql ? 13 : 15;

    /// <summary>The values the templates and the WebApp's purge guard treat as development.</summary>
    public static bool IsDevelopment(string value) => value.Trim().ToLowerInvariant() is "dev" or "development";

    private static IEnumerable<string> DescribeLeavingDevelopment(EnvironmentAlertImpact alerts, bool certain)
    {
        yield return certain
            ? "The value is no longer a development one, so this run changes the following:"
            : "If the current value is dev or development, this run changes the following:";
        yield return "  - The WebApp restarts, as with every app setting change.";
        yield return "  - Purging an endpoint needs a site Owner.";
        yield return "  - The demo endpoints Alice, Bob and Charlie are no longer listed.";
        yield return "  - Simulation runs only where NimBus:Simulation:AllowedEnvironments lists the value, and never on a production name.";
        yield return "  - The app settings ASPNETCORE_DETAILEDERRORS and ASPNETCORE_CAPTURESTARTUPERRORS are removed.";
        yield return "  - MCP action previews that are still open must be prepared again.";
        foreach (var line in DescribeAlertRules(alerts, "  - "))
        {
            yield return line;
        }
    }

    private static IEnumerable<string> DescribeAlertRules(EnvironmentAlertImpact alerts, string prefix)
    {
        if (alerts.Explicit is not null)
        {
            yield break;
        }

        yield return FormattableString.Invariant(
            $"{prefix}{AlertRuleCount(alerts.ExternalSql)} Azure Monitor alert rules are created, which Azure bills. {MonitorSelection.AlertsOption} off on this run and later ones leaves them out; ") +
            "passing it only later does not delete rules that exist.";
        if (!alerts.Notifies)
        {
            yield return $"    Without {MonitorSelection.ActionGroupOption} or {MonitorSelection.AlertEmailOption} those rules notify nobody; they show in the Azure portal only.";
        }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9 ._-]{0,62}[A-Za-z0-9])?\z")]
    private static partial Regex ValuePattern();
}
