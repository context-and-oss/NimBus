using System.Text.RegularExpressions;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;
using NimBus.ServiceBusEmulator.AspireHosting;

namespace NimBus.AspireHosting;

/// <summary>WebApp sign-in bootstrap mode passed to <c>nb setup --auth</c> during <c>aspire deploy</c>.</summary>
public enum NimBusAzureAuthMode
{
    /// <summary>
    /// Creates a single-tenant Microsoft Entra ID app registration bound to the WebApp's
    /// System-Assigned Managed Identity via Workload Identity Federation (<c>--auth entra-auto</c>, zero client secrets).
    /// </summary>
    EntraAuto,

    /// <summary>
    /// Configures SQL Server username/password sign-in via NimBus.Extensions.Identity (<c>--auth identity</c>).
    /// Requires SQL Server storage, <see cref="NimBusAzureDeploymentOptions.IdentityAdminEmail"/>, and
    /// <see cref="NimBusAzureDeploymentOptions.IdentityAdminPassword"/>.
    /// </summary>
    Identity,

    /// <summary>Leaves WebApp authentication unconfigured during setup (<c>--auth none</c>).</summary>
    None,
}

/// <summary>
/// Options controlling how <c>aspire deploy</c> deploys the NimBus platform via <c>nb setup</c> and
/// binds its Azure Service Bus namespace for user endpoints, configured via
/// <c>WithAzureDeployment(o => …)</c>.
/// </summary>
/// <remarks>
/// Every setting is optional. By default, <c>aspire deploy</c> derives the solution ID from the
/// platform catalog type, maps the Aspire environment name (<c>Production</c> to <c>prod</c>,
/// <c>Development</c> to <c>dev</c>, <c>Staging</c> to <c>staging</c>), reuses the Aspire Azure
/// deployment's resource group and region, provisions Azure SQL with a starter VNet
/// (<c>--storage-provider sqlserver --create-network</c>), creates the resource group if needed
/// (<c>--create-resource-group</c>), configures secretless Entra ID sign-in
/// (<c>--auth entra-auto</c>), and deploys the local platform catalog assembly.
/// </remarks>
public sealed partial class NimBusAzureDeploymentOptions
{
    /// <summary>Configuration key prefix for deployment overrides (for example <c>NimBus:Deployment:SolutionId</c>).</summary>
    internal const string ConfigurationPrefix = "NimBus:Deployment";

    /// <summary>Configuration key or environment variable pointing directly at an <c>nb</c> executable instead of <c>dotnet tool exec</c>.</summary>
    internal const string CliPathConfigurationKey = "NIMBUS_CLI_PATH";

    /// <summary>
    /// Solution identifier used in Azure resource names (<c>--solution-id</c>).
    /// Defaults to <c>NimBus:Deployment:SolutionId</c>, then the normalized root segment of the platform type.
    /// </summary>
    public string? SolutionId { get; set; }

    /// <summary>
    /// Environment name used in Azure resource names (<c>--environment</c>).
    /// Defaults to <c>NimBus:Deployment:Environment</c>, then the normalized Aspire environment name
    /// (<c>Production</c> → <c>prod</c>, <c>Development</c> → <c>dev</c>, <c>Staging</c> → <c>staging</c>).
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Target Azure resource group for the NimBus platform (<c>--resource-group</c>).
    /// When <c>null</c>, uses the resource group resolved by Aspire's Azure deployment context so the
    /// NimBus platform and user Container Apps share one resource group.
    /// </summary>
    public string? ResourceGroup { get; set; }

    /// <summary>
    /// Target Azure region for new NimBus platform resources (<c>--location</c>).
    /// When <c>null</c>, uses the region resolved by Aspire's Azure deployment context.
    /// </summary>
    public string? Location { get; set; }

    /// <summary>
    /// Optional legacy resource-name postfix (<c>--resource-name-postfix</c>), appended as
    /// <c>-&lt;postfix&gt;</c> to the Service Bus namespace, database server, Resolver, and WebApp.
    /// </summary>
    public string? ResourceNamePostfix { get; set; }

