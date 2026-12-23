using System.Text.Json;
using System.Text.RegularExpressions;

namespace NimBus.CommandLine;

/// <summary>
/// What the management WebApp's <c>Environment</c> app setting is before a run.
/// </summary>
/// <param name="SiteExists">Whether the site exists; null when that could not be established.</param>
/// <param name="Value">The live value. Null on a site without the setting, and when it could not be read.</param>
/// <param name="Problem">Why the site or its value could not be read; null when it could.</param>
internal sealed partial record LiveEnvironment(bool? SiteExists, string? Value, string? Problem)
{
    /// <summary>The site does not exist yet.</summary>
    public static LiveEnvironment Absent { get; } = new(false, null, null);

    /// <summary>The site exists; <paramref name="value"/> is null when it has no such setting.</summary>
    public static LiveEnvironment Of(string? value) => new(true, value, null);

    public static LiveEnvironment Unreadable(string problem, bool? siteExists = null) => new(siteExists, null, problem);

    /// <summary>
    /// Reads the live value strictly: a failed, malformed or ambiguous answer is reported as
    /// unreadable, never as an absent site or an unset value. Asks the Web resource provider for
    /// the site, which refuses a caller without permission where the generic resource list can
    /// answer with fewer resources.
    /// </summary>
    /// <param name="inResourceList">
    /// Whether the generic resource list shows the site; null when that list could not be read. The
    /// site counts as absent when both lists could be read and leave it out. Otherwise it is read by
    /// name: 'az webapp list' leaves out a site without a kind, and permissions can shorten the
    /// resource list.
    /// </param>
    public static async Task<LiveEnvironment> ReadAsync(IAzureCliRunner az, string resourceGroupId, string resourceGroupName, string webAppName, bool? inResourceList, CancellationToken cancellationToken)
    {
        var (sites, _) = await ReadAsync(
            az,
            ["webapp", "list", "--resource-group", resourceGroupName, "--query", NamesQuery, "--output", "json"],
            $"the WebApps in '{resourceGroupName}'",
            root => NamesOf(root, IsSiteName),
            cancellationToken).ConfigureAwait(false);
        if (sites?.Contains(webAppName, StringComparer.OrdinalIgnoreCase) != true)
        {
            if (sites is not null && inResourceList == false)
            {
                return Absent;
            }

            var byName = await ReadSiteAsync(az, resourceGroupId, resourceGroupName, webAppName, cancellationToken).ConfigureAwait(false);
            if (byName.SiteExists != true)
            {
                return byName;
            }
        }

        // Only the names, and then only this value: the other settings hold secrets.
        var subject = $"the Environment app setting of '{webAppName}'";
        string[] settingsList = ["webapp", "config", "appsettings", "list", "--resource-group", resourceGroupName, "--name", webAppName, "--output", "json", "--query"];
        var (names, namesProblem) = await ReadAsync(
            az,
            [.. settingsList, NamesQuery],
            $"the app setting names of '{webAppName}'",
            root => NamesOf(root, name => !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl)),
            cancellationToken).ConfigureAwait(false);
        if (names is null)
        {
            return Unreadable(namesProblem!, siteExists: true);
        }

