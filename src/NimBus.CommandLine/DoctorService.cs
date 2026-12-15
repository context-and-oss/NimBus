using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NimBus.CommandLine;

internal enum DoctorCheckStatus
{
    Pass,
    Warn,
    Fail,
}

internal sealed record DoctorCheckResult(
    string Category,
    string Name,
    DoctorCheckStatus Status,
    string Detail,
    string? Remediation = null);

internal sealed record DoctorOptions(
    bool CheckLocal,
    bool CheckAzure,
    string? ResourceGroupName = null,
    string? SolutionId = null,
    string? Environment = null,
    StorageProviderChoice? StorageProvider = null);

internal sealed record DoctorReport(IReadOnlyList<DoctorCheckResult> Checks)
{
    public bool HasFailures => Checks.Any(c => c.Status == DoctorCheckStatus.Fail);

    public int PassCount => Checks.Count(c => c.Status == DoctorCheckStatus.Pass);

    public int WarnCount => Checks.Count(c => c.Status == DoctorCheckStatus.Warn);

    public int FailCount => Checks.Count(c => c.Status == DoctorCheckStatus.Fail);
}

/// <summary>
/// Runs local developer workstation and Azure deployment preflight checks for <c>nb doctor</c>.
/// </summary>
internal sealed class DoctorService
{
    internal static readonly Version MinimumDotNetSdkVersion = new(10, 0, 0);
    internal static readonly Version MinimumAzureCliVersion = new(2, 60, 0);
    internal static readonly Version MinimumBicepVersion = new(0, 35, 1);
    internal static readonly Version MinimumNodeVersion = new(22, 0, 0);
    internal static readonly Version MinimumFunctionsCoreToolsVersion = new(4, 0, 0);

    internal static readonly string[] CoreAzureProviders =
    [
        "Microsoft.ServiceBus",
        "Microsoft.Web",
        "Microsoft.Storage",
        "Microsoft.Insights",
        "Microsoft.OperationalInsights",
        "Microsoft.KeyVault",
    ];

    internal static readonly string[] SqlAzureProviders =
    [
        "Microsoft.Sql",
        "Microsoft.Network",
        "Microsoft.App",
    ];

    internal static readonly string[] CosmosAzureProviders =
    [
        "Microsoft.DocumentDB",
    ];

    private const string EventGridProvider = "Microsoft.EventGrid";

    private const string OwnerRoleId = "8e3af657-a8ff-443c-a75c-2fe8c4bcb635";
    private const string ContributorRoleId = "b24988ac-6180-42a0-ab88-20f7382dd24c";
    private const string RbacAdminRoleId = "f58310d9-a9f6-439a-9e8d-f62e7b41a168";

    private static readonly Regex SemVerPattern = new(@"\b(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IProcessRunner _processRunner;
    private readonly IAzureCliRunner _az;

    public DoctorService()
        : this(new ProcessRunner(), new AzureCliRunner())
    {
    }

    internal DoctorService(IProcessRunner processRunner, IAzureCliRunner az)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _az = az ?? throw new ArgumentNullException(nameof(az));
    }

    public async Task<DoctorReport> RunAsync(DoctorOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var checks = new List<DoctorCheckResult>();

        if (options.CheckLocal)
        {
            checks.Add(await CheckDotNetSdkAsync(cancellationToken).ConfigureAwait(false));
            checks.Add(await CheckContainerRuntimeAsync(cancellationToken).ConfigureAwait(false));
            checks.Add(await CheckAspireCliAsync(cancellationToken).ConfigureAwait(false));
            checks.Add(await CheckDevCertsAsync(cancellationToken).ConfigureAwait(false));
            checks.Add(await CheckNodeAsync(cancellationToken).ConfigureAwait(false));
            checks.Add(await CheckFunctionsCoreToolsAsync(cancellationToken).ConfigureAwait(false));
        }

        if (options.CheckAzure)
        {
            await RunAzureChecksAsync(options, checks, cancellationToken).ConfigureAwait(false);
        }

        return new DoctorReport(checks);
    }