    /// <summary>
    /// Explicit Azure Service Bus namespace name (<c>--service-bus-namespace-name</c>).
    /// Defaults to <c>sb-{solutionId}-{environment}[-{postfix}]</c>.
    /// </summary>
    public string? ServiceBusNamespaceName { get; set; }

    /// <summary>
    /// Storage provider for the Azure NimBus platform (<c>--storage-provider</c>).
    /// When <c>null</c>, follows the stack's store provider (<see cref="NimBusStoreProvider.SqlServer"/> by default,
    /// or <see cref="NimBusStoreProvider.CosmosDb"/> if <c>WithCosmosStore</c> was called).
    /// </summary>
    public NimBusStoreProvider? StorageProvider { get; set; }

    /// <summary>
    /// Whether to pass <c>--create-network</c> to provision a starter VNet with delegated subnets,
    /// <c>Microsoft.Sql</c> service endpoints, and a NAT Gateway.
    /// Defaults to <c>true</c> for SQL Server and <c>false</c> for Cosmos DB.
    /// </summary>
    public bool? CreateNetwork { get; set; }

    /// <summary>
    /// Optional IPv4 CIDR block (<c>--vnet-address-prefix</c>) for <c>--create-network</c> (default <c>10.42.0.0/22</c>).
    /// </summary>
    public string? VnetAddressPrefix { get; set; }

    /// <summary>
    /// Whether to pass <c>--create-resource-group</c> so <c>nb setup</c> creates the resource group if missing.
    /// Defaults to <c>true</c>.
    /// </summary>
    public bool CreateResourceGroup { get; set; } = true;

    /// <summary>
    /// WebApp sign-in bootstrap mode (<c>--auth</c>). Defaults to <see cref="NimBusAzureAuthMode.EntraAuto"/>
    /// (secretless Entra ID with Managed Identity Federated Identity Credential).
    /// </summary>
    public NimBusAzureAuthMode Auth { get; set; } = NimBusAzureAuthMode.EntraAuto;

    /// <summary>
    /// Optional Entra user object IDs granted initial Site Owner access (<c>--admin-user-oid</c>, only with <see cref="NimBusAzureAuthMode.EntraAuto"/>).
    /// </summary>
    public IList<string> AdminUserObjectIds { get; } = [];

    /// <summary>
    /// Optional Entra group object IDs granted initial Site Owner access (<c>--admin-group-oid</c>, only with <see cref="NimBusAzureAuthMode.EntraAuto"/>).
    /// </summary>
    public IList<string> AdminGroupObjectIds { get; } = [];

    /// <summary>
    /// Initial administrator email for <see cref="NimBusAzureAuthMode.Identity"/> (<c>--identity-admin-email</c>).
    /// </summary>
    public string? IdentityAdminEmail { get; set; }

    /// <summary>
    /// Secret parameter providing the initial administrator password for <see cref="NimBusAzureAuthMode.Identity"/>.
    /// Passed exclusively via the <c>NIMBUS_IDENTITY_ADMIN_PASSWORD</c> environment variable, never as a command-line argument.
    /// </summary>
    public IResourceBuilder<ParameterResource>? IdentityAdminPassword { get; set; }

    /// <summary>
    /// Optional published NuGet platform catalog reference (<c>Id@Version</c>, passed as <c>--platform-package</c>).
    /// When <c>null</c>, <c>nb setup</c> deploys the local compiled catalog assembly (<c>--assembly</c>).
    /// </summary>
    public string? PlatformPackage { get; set; }

    /// <summary>Optional NuGet feed URL serving <see cref="PlatformPackage"/> (<c>--platform-feed</c>).</summary>
    public string? PlatformFeed { get; set; }

    /// <summary>Optional Resolver hosting plan (<c>--resolver-plan</c>: <c>FlexConsumption</c> or <c>ElasticPremium</c>).</summary>
    public string? ResolverPlan { get; set; }