        // .NET reads configuration keys without case, and the query compares with case.
        var matches = names.Where(name => string.Equals(name, SettingName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
        {
            return Of(null);
        }

        if (matches.Count > 1)
        {
            return Unreadable($"'{webAppName}' has more than one Environment app setting ({string.Join(", ", matches)})", siteExists: true);
        }

        var (value, valueProblem) = await ReadAsync(
            az,
            [.. settingsList, $"[?name=='{matches[0]}'].{{name:name, value:value}}"],
            subject,
            root => root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 1 && StringOf(root[0], "name") == matches[0]
                ? StringOf(root[0], "value")?.Trim()
                : null,
            cancellationToken).ConfigureAwait(false);
        if (value is null)
        {
            return Unreadable(valueProblem!, siteExists: true);
        }

        return EnvironmentSetting.IsValid(value)
            ? Of(value)
            : Unreadable($"{subject} is blank or not a plain value", siteExists: true);
    }

    private const string SettingName = "Environment";

    /// <summary>One name per record. Unlike <c>[].name</c>, it keeps a record without a name, as null.</summary>
    internal const string NamesQuery = "map(&name, @)";

    internal static JsonDocumentOptions UniqueProperties { get; } = new() { AllowDuplicateProperties = false };

    /// <summary>
    /// Reads the site resource alone, with one request. 'az webapp show' reads more than that,
    /// the publishing credentials among it, and fails when any of its requests does.
    /// </summary>
    private static async Task<LiveEnvironment> ReadSiteAsync(IAzureCliRunner az, string resourceGroupId, string resourceGroupName, string webAppName, CancellationToken cancellationToken)
    {
        var subject = $"the WebApp '{webAppName}'";
        var siteId = $"{resourceGroupId}/providers/{SiteType}/{webAppName}";
        var result = await az.TryRunAsync(
            ["rest", "--method", "get", "--url", $"{siteId}?api-version=2022-03-01", "--query", "{id:id}", "--output", "json"],
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return IsMissing(result.StandardError, resourceGroupName, webAppName) ? Absent : Unreadable(FailureOf(result, subject));
        }

        return string.Equals(Parse(result.StandardOutput, root => StringOf(root, "id")), siteId, StringComparison.OrdinalIgnoreCase)
            ? Of(null)
            : Unreadable(UnexpectedAnswer(subject));
    }

    private const string SiteType = "Microsoft.Web/sites";

    /// <summary>
    /// True only when the error is Azure Resource Manager's answer that this very site does not
    /// exist. 'az rest' prints the reason and the body, and the body names the resource: a missing
    /// child resource, another site or a refusal that quotes such a text does not count.
    /// </summary>
    internal static bool IsMissing(string standardError, string resourceGroupName, string webAppName) =>
        ParseRestError(standardError) is ("ResourceNotFound", { } message)
        && message.StartsWith(
            $"The Resource '{SiteType}/{webAppName}' under resource group '{resourceGroupName}' was not found.",
            StringComparison.OrdinalIgnoreCase);

    internal static (string Code, string Message)? ParseRestError(string standardError)
    {
        var match = RestErrorPattern().Match(standardError.Trim());
        if (!match.Success)
        {
            return null;
        }

        return Parse(match.Groups["body"].Value, root =>
            root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("error", out var error)
            && StringOf(error, "code") is { } code
            && StringOf(error, "message") is { } message
                ? Tuple.Create(code, message)
                : null) is { } parsed
            ? (parsed.Item1, parsed.Item2)
            : null;
    }

    [GeneratedRegex(@"\AERROR: [A-Za-z ]*\((?<body>\{.*\})\)\z", RegexOptions.Singleline)]
    private static partial Regex RestErrorPattern();

    private static async Task<(T? Answer, string? Problem)> ReadAsync<T>(
        IAzureCliRunner az,
        IReadOnlyList<string> arguments,
        string subject,
        Func<JsonElement, T?> read,
        CancellationToken cancellationToken)
        where T : class
    {
        var result = await az.TryRunAsync(arguments, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return (null, FailureOf(result, subject));
        }

        return Parse(result.StandardOutput, read) is { } answer ? (answer, null) : (null, UnexpectedAnswer(subject));
    }

    internal static T? Parse<T>(string json, Func<JsonElement, T?> read)
        where T : class
    {
        try
        {
            using var document = JsonDocument.Parse(json, UniqueProperties);
            return read(document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Not JSON, a property given twice, or a string that is not valid Unicode.
            return null;
        }
    }

    internal static string UnexpectedAnswer(string subject) => $"az returned an unexpected answer for {subject}";

    /// <summary>
    /// Names the kind of failure and the exit code. The error text itself is not repeated: for
    /// these reads it may quote app settings.
    /// </summary>
    internal static string FailureOf(ProcessResult result, string subject)
    {
        bool Mentions(params string[] texts) => texts.Any(text => result.StandardError.Contains(text, StringComparison.OrdinalIgnoreCase));

        var kind = Mentions("AuthorizationFailed", "Forbidden") ? "permission denied, "
            : Mentions("az login", "AADSTS", "AuthenticationToken") ? "not signed in, "
            : Mentions("TooManyRequests", "throttl") ? "throttled, "
            : Mentions("NotFound") ? "not found, "
            : string.Empty;
        return FormattableString.Invariant($"az could not read {subject} ({kind}exit code {result.ExitCode})");
    }

    /// <summary>The names of an array, or null when it is none or an entry is no valid name.</summary>
    internal static List<string>? NamesOf(JsonElement root, Func<string, bool> isValid)
    {
        if (root.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var names = root.EnumerateArray().Select(AsString).ToList();
        return names.TrueForAll(name => name is not null && isValid(name)) ? names.ConvertAll(name => name!) : null;
    }

    /// <summary>
    /// A plain site name: up to 60 ASCII letters, digits and inner hyphens. App Service allows other
    /// letters too; a list with such a name costs one more read, and never hides the site.
    /// </summary>
    private static bool IsSiteName(string name) =>
        name.Length is > 0 and <= 60
        && name[0] != '-'
        && name[^1] != '-'
        && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');

    private static string? AsString(JsonElement element) => element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    internal static string? StringOf(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) ? AsString(value) : null;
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

        if (live.SiteExists != false)
        {
            report.AddRange(DescribeChanges(live, name, value, alerts));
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

    /// <summary>The values under which the WebApp lists its demo endpoints; a test keeps it in step.</summary>
    public static bool ListsDemoEndpoints(string value) => value.Trim().ToLowerInvariant() is "dev" or "sbdev";

    /// <summary>What a value that is no longer a development one changes, by the rule of each reader.</summary>
    private static IEnumerable<string> DescribeChanges(LiveEnvironment live, string name, string value, EnvironmentAlertImpact alerts)
    {
        // A site without the setting runs on the 'dev' in the WebApp's own appsettings.json.
        var before = live.Value ?? "dev";
        var leavesDevelopment = IsDevelopment(before) && !IsDevelopment(value);
        var hidesDemoEndpoints = ListsDemoEndpoints(before) && !ListsDemoEndpoints(value);

        // What the templates set follows the last deployment, which a value set by hand did not change.
        var leavesDevelopmentDeployment = !IsDevelopment(value) && (leavesDevelopment || IsDevelopment(name));

        if (leavesDevelopment || hidesDemoEndpoints)
        {
            yield return live.Problem is null
                ? "With the new value, this run changes the following:"
                : "If the current value is dev, this run changes the following:";
            yield return "  - The WebApp restarts, as with every app setting change.";
            yield return "  - MCP action previews that are still open must be prepared again.";
        }

        if (leavesDevelopment)
        {
            yield return "  - Purging an endpoint needs a site Owner.";
            yield return "  - Simulation runs only where NimBus:Simulation:AllowedEnvironments lists the value, and never on a production name.";
        }

        if (hidesDemoEndpoints)
        {
            yield return "  - The demo endpoints Alice, Bob and Charlie are no longer listed.";
        }

        if (!leavesDevelopmentDeployment)
        {
            yield break;
        }

        if (!leavesDevelopment && !hidesDemoEndpoints)
        {
            yield return "If the last deployment used a development value, this run changes the following:";
            yield return "  - The WebApp restarts, as with every app setting change.";
        }

        yield return "  - The app settings ASPNETCORE_DETAILEDERRORS and ASPNETCORE_CAPTURESTARTUPERRORS are removed.";
        if (alerts.Explicit == false)
        {
            yield break;
        }

        yield return FormattableString.Invariant(
            $"  - {AlertRuleCount(alerts.ExternalSql)} Azure Monitor alert rules are on. Those that do not exist yet are created, and Azure bills them.") +
            (alerts.Explicit is null
                ? $" {MonitorSelection.AlertsOption} off on this run and later ones leaves them out; passing it only later does not delete rules that exist."
                : string.Empty);
        if (!alerts.Notifies)
        {
            yield return $"    Without {MonitorSelection.ActionGroupOption} or {MonitorSelection.AlertEmailOption} those rules notify nobody; they show in the Azure portal only.";
        }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9 ._-]{0,62}[A-Za-z0-9])?\z")]
    private static partial Regex ValuePattern();
}