    internal static IReadOnlyList<string> RequiredProvidersFor(StorageProviderChoice? storageProvider)
    {
        var providers = new List<string>(CoreAzureProviders);
        if (storageProvider == StorageProviderChoice.SqlServer)
        {
            providers.AddRange(SqlAzureProviders);
        }
        else if (storageProvider == StorageProviderChoice.Cosmos)
        {
            providers.AddRange(CosmosAzureProviders);
        }
        else
        {
            providers.AddRange(SqlAzureProviders);
            providers.AddRange(CosmosAzureProviders);
        }

        return providers;
    }

    internal static Version? TryParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = SemVerPattern.Match(text);
        if (!match.Success)
        {
            return null;
        }

        var major = int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture);
        var minor = int.Parse(match.Groups["minor"].Value, CultureInfo.InvariantCulture);
        var patch = int.Parse(match.Groups["patch"].Value, CultureInfo.InvariantCulture);
        return new Version(major, minor, patch);
    }

    private async Task<DoctorCheckResult> CheckDotNetSdkAsync(CancellationToken cancellationToken)
    {
        var result = await TryRunToolAsync("dotnet", ["--version"], cancellationToken).ConfigureAwait(false);
        if (result is null || !result.Succeeded)
        {
            return new DoctorCheckResult(
                "Local",
                ".NET SDK",
                DoctorCheckStatus.Fail,
                "dotnet SDK was not found on PATH.",
                "Install the .NET 10 SDK from https://dotnet.microsoft.com/download.");
        }

        var version = TryParseVersion(result.StandardOutput);
        if (version is null)
        {
            return new DoctorCheckResult(
                "Local",
                ".NET SDK",
                DoctorCheckStatus.Warn,
                $"Could not parse dotnet version '{result.StandardOutput.Trim()}'.");
        }

        if (version < MinimumDotNetSdkVersion)
        {
            return new DoctorCheckResult(
                "Local",
                ".NET SDK",
                DoctorCheckStatus.Fail,
                $"Found .NET SDK {version}, but NimBus requires .NET {MinimumDotNetSdkVersion.Major}.0 or newer.",
                "Install the .NET 10 SDK from https://dotnet.microsoft.com/download.");
        }

        return new DoctorCheckResult("Local", ".NET SDK", DoctorCheckStatus.Pass, $".NET SDK {version}");
    }

    private async Task<DoctorCheckResult> CheckContainerRuntimeAsync(CancellationToken cancellationToken)
    {
        var docker = await TryRunToolAsync("docker", ["info", "--format", "{{.ServerVersion}}"], cancellationToken).ConfigureAwait(false);
        if (docker is { Succeeded: true })
        {
            var version = docker.StandardOutput.Trim();
            return new DoctorCheckResult(
                "Local",
                "Container runtime",
                DoctorCheckStatus.Pass,
                string.IsNullOrWhiteSpace(version) ? "Docker daemon is running." : $"Docker {version} is running.");
        }

        var podman = await TryRunToolAsync("podman", ["info", "--format", "{{.Version.Version}}"], cancellationToken).ConfigureAwait(false);
        if (podman is { Succeeded: true })
        {
            var version = podman.StandardOutput.Trim();
            return new DoctorCheckResult(
                "Local",
                "Container runtime",
                DoctorCheckStatus.Pass,
                string.IsNullOrWhiteSpace(version) ? "Podman is running." : $"Podman {version} is running.");
        }

        return new DoctorCheckResult(
            "Local",
            "Container runtime",
            DoctorCheckStatus.Fail,
            "No running Docker or Podman daemon was detected (required for the Aspire SQL Server container).",
            "Start Docker Desktop / Colima / Podman, or point AddNimBus() at an existing database with .WithSqlServerStore(...).");
    }

    private async Task<DoctorCheckResult> CheckAspireCliAsync(CancellationToken cancellationToken)
    {
        var result = await TryRunToolAsync("aspire", ["--version"], cancellationToken).ConfigureAwait(false);
        if (result is null || !result.Succeeded)
        {
            return new DoctorCheckResult(
                "Local",
                "Aspire CLI",
                DoctorCheckStatus.Warn,
                "aspire CLI was not found on PATH (optional: 'dotnet run --project *.AppHost' still works).",
                "Install the Aspire CLI: https://aspire.dev/get-started/install-cli/");
        }

        var versionText = result.StandardOutput.Trim();
        return new DoctorCheckResult(
            "Local",
            "Aspire CLI",
            DoctorCheckStatus.Pass,
            string.IsNullOrWhiteSpace(versionText) ? "aspire CLI is installed." : $"aspire {versionText}");
    }

    private async Task<DoctorCheckResult> CheckDevCertsAsync(CancellationToken cancellationToken)
    {
        var result = await TryRunToolAsync("dotnet", ["dev-certs", "https", "--check", "--trust"], cancellationToken).ConfigureAwait(false);
        if (result is { Succeeded: true })
        {
            return new DoctorCheckResult(
                "Local",
                "HTTPS dev certificate",
                DoctorCheckStatus.Pass,
                "ASP.NET Core HTTPS development certificate is trusted.");
        }

        return new DoctorCheckResult(
            "Local",
            "HTTPS dev certificate",
            DoctorCheckStatus.Warn,
            "ASP.NET Core HTTPS development certificate is missing or not trusted.",
            "Run: dotnet dev-certs https --trust");
    }

    // Node.js and the Functions Core Tools only warn: an nb init starter runs the Resolver and
    // WebApp from their tool packages and needs neither, while the CRM/ERP sample needs both.
    private async Task<DoctorCheckResult> CheckNodeAsync(CancellationToken cancellationToken)
    {
        const string name = "Node.js";
        const string remediation = "Install Node.js 22 or newer from https://nodejs.org/.";
        var result = await TryRunToolAsync("node", ["--version"], cancellationToken).ConfigureAwait(false);
        if (result is null || !result.Succeeded)
        {
            return new DoctorCheckResult(
                "Local",
                name,
                DoctorCheckStatus.Warn,
                "node was not found on PATH (needed for JavaScript frontends such as the CRM/ERP sample's; an 'nb init' starter doesn't use it).",
                remediation);
        }

        // node prints "v22.12.0"; the leading 'v' leaves no word boundary for the version pattern.
        var versionText = result.StandardOutput.Trim().TrimStart('v', 'V');
        var version = TryParseVersion(versionText);
        if (version is null)
        {
            return new DoctorCheckResult("Local", name, DoctorCheckStatus.Warn, $"Could not parse node version '{result.StandardOutput.Trim()}'.");
        }

        if (version < MinimumNodeVersion)
        {
            return new DoctorCheckResult(
                "Local",
                name,
                DoctorCheckStatus.Warn,
                $"Found Node.js {version}; JavaScript frontends such as the CRM/ERP sample's need Node.js {MinimumNodeVersion.Major} or newer.",
                remediation);
        }

        return new DoctorCheckResult("Local", name, DoctorCheckStatus.Pass, $"Node.js {version}");
    }

    private async Task<DoctorCheckResult> CheckFunctionsCoreToolsAsync(CancellationToken cancellationToken)
    {
        const string name = "Azure Functions Core Tools";
        const string remediation = "Install Azure Functions Core Tools v4: https://learn.microsoft.com/azure/azure-functions/functions-run-local";
        var result = await TryRunToolAsync("func", ["--version"], cancellationToken).ConfigureAwait(false);
        if ((result is null || !result.Succeeded) && OperatingSystem.IsWindows())
        {
            // npm installs func as func.cmd, which a process start without a shell does not resolve.
            result = await TryRunToolAsync("cmd.exe", ["/c", "func --version"], cancellationToken).ConfigureAwait(false);
        }

        if (result is null || !result.Succeeded)
        {
            return new DoctorCheckResult(
                "Local",
                name,
                DoctorCheckStatus.Warn,
                "func was not found on PATH (needed to run Azure Functions apps locally, such as the CRM/ERP sample's Resolver and adapters; an 'nb init' starter doesn't use it).",
                remediation);
        }

        var version = TryParseVersion(result.StandardOutput);
        if (version is null)
        {
            return new DoctorCheckResult("Local", name, DoctorCheckStatus.Warn, $"Could not parse func version '{result.StandardOutput.Trim()}'.");
        }

        if (version < MinimumFunctionsCoreToolsVersion)
        {
            return new DoctorCheckResult(
                "Local",
                name,
                DoctorCheckStatus.Warn,
                $"Found Azure Functions Core Tools {version}; .NET 10 Functions apps need v{MinimumFunctionsCoreToolsVersion.Major}.",
                remediation);
        }

        return new DoctorCheckResult("Local", name, DoctorCheckStatus.Pass, $"Azure Functions Core Tools {version}");
    }

    private async Task RunAzureChecksAsync(DoctorOptions options, List<DoctorCheckResult> checks, CancellationToken cancellationToken)
    {
        var azVersionCheck = await CheckAzureCliVersionAsync(cancellationToken).ConfigureAwait(false);
        checks.Add(azVersionCheck);

        var bicepCheck = await CheckBicepVersionAsync(cancellationToken).ConfigureAwait(false);
        checks.Add(bicepCheck);

        if (azVersionCheck.Status == DoctorCheckStatus.Fail)
        {
            return;
        }

        var (loginCheck, account) = await CheckAzureLoginAsync(cancellationToken).ConfigureAwait(false);
        checks.Add(loginCheck);

        if (!string.IsNullOrWhiteSpace(options.SolutionId) && !string.IsNullOrWhiteSpace(options.Environment))
        {
            checks.Add(CheckDerivedNames(options.SolutionId!, options.Environment!, options.StorageProvider));
        }

        if (account is null)
        {
            return;
        }

        checks.Add(await CheckResourceProvidersAsync(options.StorageProvider, cancellationToken).ConfigureAwait(false));

        if (!string.IsNullOrWhiteSpace(options.ResourceGroupName))
        {
            var (rgCheck, rgId) = await CheckResourceGroupAsync(options.ResourceGroupName!, cancellationToken).ConfigureAwait(false);
            checks.Add(rgCheck);

            var rbacScope = rgId ?? $"/subscriptions/{account.SubscriptionId}";
            checks.Add(await CheckRbacAsync(account, rbacScope, rgId is not null ? options.ResourceGroupName! : $"subscription {account.SubscriptionId}", cancellationToken).ConfigureAwait(false));
        }

        if (!string.IsNullOrWhiteSpace(options.SolutionId) && !string.IsNullOrWhiteSpace(options.Environment))
        {
            var softDeletedKv = await CheckSoftDeletedKeyVaultAsync(options.SolutionId!, options.Environment!, cancellationToken).ConfigureAwait(false);
            if (softDeletedKv is not null)
            {
                checks.Add(softDeletedKv);
            }
        }
    }

    private async Task<DoctorCheckResult> CheckAzureCliVersionAsync(CancellationToken cancellationToken)
    {
        ProcessResult result;
        try
        {
            result = await _az.TryRunAsync(["version", "--output", "json"], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or CommandException or FileNotFoundException)
        {
            return new DoctorCheckResult(
                "Azure",
                "Azure CLI",
                DoctorCheckStatus.Fail,
                "Azure CLI ('az') was not found on PATH.",
                "Install Azure CLI >= 2.60.0 from https://learn.microsoft.com/cli/azure/install-azure-cli.");
        }

        if (!result.Succeeded)
        {
            return new DoctorCheckResult(
                "Azure",
                "Azure CLI",
                DoctorCheckStatus.Fail,
                "Azure CLI ('az') failed to report its version.",
                "Install or repair Azure CLI >= 2.60.0: https://learn.microsoft.com/cli/azure/install-azure-cli.");
        }

        try
        {
            using var doc = JsonDocument.Parse(result.StandardOutput);
            var raw = doc.RootElement.TryGetProperty("azure-cli", out var prop) ? prop.GetString() : null;
            var version = TryParseVersion(raw);
            if (version is null)
            {
                return new DoctorCheckResult("Azure", "Azure CLI", DoctorCheckStatus.Warn, $"Could not parse Azure CLI version '{raw}'.");
            }

            if (version < MinimumAzureCliVersion)
            {
                return new DoctorCheckResult(
                    "Azure",
                    "Azure CLI",
                    DoctorCheckStatus.Fail,
                    $"Azure CLI {version} is too old; Flex Consumption deployments require >= {MinimumAzureCliVersion}.",
                    "Run: az upgrade");
            }

            return new DoctorCheckResult("Azure", "Azure CLI", DoctorCheckStatus.Pass, $"Azure CLI {version}");
        }
        catch (JsonException)
        {
            return new DoctorCheckResult("Azure", "Azure CLI", DoctorCheckStatus.Warn, "Could not parse 'az version --output json' output.");
        }
    }

    private async Task<DoctorCheckResult> CheckBicepVersionAsync(CancellationToken cancellationToken)
    {
        ProcessResult result;
        try
        {
            result = await _az.TryRunAsync(["bicep", "version"], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or CommandException or FileNotFoundException)
        {
            return new DoctorCheckResult(
                "Azure",
                "Bicep CLI",
                DoctorCheckStatus.Fail,
                "Could not invoke 'az bicep version'.",
                "Install Azure CLI and run: az bicep install");
        }

        if (!result.Succeeded)
        {
            return new DoctorCheckResult(
                "Azure",
                "Bicep CLI",
                DoctorCheckStatus.Fail,
                "Bicep CLI is not installed.",
                "Run: az bicep install");
        }

        var version = TryParseVersion(result.StandardOutput) ?? TryParseVersion(result.StandardError);
        if (version is null)
        {
            return new DoctorCheckResult("Azure", "Bicep CLI", DoctorCheckStatus.Warn, "Could not parse Bicep CLI version.");
        }

        if (version < MinimumBicepVersion)
        {
            return new DoctorCheckResult(
                "Azure",
                "Bicep CLI",
                DoctorCheckStatus.Fail,
                $"Bicep CLI {version} is too old; NimBus templates use secure outputs requiring >= {MinimumBicepVersion}.",
                "Run: az bicep upgrade");
        }

        return new DoctorCheckResult("Azure", "Bicep CLI", DoctorCheckStatus.Pass, $"Bicep CLI {version}");
    }

    private async Task<(DoctorCheckResult Check, AzureAccountInfo? Account)> CheckAzureLoginAsync(CancellationToken cancellationToken)
    {
        var (succeeded, account) = await AzureBootstrapService.TryReadAccountInfoAsync(_az, cancellationToken).ConfigureAwait(false);
        if (!succeeded)
        {
            return (
                new DoctorCheckResult(
                    "Azure",
                    "Azure login",
                    DoctorCheckStatus.Fail,
                    "Not logged in to Azure CLI.",
                    "Run: az login"),
                null);
        }

        if (account is null)
        {
            return (
                new DoctorCheckResult(
                    "Azure",
                    "Azure login",
                    DoctorCheckStatus.Warn,
                    "Logged in, but could not parse 'az account show' JSON."),
                null);
        }

        return (
            new DoctorCheckResult(
                "Azure",
                "Azure login",
                DoctorCheckStatus.Pass,
                $"Subscription '{account.SubscriptionName}' ({account.SubscriptionId}), tenant {account.TenantId}"),
            account);
    }

    private async Task<DoctorCheckResult> CheckResourceProvidersAsync(StorageProviderChoice? storageProvider, CancellationToken cancellationToken)
    {
        var states = await AzureBootstrapService.TryReadProviderStatesAsync(_az, cancellationToken).ConfigureAwait(false);
        if (states is null)
        {
            return new DoctorCheckResult(
                "Azure",
                "Resource providers",
                DoctorCheckStatus.Warn,
                "Could not query or parse subscription resource provider registrations.");
        }

        var required = RequiredProvidersFor(storageProvider);
        var missing = required
            .Where(ns => !states.TryGetValue(ns, out var state) || !string.Equals(state, "Registered", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (missing.Count > 0)
        {
            var registerCmd = string.Join(" && ", missing.Select(ns => $"az provider register --namespace {ns}"));
            return new DoctorCheckResult(
                "Azure",
                "Resource providers",
                DoctorCheckStatus.Fail,
                $"Unregistered providers: {string.Join(", ", missing)}.",
                $"Register once per subscription (nb setup also attempts this automatically): {registerCmd}");
        }

        var eventGridRegistered = states.TryGetValue(EventGridProvider, out var egState)
            && string.Equals(egState, "Registered", StringComparison.OrdinalIgnoreCase);
        if (!eventGridRegistered)
        {
            return new DoctorCheckResult(
                "Azure",
                "Resource providers",
                DoctorCheckStatus.Warn,
                $"All {required.Count} required providers are registered; optional {EventGridProvider} is not registered.",
                $"Only needed for Event Grid storage hooks: az provider register --namespace {EventGridProvider}");
        }

        return new DoctorCheckResult(
            "Azure",
            "Resource providers",
            DoctorCheckStatus.Pass,
            $"All {required.Count} required providers (plus {EventGridProvider}) are registered.");
    }

    private async Task<(DoctorCheckResult Check, string? ResourceGroupId)> CheckResourceGroupAsync(string resourceGroupName, CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(["group", "show", "--name", resourceGroupName, "--output", "json"], cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return (
                new DoctorCheckResult(
                    "Azure",
                    "Resource group",
                    DoctorCheckStatus.Warn,
                    $"Resource group '{resourceGroupName}' does not exist yet.",
                    $"Create it ahead of time or pass --create-resource-group --location <region> to nb setup."),
                null);
        }

        try
        {
            using var doc = JsonDocument.Parse(result.StandardOutput);
            var id = doc.RootElement.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var location = doc.RootElement.TryGetProperty("location", out var locProp) ? locProp.GetString() : null;
            return (
                new DoctorCheckResult(
                    "Azure",
                    "Resource group",
                    DoctorCheckStatus.Pass,
                    string.IsNullOrWhiteSpace(location)
                        ? $"Resource group '{resourceGroupName}' exists."
                        : $"Resource group '{resourceGroupName}' exists in '{location}'."),
                id);
        }
        catch (JsonException)
        {
            return (
                new DoctorCheckResult("Azure", "Resource group", DoctorCheckStatus.Pass, $"Resource group '{resourceGroupName}' exists."),
                null);
        }
    }

    private async Task<DoctorCheckResult> CheckRbacAsync(
        AzureAccountInfo account,
        string scope,
        string scopeLabel,
        CancellationToken cancellationToken)
    {
        var assignee = await ResolveCallerAssigneeAsync(account, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(assignee))
        {
            return new DoctorCheckResult(
                "Azure",
                "RBAC permissions",
                DoctorCheckStatus.Warn,
                $"Could not resolve signed-in principal to inspect RBAC on {scopeLabel}.",
                "Ensure the deploying identity has Owner, or Contributor + Role Based Access Control Administrator.");
        }

        var result = await _az.TryRunAsync(
            ["role", "assignment", "list", "--assignee", assignee, "--scope", scope, "--include-inherited", "--output", "json"],
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return new DoctorCheckResult(
                "Azure",
                "RBAC permissions",
                DoctorCheckStatus.Warn,
                $"Could not read role assignments on {scopeLabel}.",
                "Ensure the deploying identity has Owner, or Contributor + Role Based Access Control Administrator.");
        }

        var hasOwner = false;
        var hasContributor = false;
        var hasRbacAdmin = false;

        try
        {
            using var doc = JsonDocument.Parse(result.StandardOutput);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var assignment in doc.RootElement.EnumerateArray())
                {
                    var roleName = assignment.TryGetProperty("roleDefinitionName", out var rn) ? rn.GetString() ?? string.Empty : string.Empty;
                    var roleDefId = assignment.TryGetProperty("roleDefinitionId", out var ri) ? ri.GetString() ?? string.Empty : string.Empty;

                    if (string.Equals(roleName, "Owner", StringComparison.OrdinalIgnoreCase)
                        || roleDefId.EndsWith(OwnerRoleId, StringComparison.OrdinalIgnoreCase))
                    {
                        hasOwner = true;
                    }

                    if (string.Equals(roleName, "Contributor", StringComparison.OrdinalIgnoreCase)
                        || roleDefId.EndsWith(ContributorRoleId, StringComparison.OrdinalIgnoreCase))
                    {
                        hasContributor = true;
                    }

                    if (string.Equals(roleName, "Role Based Access Control Administrator", StringComparison.OrdinalIgnoreCase)
                        || roleDefId.EndsWith(RbacAdminRoleId, StringComparison.OrdinalIgnoreCase))
                    {
                        hasRbacAdmin = true;
                    }
                }
            }
        }
        catch (JsonException)
        {
            return new DoctorCheckResult("Azure", "RBAC permissions", DoctorCheckStatus.Warn, "Could not parse role assignment output.");
        }

        if (hasOwner)
        {
            return new DoctorCheckResult("Azure", "RBAC permissions", DoctorCheckStatus.Pass, $"Owner role found on {scopeLabel}.");
        }

        if (hasContributor && hasRbacAdmin)
        {
            return new DoctorCheckResult(
                "Azure",
                "RBAC permissions",
                DoctorCheckStatus.Pass,
                $"Contributor + Role Based Access Control Administrator found on {scopeLabel}.");
        }

        if (hasContributor)
        {
            return new DoctorCheckResult(
                "Azure",
                "RBAC permissions",
                DoctorCheckStatus.Fail,
                $"Only Contributor was found on {scopeLabel}; NimBus Bicep creates role assignments and requires Owner or Contributor + Role Based Access Control Administrator.",
                $"Grant Role Based Access Control Administrator (role {RbacAdminRoleId}) on {scopeLabel}.");
        }

        return new DoctorCheckResult(
            "Azure",
            "RBAC permissions",
            DoctorCheckStatus.Warn,
            $"No direct Owner or Contributor assignment was found for '{assignee}' on {scopeLabel} (group-inherited roles may not appear without Graph read access).",
            "Ensure the deploying identity has Owner, or Contributor + Role Based Access Control Administrator.");
    }

    private async Task<string?> ResolveCallerAssigneeAsync(AzureAccountInfo account, CancellationToken cancellationToken)
    {
        if (string.Equals(account.UserType, "user", StringComparison.OrdinalIgnoreCase))
        {
            var signedIn = await _az.TryRunAsync(["ad", "signed-in-user", "show", "--query", "id", "--output", "tsv"], cancellationToken).ConfigureAwait(false);
            if (signedIn.Succeeded && !string.IsNullOrWhiteSpace(signedIn.StandardOutput))
            {
                return signedIn.StandardOutput.Trim();
            }
        }

        return string.IsNullOrWhiteSpace(account.UserName) ? null : account.UserName;
    }

    internal static void ValidateCoreResourceLengths(DeploymentNames names, StorageProviderChoice? storageProvider)
    {
        if (names.FuncStorageAccountName.Length > 24)
        {
            throw new CommandException(
                $"The Functions storage account name '{names.FuncStorageAccountName}' is {names.FuncStorageAccountName.Length} characters; Azure allows at most 24 lowercase alphanumeric characters.");
        }

        if (names.ServiceBusNamespace.Length > 50)
        {
            throw new CommandException(
                $"The Service Bus namespace name '{names.ServiceBusNamespace}' is {names.ServiceBusNamespace.Length} characters; Azure allows at most 50.");
        }

        if (storageProvider != StorageProviderChoice.SqlServer && names.CosmosAccountName.Length > 44)
        {
            throw new CommandException(
                $"The Cosmos DB account name '{names.CosmosAccountName}' is {names.CosmosAccountName.Length} characters; Azure allows at most 44.");
        }

        if (storageProvider != StorageProviderChoice.Cosmos && names.SqlServerName.Length > 63)
        {
            throw new CommandException(
                $"The SQL Server name '{names.SqlServerName}' is {names.SqlServerName.Length} characters; Azure allows at most 63.");
        }

        if (names.ResolverFunctionAppName.Length > 60)
        {
            throw new CommandException(
                $"The Resolver Function App name '{names.ResolverFunctionAppName}' is {names.ResolverFunctionAppName.Length} characters; Azure allows at most 60.");
        }

        if (names.WebAppName.Length > 60)
        {
            throw new CommandException(
                $"The management WebApp name '{names.WebAppName}' is {names.WebAppName.Length} characters; Azure allows at most 60.");
        }
    }

    private static DoctorCheckResult CheckDerivedNames(string solutionId, string environment, StorageProviderChoice? storageProvider)
    {
        try
        {
            var names = NamingConventions.Build(solutionId, environment);
            ValidateCoreResourceLengths(names, storageProvider);
            ResourceNaming.ValidateDerivedNames(
                names,
                serviceBusNamespaceOverride: null,
                sqlServerOverride: null,
                new ResourceNaming.DerivedNameScope(
                    UsesCosmos: storageProvider != StorageProviderChoice.SqlServer,
                    ProvisionsSqlServer: storageProvider != StorageProviderChoice.Cosmos,
                    CreatesResolverContentShare: false));

            return new DoctorCheckResult(
                "Azure",
                "Resource naming",
                DoctorCheckStatus.Pass,
                $"Derived names valid (WebApp '{names.WebAppName}', Service Bus '{names.ServiceBusNamespace}', Storage '{names.FuncStorageAccountName}').");
        }
        catch (CommandException ex)
        {
            return new DoctorCheckResult(
                "Azure",
                "Resource naming",
                DoctorCheckStatus.Fail,
                ex.Message,
                "Choose a shorter --solution-id or --environment (the Functions storage account st{solution}{env}func must be <= 24 characters).");
        }
    }

    private async Task<DoctorCheckResult?> CheckSoftDeletedKeyVaultAsync(string solutionId, string environment, CancellationToken cancellationToken)
    {
        DeploymentNames names;
        try
        {
            names = NamingConventions.Build(solutionId, environment);
        }
        catch (CommandException)
        {
            return null;
        }

        var vaultName = names.KeyVaultName;
        var result = await _az.TryRunAsync(
            ["keyvault", "list-deleted", "--query", $"[?name=='{vaultName}'].name", "--output", "json"],
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(result.StandardOutput);
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
            {
                return new DoctorCheckResult(
                    "Azure",
                    "Key Vault name collision",
                    DoctorCheckStatus.Warn,
                    $"A soft-deleted Key Vault named '{vaultName}' exists in this subscription (purge protection holds the name for 90 days).",
                    $"Recover it with 'az keyvault recover --name {vaultName}', or pass --key-vault none / --resource-name-postfix.");
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private async Task<ProcessResult?> TryRunToolAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            return await _processRunner.RunAsync(
                fileName,
                arguments,
                workingDirectory: null,
                echoStandardOutput: false,
                echoStandardError: false,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or CommandException or FileNotFoundException)
        {
            return null;
        }
    }
}