    /// <summary>Optional management App Service Plan SKU (<c>--management-plan-sku</c>, for example <c>B1</c> or <c>S1</c>).</summary>
    public string? ManagementPlanSku { get; set; }

    /// <summary>Whether to pass <c>--from-source</c> to build NimBus Resolver and WebApp from a repository checkout.</summary>
    public bool FromSource { get; set; }

    /// <summary>Optional repository root for <c>--from-source</c> (<c>--repo-root</c>).</summary>
    public string? RepoRoot { get; set; }

    /// <summary>
    /// When <c>true</c>, skips executing <c>nb setup</c> during <c>aspire deploy</c> while keeping the
    /// existing Azure Service Bus binding and Container Apps RBAC assignments intact. Useful when a
    /// separate platform CI pipeline runs <c>nb setup</c>.
    /// </summary>
    public bool SkipPlatformDeploy { get; set; }

    /// <summary>
    /// Extra arguments appended verbatim to <c>nb setup</c> (for example private-networking, Key Vault,
    /// alert mail, or cost-visibility options).
    /// </summary>
    public IList<string> AdditionalArguments { get; } = [];

    internal NimBusAzureDeploymentOptions Clone()
    {
        var copy = new NimBusAzureDeploymentOptions
        {
            SolutionId = SolutionId,
            Environment = Environment,
            ResourceGroup = ResourceGroup,
            Location = Location,
            ResourceNamePostfix = ResourceNamePostfix,
            ServiceBusNamespaceName = ServiceBusNamespaceName,
            StorageProvider = StorageProvider,
            CreateNetwork = CreateNetwork,
            VnetAddressPrefix = VnetAddressPrefix,
            CreateResourceGroup = CreateResourceGroup,
            Auth = Auth,
            IdentityAdminEmail = IdentityAdminEmail,
            IdentityAdminPassword = IdentityAdminPassword,
            PlatformPackage = PlatformPackage,
            PlatformFeed = PlatformFeed,
            ResolverPlan = ResolverPlan,
            ManagementPlanSku = ManagementPlanSku,
            FromSource = FromSource,
            RepoRoot = RepoRoot,
            SkipPlatformDeploy = SkipPlatformDeploy,
        };
        foreach (var oid in AdminUserObjectIds) copy.AdminUserObjectIds.Add(oid);
        foreach (var oid in AdminGroupObjectIds) copy.AdminGroupObjectIds.Add(oid);
        foreach (var arg in AdditionalArguments) copy.AdditionalArguments.Add(arg);
        return copy;
    }

    internal void Validate(IConfiguration configuration, NimBusStoreProvider stackStoreProvider, string stackName)
    {
        _ = NormalizePostfix(ResolvePostfix(configuration));

        var effectiveStorage = ResolveEffectiveStorageProvider(configuration, stackStoreProvider);
        var effectiveCreateNetwork = ResolveEffectiveCreateNetwork(effectiveStorage);

        if (CreateNetwork == true && effectiveStorage == NimBusStoreProvider.CosmosDb)
        {
            throw new InvalidOperationException(
                $"CreateNetwork on '{stackName}' applies only to SQL Server storage, but the Azure deployment storage provider is Cosmos DB.");
        }

        if (!string.IsNullOrWhiteSpace(VnetAddressPrefix) && !effectiveCreateNetwork)
        {
            throw new InvalidOperationException(
                $"VnetAddressPrefix on '{stackName}' requires CreateNetwork to be enabled with SQL Server storage.");
        }

        if (Auth == NimBusAzureAuthMode.Identity)
        {
            if (effectiveStorage != NimBusStoreProvider.SqlServer)
            {
                throw new InvalidOperationException(
                    $"Auth = Identity on '{stackName}' requires SQL Server storage.");
            }

            if (string.IsNullOrWhiteSpace(IdentityAdminEmail))
            {
                throw new InvalidOperationException(
                    $"Auth = Identity on '{stackName}' requires IdentityAdminEmail.");
            }

            if (IdentityAdminPassword is null)
            {
                throw new InvalidOperationException(
                    $"Auth = Identity on '{stackName}' requires IdentityAdminPassword (an Aspire secret parameter).");
            }
        }
        else if (!string.IsNullOrWhiteSpace(IdentityAdminEmail) || IdentityAdminPassword is not null)
        {
            throw new InvalidOperationException(
                $"IdentityAdminEmail and IdentityAdminPassword on '{stackName}' apply only when Auth is NimBusAzureAuthMode.Identity.");
        }

        if ((AdminUserObjectIds.Count > 0 || AdminGroupObjectIds.Count > 0) && Auth != NimBusAzureAuthMode.EntraAuto)
        {
            throw new InvalidOperationException(
                $"AdminUserObjectIds and AdminGroupObjectIds on '{stackName}' apply only when Auth is NimBusAzureAuthMode.EntraAuto.");
        }

        var effectivePackage = ResolvePlatformPackage(configuration);
        if (!string.IsNullOrWhiteSpace(ResolvePlatformFeed(configuration)) && string.IsNullOrWhiteSpace(effectivePackage))
        {
            throw new InvalidOperationException(
                $"PlatformFeed on '{stackName}' requires PlatformPackage.");
        }
    }

