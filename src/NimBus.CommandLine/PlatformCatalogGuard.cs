using System.Text.Json;

namespace NimBus.CommandLine;

/// <summary>
/// Prevents an accidental deployment of the built-in demo catalog over a WebApp running an
/// installation's own <c>IPlatform</c> catalog, and discovers exact setting spellings for
/// explicit resets via <c>--use-built-in-catalog</c>.
/// </summary>
internal static class PlatformCatalogGuard
{
    internal const string UseBuiltInCatalogOption = "--use-built-in-catalog";

    internal const string UseBuiltInCatalogDescription =
        "Deploy NimBus's built-in catalog intentionally, replacing any custom platform catalog on the WebApp and clearing NimBus__PlatformType and NimBus__PlatformAssembly. Cannot be combined with --platform-package, --assembly, or --only resolver.";

    internal const string PlatformTypeSettingName = "NimBus__PlatformType";
    internal const string PlatformAssemblySettingName = "NimBus__PlatformAssembly";

    private const string SiteType = "Microsoft.Web/sites";

    /// <summary>Rejects conflicting combinations with <see cref="UseBuiltInCatalogOption"/>.</summary>
    public static void ValidateOptions(bool useBuiltInCatalog, bool hasPlatformPackage, bool hasAssembly, AppDeploymentTarget target)
    {
        if (!useBuiltInCatalog) return;
        if (hasPlatformPackage) throw new CommandException($"{UseBuiltInCatalogOption} cannot be combined with --platform-package.");
        if (hasAssembly) throw new CommandException($"{UseBuiltInCatalogOption} cannot be combined with --assembly.");
        if (target == AppDeploymentTarget.Resolver) throw new CommandException($"{UseBuiltInCatalogOption} cannot be combined with --only resolver.");
    }

    /// <summary>
    /// Pre-bootstrap check for <c>nb setup</c>: runs right after login and before provider
    /// registration. Resolves the target WebApp name (including any recorded postfix), refuses
    /// when a custom catalog is live or the state cannot be established, and on an explicit
    /// reset discovers the exact setting spellings to delete so the later app step does not
    /// query Azure again.
    /// </summary>
    public static async Task<PrecheckedPlatformCatalog> EnsureSetupAllowedAsync(
        IAzureCliRunner az,
        string solutionId,
        string environment,
        string resourceGroupName,
        string? explicitPostfix,
        bool useBuiltInCatalog,
        CancellationToken cancellationToken)
    {
        var rgAction = useBuiltInCatalog
            ? $"read resource group '{resourceGroupName}' to discover its WebApp's platform catalog settings"
            : $"read resource group '{resourceGroupName}' to check whether its WebApp uses a custom platform catalog";
        var rgResult = await az.TryRunAsync(
            ["group", "show", "--name", resourceGroupName, "--query", "{id:id, location:location, tags:tags}", "--output", "json"],
            cancellationToken).ConfigureAwait(false);
        if (!rgResult.Succeeded)
        {
            if (IsResourceGroupMissing(rgResult.StandardError, resourceGroupName))
            {
                var fallbackNames = NamingConventions.Build(solutionId, environment, serviceBusNamespaceName: null, ResourceNaming.NormalizePostfix(explicitPostfix));
                return new PrecheckedPlatformCatalog(fallbackNames.WebAppName, Array.Empty<string>());
            }

            var problem = LiveEnvironment.FailureOf(rgResult, $"resource group '{resourceGroupName}'");
            throw new CommandException(BuildUnreadableMessage(rgAction, problem, supportsAssembly: true, useBuiltInCatalog));
        }

        var rgInfo = LiveEnvironment.Parse(rgResult.StandardOutput, ResourceGroupTags.Parse);
        if (rgInfo is null)
        {
            var problem = LiveEnvironment.UnexpectedAnswer($"resource group '{resourceGroupName}'");
            throw new CommandException(BuildUnreadableMessage(rgAction, problem, supportsAssembly: true, useBuiltInCatalog));
        }

        var postfix = ResourceNaming.ResolvePostfix(explicitPostfix, rgInfo.Tags, resourceGroupName);
        var names = NamingConventions.Build(solutionId, environment, serviceBusNamespaceName: null, postfix);

        var settingsToDelete = await EnsureDeploymentAllowedAsync(
            az,
            rgInfo.Id,
            resourceGroupName,
            names.WebAppName,
            useBuiltInCatalog,
            supportsAssembly: true,
            cancellationToken).ConfigureAwait(false);

        return new PrecheckedPlatformCatalog(names.WebAppName, settingsToDelete);
    }