    internal string ResolveEffectiveSolutionId(IConfiguration configuration, string platformType, string fallbackName)
    {
        var configured = FirstNonWhiteSpace(SolutionId, configuration[$"{ConfigurationPrefix}:SolutionId"]);
        if (configured is not null)
        {
            var normalized = NormalizePart(configured);
            if (normalized.Length == 0)
            {
                throw new InvalidOperationException(
                    $"SolutionId '{configured}' must contain at least one ASCII letter or digit.");
            }

            return normalized;
        }

        return DeriveSolutionId(platformType, fallbackName);
    }

    internal string ResolveEffectiveEnvironment(IConfiguration configuration, string? hostEnvironmentName)
    {
        var configured = FirstNonWhiteSpace(Environment, configuration[$"{ConfigurationPrefix}:Environment"]);
        if (configured is not null)
        {
            var normalized = NormalizePart(configured);
            if (normalized.Length == 0)
            {
                throw new InvalidOperationException(
                    $"Environment '{configured}' must contain at least one ASCII letter or digit.");
            }

            return normalized;
        }

        return NormalizeEnvironmentName(hostEnvironmentName);
    }

    internal string? ResolveExplicitResourceGroup(IConfiguration configuration) =>
        FirstNonWhiteSpace(ResourceGroup, configuration[$"{ConfigurationPrefix}:ResourceGroup"]);

    internal string? ResolveExplicitLocation(IConfiguration configuration) =>
        FirstNonWhiteSpace(Location, configuration[$"{ConfigurationPrefix}:Location"]);

    internal string? ResolvePostfix(IConfiguration configuration) =>
        FirstNonWhiteSpace(ResourceNamePostfix, configuration[$"{ConfigurationPrefix}:ResourceNamePostfix"]);

    internal string? ResolvePlatformPackage(IConfiguration configuration) =>
        FirstNonWhiteSpace(PlatformPackage, configuration[$"{ConfigurationPrefix}:PlatformPackage"]);

    internal string? ResolvePlatformFeed(IConfiguration configuration) =>
        FirstNonWhiteSpace(PlatformFeed, configuration[$"{ConfigurationPrefix}:PlatformFeed"]);

    internal NimBusStoreProvider ResolveEffectiveStorageProvider(IConfiguration configuration, NimBusStoreProvider stackStoreProvider)
    {
        if (StorageProvider is { } explicitProvider)
            return explicitProvider;

        var configured = configuration[$"{ConfigurationPrefix}:StorageProvider"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim().ToLowerInvariant() switch
            {
                "sqlserver" or "sql" => NimBusStoreProvider.SqlServer,
                "cosmos" or "cosmosdb" => NimBusStoreProvider.CosmosDb,
                _ => throw new InvalidOperationException(
                    $"Unknown {ConfigurationPrefix}:StorageProvider value '{configured}'. Expected 'sqlserver' or 'cosmos'."),
            };
        }

        return stackStoreProvider;
    }

    internal bool ResolveEffectiveCreateNetwork(NimBusStoreProvider effectiveStorageProvider) =>
        CreateNetwork ?? (effectiveStorageProvider == NimBusStoreProvider.SqlServer);

    internal bool HasExplicitServiceBusNamespace(IConfiguration configuration) =>
        FirstNonWhiteSpace(ServiceBusNamespaceName, configuration[$"{ConfigurationPrefix}:ServiceBusNamespaceName"]) is not null;

    internal string ResolveEffectiveServiceBusNamespace(
        IConfiguration configuration,
        string platformType,
        string fallbackName,
        string? hostEnvironmentName)
    {
        var explicitNamespace = FirstNonWhiteSpace(
            ServiceBusNamespaceName,
            configuration[$"{ConfigurationPrefix}:ServiceBusNamespaceName"]);
        if (explicitNamespace is not null)
            return explicitNamespace;

        var solutionId = ResolveEffectiveSolutionId(configuration, platformType, fallbackName);
        var env = ResolveEffectiveEnvironment(configuration, hostEnvironmentName);
        var postfix = NormalizePostfix(ResolvePostfix(configuration));
        return BuildServiceBusNamespace(solutionId, env, postfix);
    }

    internal NimBusSetupInvocation BuildSetupInvocation(
        NimBusResource resource,
        IConfiguration configuration,
        string? hostEnvironmentName,
        string resourceGroup,
        string? location,
        string? resolvedIdentityPassword)
    {
        var solutionId = ResolveEffectiveSolutionId(configuration, resource.PlatformType, resource.Name);
        var env = ResolveEffectiveEnvironment(configuration, hostEnvironmentName);
        var postfix = NormalizePostfix(ResolvePostfix(configuration));
        var effectiveStorage = ResolveEffectiveStorageProvider(configuration, resource.StoreProvider);
        var effectiveCreateNetwork = ResolveEffectiveCreateNetwork(effectiveStorage);
        var explicitNamespace = FirstNonWhiteSpace(
            ServiceBusNamespaceName,
            configuration[$"{ConfigurationPrefix}:ServiceBusNamespaceName"]);
        var serviceBusNamespace = explicitNamespace ?? BuildServiceBusNamespace(solutionId, env, postfix);

        var setupArgs = new List<string>
        {
            "setup",
            "--solution-id", solutionId,
            "--environment", env,
            "--resource-group", resourceGroup,
            "--yes",
        };

        if (!string.IsNullOrWhiteSpace(location))
        {
            setupArgs.Add("--location");
            setupArgs.Add(location.Trim());
        }

        if (CreateResourceGroup)
        {
            setupArgs.Add("--create-resource-group");
        }

        setupArgs.Add("--storage-provider");
        setupArgs.Add(effectiveStorage == NimBusStoreProvider.SqlServer ? "sqlserver" : "cosmos");

        if (effectiveStorage == NimBusStoreProvider.SqlServer && effectiveCreateNetwork)
        {
            setupArgs.Add("--create-network");
            if (!string.IsNullOrWhiteSpace(VnetAddressPrefix))
            {
                setupArgs.Add("--vnet-address-prefix");
                setupArgs.Add(VnetAddressPrefix.Trim());
            }
        }

        setupArgs.Add("--auth");
        setupArgs.Add(Auth switch
        {
            NimBusAzureAuthMode.EntraAuto => "entra-auto",
            NimBusAzureAuthMode.Identity => "identity",
            NimBusAzureAuthMode.None => "none",
            _ => throw new InvalidOperationException($"Unsupported auth mode '{Auth}'."),
        });

        var environmentVariables = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Auth == NimBusAzureAuthMode.EntraAuto)
        {
            foreach (var oid in AdminUserObjectIds.Where(v => !string.IsNullOrWhiteSpace(v)))
            {
                setupArgs.Add("--admin-user-oid");
                setupArgs.Add(oid.Trim());
            }

            foreach (var oid in AdminGroupObjectIds.Where(v => !string.IsNullOrWhiteSpace(v)))
            {
                setupArgs.Add("--admin-group-oid");
                setupArgs.Add(oid.Trim());
            }
        }
        else if (Auth == NimBusAzureAuthMode.Identity)
        {
            if (string.IsNullOrWhiteSpace(IdentityAdminEmail))
                throw new InvalidOperationException($"Auth = Identity on '{resource.Name}' requires IdentityAdminEmail.");
            if (string.IsNullOrWhiteSpace(resolvedIdentityPassword))
                throw new InvalidOperationException($"Auth = Identity on '{resource.Name}' resolved an empty IdentityAdminPassword.");

            setupArgs.Add("--identity-admin-email");
            setupArgs.Add(IdentityAdminEmail.Trim());
            environmentVariables["NIMBUS_IDENTITY_ADMIN_PASSWORD"] = resolvedIdentityPassword;
        }