    /// <summary>
    /// Guards a WebApp deployment when no custom catalog is supplied. On an explicit reset
    /// (<paramref name="useBuiltInCatalog"/>), discovers exact matching setting spellings by name
    /// only (no value reads) and returns them for deletion.
    /// </summary>
    public static async Task<IReadOnlyList<string>> EnsureDeploymentAllowedAsync(
        IAzureCliRunner az,
        string resourceGroupId,
        string resourceGroupName,
        string webAppName,
        bool useBuiltInCatalog,
        bool supportsAssembly,
        CancellationToken cancellationToken)
    {
        var siteSubject = useBuiltInCatalog
            ? $"read the platform catalog settings on '{webAppName}' to clear them"
            : $"check whether '{webAppName}' uses a custom platform catalog";
        string[] settingsList = ["webapp", "config", "appsettings", "list", "--resource-group", resourceGroupName, "--name", webAppName, "--output", "json", "--query"];

        var namesResult = await az.TryRunAsync([.. settingsList, LiveEnvironment.NamesQuery], cancellationToken).ConfigureAwait(false);
        if (!namesResult.Succeeded)
        {
            var problem = await ConfirmAbsenceOrProblemAsync(az, resourceGroupId, resourceGroupName, webAppName, namesResult, cancellationToken).ConfigureAwait(false);
            if (problem is null) return Array.Empty<string>();
            throw new CommandException(BuildUnreadableMessage(siteSubject, problem, supportsAssembly, useBuiltInCatalog));
        }

        var names = LiveEnvironment.Parse(namesResult.StandardOutput, root => LiveEnvironment.NamesOf(root, name => !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl)));
        if (names is null)
        {
            throw new CommandException(BuildUnreadableMessage(siteSubject, LiveEnvironment.UnexpectedAnswer($"the app setting names of '{webAppName}'"), supportsAssembly, useBuiltInCatalog));
        }

        var typeMatches = names.Where(n => string.Equals(n, PlatformTypeSettingName, StringComparison.OrdinalIgnoreCase)).ToList();
        var assemblyMatches = names.Where(n => string.Equals(n, PlatformAssemblySettingName, StringComparison.OrdinalIgnoreCase)).ToList();

        if (useBuiltInCatalog) return typeMatches.Concat(assemblyMatches).ToList();
        if (typeMatches.Count == 0) return Array.Empty<string>();
        if (typeMatches.Count > 1)
        {
            throw new CommandException(BuildUnreadableMessage(siteSubject, $"'{webAppName}' has more than one {PlatformTypeSettingName} app setting ({string.Join(", ", typeMatches)})", supportsAssembly, useBuiltInCatalog: false));
        }

        if (assemblyMatches.Count > 1)
        {
            throw new CommandException(BuildUnreadableMessage(siteSubject, $"'{webAppName}' has more than one {PlatformAssemblySettingName} app setting ({string.Join(", ", assemblyMatches)})", supportsAssembly, useBuiltInCatalog: false));
        }

        var typeKey = typeMatches[0];
        var assemblyKey = assemblyMatches.Count == 1 ? assemblyMatches[0] : null;
        var expectedKeys = assemblyKey is null ? new[] { typeKey } : new[] { typeKey, assemblyKey };
        var query = assemblyKey is null
            ? $"[?name=='{typeKey}'].{{name:name, value:value}}"
            : $"[?name=='{typeKey}' || name=='{assemblyKey}'].{{name:name, value:value}}";

        var valuesResult = await az.TryRunAsync([.. settingsList, query], cancellationToken).ConfigureAwait(false);
        if (!valuesResult.Succeeded)
        {
            throw new CommandException(BuildUnreadableMessage(siteSubject, LiveEnvironment.FailureOf(valuesResult, $"the platform catalog settings of '{webAppName}'"), supportsAssembly, useBuiltInCatalog: false));
        }

        var values = LiveEnvironment.Parse(valuesResult.StandardOutput, root => ParseExactSettings(root, expectedKeys));
        if (values is null)
        {
            throw new CommandException(BuildUnreadableMessage(siteSubject, LiveEnvironment.UnexpectedAnswer($"the platform catalog settings of '{webAppName}'"), supportsAssembly, useBuiltInCatalog: false));
        }

        var typeValue = values[typeKey].Trim();
        if (string.IsNullOrWhiteSpace(typeValue)) return Array.Empty<string>();