        if (postfix is not null)
        {
            setupArgs.Add("--resource-name-postfix");
            setupArgs.Add(postfix);
        }

        if (explicitNamespace is not null)
        {
            setupArgs.Add("--service-bus-namespace-name");
            setupArgs.Add(explicitNamespace);
        }

        if (!string.IsNullOrWhiteSpace(ResolverPlan))
        {
            setupArgs.Add("--resolver-plan");
            setupArgs.Add(ResolverPlan.Trim());
        }

        if (!string.IsNullOrWhiteSpace(ManagementPlanSku))
        {
            setupArgs.Add("--management-plan-sku");
            setupArgs.Add(ManagementPlanSku.Trim());
        }

        if (FromSource)
        {
            setupArgs.Add("--from-source");
        }

        if (!string.IsNullOrWhiteSpace(RepoRoot))
        {
            setupArgs.Add("--repo-root");
            setupArgs.Add(RepoRoot.Trim());
        }

        var platformPackage = ResolvePlatformPackage(configuration);
        if (platformPackage is not null)
        {
            setupArgs.Add("--platform-package");
            setupArgs.Add(platformPackage);

            var platformFeed = ResolvePlatformFeed(configuration);
            if (platformFeed is not null)
            {
                setupArgs.Add("--platform-feed");
                setupArgs.Add(platformFeed);
            }

            setupArgs.Add("--platform");
            setupArgs.Add(resource.PlatformType);
        }
        else
        {
            setupArgs.Add("--assembly");
            setupArgs.Add(resource.PlatformAssemblyPath);
            setupArgs.Add("--platform");
            setupArgs.Add(resource.PlatformType);
        }

        foreach (var extra in AdditionalArguments.Where(a => !string.IsNullOrWhiteSpace(a)))
        {
            setupArgs.Add(extra);
        }

        var cliPath = FirstNonWhiteSpace(configuration[CliPathConfigurationKey], System.Environment.GetEnvironmentVariable(CliPathConfigurationKey));
        string fileName;
        List<string> fullArguments;
        if (cliPath is not null)
        {
            fileName = cliPath;
            fullArguments = setupArgs;
        }
        else
        {
            var resolvedVersion = NimBusTools.ResolveVersion(
                resource.Version,
                configuration[NimBusTools.VersionOverrideKey],
                HostingPackageVersion());
            var package = resolvedVersion is null
                ? NimBusHostingExtensions.CommandLineToolPackageId
                : $"{NimBusHostingExtensions.CommandLineToolPackageId}@{resolvedVersion}";
            fileName = "dotnet";
            fullArguments = ["tool", "exec", package, "--", .. setupArgs];
        }