        var assemblyValue = assemblyKey is not null ? values[assemblyKey].Trim() : null;
        throw new CommandException(BuildRefusalMessage(webAppName, typeKey, typeValue, assemblyKey, string.IsNullOrWhiteSpace(assemblyValue) ? null : assemblyValue, supportsAssembly));
    }

    private static async Task<string?> ConfirmAbsenceOrProblemAsync(
        IAzureCliRunner az,
        string resourceGroupId,
        string resourceGroupName,
        string webAppName,
        ProcessResult namesResult,
        CancellationToken cancellationToken)
    {
        var siteId = $"{resourceGroupId}/providers/{SiteType}/{webAppName}";
        var siteResult = await az.TryRunAsync(["rest", "--method", "get", "--url", $"{siteId}?api-version=2022-03-01", "--query", "{id:id}", "--output", "json"], cancellationToken).ConfigureAwait(false);
        if (!siteResult.Succeeded)
        {
            return LiveEnvironment.IsMissing(siteResult.StandardError, resourceGroupName, webAppName) || IsWebProviderUnregistered(siteResult.StandardError)
                ? null
                : LiveEnvironment.FailureOf(siteResult, $"the WebApp '{webAppName}'");
        }

        var returnedId = LiveEnvironment.Parse(siteResult.StandardOutput, root => LiveEnvironment.StringOf(root, "id"));
        return string.Equals(returnedId, siteId, StringComparison.OrdinalIgnoreCase)
            ? LiveEnvironment.FailureOf(namesResult, $"the app setting names of '{webAppName}'")
            : LiveEnvironment.UnexpectedAnswer($"the WebApp '{webAppName}'");
    }

    private static bool IsWebProviderUnregistered(string standardError) =>
        LiveEnvironment.ParseRestError(standardError) is ("MissingSubscriptionRegistration", { } message)
        && message.StartsWith("The subscription is not registered to use namespace 'Microsoft.Web'.", StringComparison.OrdinalIgnoreCase);

    private static bool IsResourceGroupMissing(string standardError, string resourceGroupName)
    {
        var expected = $"Resource group '{resourceGroupName}' could not be found.";
        if (LiveEnvironment.ParseRestError(standardError) is ("ResourceGroupNotFound", { } message) && string.Equals(message, expected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var normalized = standardError.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        return string.Equals(normalized, $"ERROR: {expected}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, $"ERROR: (ResourceGroupNotFound) {expected}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, $"ERROR: (ResourceGroupNotFound) {expected}\nCode: ResourceGroupNotFound\nMessage: {expected}", StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string>? ParseExactSettings(JsonElement root, string[] expectedKeys)
    {
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != expectedKeys.Length) return null;

        var expected = new HashSet<string>(expectedKeys, StringComparer.Ordinal);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in root.EnumerateArray())
        {
            var name = LiveEnvironment.StringOf(item, "name");
            if (name is null || !expected.Contains(name)) return null;

            var value = LiveEnvironment.StringOf(item, "value");
            if (value is null || !values.TryAdd(name, value)) return null;
        }

        return values.Count == expectedKeys.Length ? values : null;
    }

    private static string BuildRefusalMessage(string webAppName, string typeKey, string typeValue, string? assemblyKey, string? assemblyValue, bool supportsAssembly)
    {
        var found = assemblyKey is not null && assemblyValue is not null
            ? $"{typeKey}='{typeValue}', {assemblyKey}='{assemblyValue}'"
            : $"{typeKey}='{typeValue}'";
        var keep = supportsAssembly
            ? "To keep your catalog, pass --platform-package <Id@Version> (with --platform-feed <URL> if it lives on a private feed) or --assembly <PATH> (with --platform <TYPE> if it exposes more than one)."
            : "To keep your catalog, pass --platform-package <Id@Version> (with --platform-feed <URL> if it lives on a private feed, and --platform <TYPE> if the package exposes more than one).";

        var assemblyLogHint = supportsAssembly
            ? "after an --assembly deployment, it names the assembly instead"
            : "after a local-assembly deployment, it names the assembly instead";

        return $"Refusing to deploy the built-in catalog to '{webAppName}': the WebApp currently uses a custom platform catalog ({found}). Nothing was deployed by this command.{Environment.NewLine}" +
            $"{keep} Look for 'Using platform' or 'Staged the WebApp' in the log of the last successful deployment to find the package ID and version ({assemblyLogHint}).{Environment.NewLine}" +
            $"To replace it with NimBus's built-in catalog and clear those settings, pass {UseBuiltInCatalogOption}. Replacing the catalog also removes the PII masking that your catalog defines.";
    }

    private static string BuildUnreadableMessage(string action, string problem, bool supportsAssembly, bool useBuiltInCatalog)
    {
        var recovery = useBuiltInCatalog
            ? "Fix that and rerun."
            : $"Fix that and rerun, pass {(supportsAssembly ? "--platform-package <Id@Version> or --assembly <PATH>" : "--platform-package <Id@Version>")} to deploy your catalog, or pass {UseBuiltInCatalogOption} to replace it with NimBus's built-in catalog.";
        return $"Could not {action}: {problem}. Nothing was deployed by this command.{Environment.NewLine}{recovery}";
    }
}