        return new NimBusSetupInvocation(
            FileName: fileName,
            Arguments: fullArguments,
            EnvironmentVariables: environmentVariables,
            WorkingDirectory: resource.Builder.AppHostDirectory,
            SolutionId: solutionId,
            Environment: env,
            ResourceGroup: resourceGroup,
            Location: string.IsNullOrWhiteSpace(location) ? null : location.Trim(),
            ServiceBusNamespace: serviceBusNamespace,
            WebAppUrl: BuildWebAppUrl(solutionId, env, postfix),
            ResolverName: BuildResolverName(solutionId, env, postfix));
    }

    internal static string DeriveSolutionId(string platformType, string fallbackName)
    {
        var candidate = platformType.Trim();
        var dot = candidate.IndexOf('.', StringComparison.Ordinal);
        if (dot > 0)
        {
            candidate = candidate[..dot];
        }
        else
        {
            var plus = candidate.LastIndexOf('+');
            if (plus >= 0 && plus + 1 < candidate.Length)
                candidate = candidate[(plus + 1)..];

            if (candidate.EndsWith("PlatformConfiguration", StringComparison.OrdinalIgnoreCase) && candidate.Length > "PlatformConfiguration".Length)
                candidate = candidate[..^"PlatformConfiguration".Length];
            else if (candidate.EndsWith("Platform", StringComparison.OrdinalIgnoreCase) && candidate.Length > "Platform".Length)
                candidate = candidate[..^"Platform".Length];
        }

        var normalized = NormalizePart(candidate);
        if (normalized.Length > 0)
            return normalized;

        var fallback = NormalizePart(fallbackName);
        return fallback.Length > 0 ? fallback : "nimbus";
    }

    internal static string NormalizeEnvironmentName(string? environmentName)
    {
        if (string.IsNullOrWhiteSpace(environmentName))
            return "prod";

        var trimmed = environmentName.Trim();
        if (string.Equals(trimmed, "Production", StringComparison.OrdinalIgnoreCase))
            return "prod";
        if (string.Equals(trimmed, "Development", StringComparison.OrdinalIgnoreCase))
            return "dev";
        if (string.Equals(trimmed, "Staging", StringComparison.OrdinalIgnoreCase))
            return "staging";

        var normalized = NormalizePart(trimmed);
        return normalized.Length > 0 ? normalized : "prod";
    }

    internal static string NormalizePart(string value) =>
        new(value.Trim().ToLowerInvariant().Where(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9')).ToArray());

    internal static string? NormalizePostfix(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        var normalized = (trimmed.StartsWith('-') ? trimmed[1..] : trimmed).ToLowerInvariant();
        if (!PostfixPattern().IsMatch(normalized))
        {
            throw new InvalidOperationException(
                $"Invalid ResourceNamePostfix '{value}'. Use ASCII letters and digits only; NimBus adds the '-' separator itself.");
        }

        return normalized;
    }

    internal static string BuildServiceBusNamespace(string solutionId, string environment, string? postfix) =>
        postfix is null
            ? $"sb-{solutionId}-{environment}"
            : $"sb-{solutionId}-{environment}-{postfix}";

    internal static string BuildWebAppUrl(string solutionId, string environment, string? postfix)
    {
        var suffix = postfix is null ? string.Empty : $"-{postfix}";
        return $"https://webapp-{solutionId}-{environment}-management{suffix}.azurewebsites.net";
    }

    internal static string BuildResolverName(string solutionId, string environment, string? postfix)
    {
        var suffix = postfix is null ? string.Empty : $"-{postfix}";
        return $"func-{solutionId}-{environment}-resolver{suffix}";
    }

    private static string? FirstNonWhiteSpace(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static string? HostingPackageVersion() =>
        typeof(NimBusAzureDeploymentOptions).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), inherit: false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;

    [GeneratedRegex("^[a-z0-9]+$")]
    private static partial Regex PostfixPattern();
}

internal sealed record NimBusSetupInvocation(
    string FileName,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    string WorkingDirectory,
    string SolutionId,
    string Environment,
    string ResourceGroup,
    string? Location,
    string ServiceBusNamespace,
    string WebAppUrl,
    string ResolverName);
