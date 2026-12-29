using System.Globalization;
using System.Text;
using Spectre.Console;

namespace NimBus.CommandLine;

internal interface ISetupPrompter
{
    bool Confirm(string prompt, bool defaultValue = true);

    string AskText(string prompt, string? defaultValue = null, Func<string, string?>? validate = null);

    string AskSecret(string prompt, Func<string, string?>? validate = null);

    T Choose<T>(string prompt, IReadOnlyList<(T Value, string Label)> choices)
        where T : notnull;
}

internal sealed class SpectreSetupPrompter : ISetupPrompter
{
    public bool Confirm(string prompt, bool defaultValue = true) =>
        AnsiConsole.Confirm(prompt, defaultValue);

    public string AskText(string prompt, string? defaultValue = null, Func<string, string?>? validate = null)
    {
        var textPrompt = new TextPrompt<string>(prompt);
        if (defaultValue is not null)
        {
            textPrompt.DefaultValue(defaultValue);
        }

        if (validate is not null)
        {
            textPrompt.Validate(input =>
            {
                var error = validate(input);
                return error is null ? ValidationResult.Success() : ValidationResult.Error($"[red]{Markup.Escape(error)}[/]");
            });
        }

        return AnsiConsole.Prompt(textPrompt).Trim();
    }

    public string AskSecret(string prompt, Func<string, string?>? validate = null)
    {
        var textPrompt = new TextPrompt<string>(prompt).Secret();
        if (validate is not null)
        {
            textPrompt.Validate(input =>
            {
                var error = validate(input);
                return error is null ? ValidationResult.Success() : ValidationResult.Error($"[red]{Markup.Escape(error)}[/]");
            });
        }

        return AnsiConsole.Prompt(textPrompt);
    }

    public T Choose<T>(string prompt, IReadOnlyList<(T Value, string Label)> choices)
        where T : notnull
    {
        var lookup = choices.ToDictionary(c => c.Label, c => c.Value, StringComparer.Ordinal);
        var selectedLabel = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title(prompt)
                .AddChoices(choices.Select(c => c.Label)));
        return lookup[selectedLabel];
    }
}

internal sealed record SetupWizardDefaults(
    string? SolutionId = null,
    string? Environment = null,
    string? ResourceGroupName = null,
    string? Location = null,
    bool CreateResourceGroup = false,
    StorageProviderChoice? StorageProvider = null,
    SqlProvisioningMode? SqlMode = null,
    bool CreateNetwork = false,
    string? VnetAddressPrefix = null,
    string? ResolverSubnetId = null,
    string? WebAppSubnetId = null,
    SetupAuthMode? AuthMode = null,
    string? IdentityAdminEmail = null,
    string? IdentityAdminPassword = null,
    string? SqlConnectionString = null,
    string? PlatformPackage = null,
    string? PlatformFeed = null,
    bool AssumeYes = false,
    string? ResourceNamePostfix = null,
    ResolverPlanChoice? ResolverPlan = null,
    string? ServiceBusNamespaceName = null,
    IReadOnlyList<string>? AdminUserObjectIds = null,
    IReadOnlyList<string>? AdminGroupObjectIds = null,
    IReadOnlyList<string>? ExtraArguments = null,
    string? SqlSku = null);

internal sealed record SetupWizardPlan(
    string SolutionId,
    string Environment,
    string ResourceGroupName,
    string? Location,
    bool CreateResourceGroup,
    StorageProviderChoice StorageProvider,
    SqlProvisioningMode SqlMode,
    bool CreateNetwork,
    string? VnetAddressPrefix,
    string? ResolverSubnetId,
    string? WebAppSubnetId,
    SetupAuthMode AuthMode,
    string? IdentityAdminEmail,
    string? IdentityAdminPassword,
    string? SqlConnectionString,
    string? PlatformPackage,
    string? PlatformFeed,
    string ReproducibleCommand,
    bool Confirmed,
    string? ResourceNamePostfix = null,
    ResolverPlanChoice? ResolverPlan = null,
    string? ServiceBusNamespaceName = null,
    IReadOnlyList<string>? AdminUserObjectIds = null,
    IReadOnlyList<string>? AdminGroupObjectIds = null,
    IReadOnlyList<string>? ExtraArguments = null,
    string? SqlSku = null);

/// <summary>
/// Interactive setup wizard for <c>nb setup</c>. Prompts only for missing choices, validates
/// derived Azure resource names early, prints a deployment and cost summary plus the exact
/// reproducible non-interactive command, and asks for confirmation before touching Azure.
/// </summary>
internal sealed class SetupWizard
{
    private const string SqlNetworkStarter = "starter";
    private const string SqlNetworkExisting = "existing";
    private const string SqlNetworkExternal = "external";

    private const string CatalogDemo = "demo";
    private const string CatalogPackage = "package";

    private readonly IAzureCliRunner _az;
    private readonly ISetupPrompter _prompter;

    public SetupWizard(IAzureCliRunner az, ISetupPrompter? prompter = null)
    {
        _az = az ?? throw new ArgumentNullException(nameof(az));
        _prompter = prompter ?? new SpectreSetupPrompter();
    }

    public async Task<SetupWizardPlan> RunAsync(SetupWizardDefaults defaults, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        if (defaults.SqlSku is not null
            && (defaults.StorageProvider == StorageProviderChoice.Cosmos || defaults.SqlMode == SqlProvisioningMode.External))
        {
            throw new CommandException($"{SqlDatabaseSize.Option} applies only with --storage-provider sqlserver --sql-mode provision.");
        }

        var sqlSku = SqlDatabaseSize.ParseOption(defaults.SqlSku);
        await _az.EnsureLoggedInAsync(cancellationToken).ConfigureAwait(false);

        var (_, account) = await AzureBootstrapService.TryReadAccountInfoAsync(_az, cancellationToken).ConfigureAwait(false);
        if (account is not null && !defaults.AssumeYes)
        {
            CliOutput.WriteLine($"Active Azure subscription: {account.SubscriptionName} ({account.SubscriptionId})");
            CliOutput.WriteLine($"Active Entra tenant:       {account.TenantId}");
            if (!_prompter.Confirm("Deploy NimBus into this subscription?", defaultValue: true))
            {
                return BuildCancelledPlan(defaults);
            }
        }

        var solutionId = !string.IsNullOrWhiteSpace(defaults.SolutionId)
            ? defaults.SolutionId.Trim()
            : _prompter.AskText("Solution ID (used in Azure resource names):", "nimbus", ValidateNamePart);

        var environment = !string.IsNullOrWhiteSpace(defaults.Environment)
            ? defaults.Environment.Trim()
            : _prompter.AskText(
                "Environment name (e.g. dev, test, prod):",
                "dev",
                value => ValidateDerivedNameCombination(solutionId, value, defaults.ResourceNamePostfix));

        var defaultRg = $"rg-{NamingConventions.NormalizePart(solutionId)}-{NamingConventions.NormalizePart(environment)}";
        var resourceGroupName = !string.IsNullOrWhiteSpace(defaults.ResourceGroupName)
            ? defaults.ResourceGroupName.Trim()
            : _prompter.AskText("Azure resource group name:", defaultRg, v => string.IsNullOrWhiteSpace(v) ? "Resource group name is required." : null);

        var existingRgLocation = await TryGetResourceGroupLocationAsync(resourceGroupName, cancellationToken).ConfigureAwait(false);
        var createResourceGroup = defaults.CreateResourceGroup;
        var location = defaults.Location;

        if (existingRgLocation is not null)
        {
            CliOutput.WriteLine($"Using existing resource group '{resourceGroupName}' in '{existingRgLocation}'.");
        }
        else
        {
            createResourceGroup = true;
            if (string.IsNullOrWhiteSpace(location))
            {
                location = _prompter.AskText(
                    $"Resource group '{resourceGroupName}' does not exist. Azure region to create it in:",
                    "westeurope",
                    v => string.IsNullOrWhiteSpace(v) ? "Azure region is required when creating a resource group." : null);
            }
        }

        var storageProvider = defaults.StorageProvider
            ?? (sqlSku is not null
                ? StorageProviderChoice.SqlServer
                : _prompter.Choose(
                    "Select message store:",
                    [
                        (StorageProviderChoice.SqlServer, "Azure SQL Server (recommended — ~$15/mo S0, supports built-in Identity or Entra)"),
                        (StorageProviderChoice.Cosmos, "Azure Cosmos DB (~$300+/mo provisioned floor, Entra sign-in only)"),
                    ]));

        var sqlMode = defaults.SqlMode ?? SqlProvisioningMode.Provision;
        var createNetwork = defaults.CreateNetwork;
        var vnetPrefix = defaults.VnetAddressPrefix;
        var resolverSubnetId = defaults.ResolverSubnetId;
        var webAppSubnetId = defaults.WebAppSubnetId;
        var sqlConnectionString = defaults.SqlConnectionString;

        if (storageProvider == StorageProviderChoice.SqlServer)
        {
            if (defaults.SqlMode is null && !createNetwork && string.IsNullOrWhiteSpace(resolverSubnetId) && string.IsNullOrWhiteSpace(webAppSubnetId))
            {
                var sqlNetworkChoices = new List<(string Value, string Label)>
                {
                    (SqlNetworkStarter, "Provision starter VNet + delegated subnets + NAT Gateway (recommended quick start, ~$35/mo NAT)"),
                    (SqlNetworkExisting, "Use existing delegated subnets in your VNet"),
                };
                if (sqlSku is null)
                {
                    sqlNetworkChoices.Add((SqlNetworkExternal, "Connect to an external SQL Server (provide connection string)"));
                }

                var sqlNetworkChoice = _prompter.Choose(
                    "How should Azure SQL Server be networked?",
                    sqlNetworkChoices);

                switch (sqlNetworkChoice)
                {
                    case SqlNetworkStarter:
                        sqlMode = SqlProvisioningMode.Provision;
                        createNetwork = true;
                        break;
                    case SqlNetworkExisting:
                        sqlMode = SqlProvisioningMode.Provision;
                        resolverSubnetId = _prompter.AskText(
                            "Resolver delegated subnet resource ID (Microsoft.App/environments + Microsoft.Sql):",
                            validate: v => string.IsNullOrWhiteSpace(v) ? "Resolver subnet ID is required." : null);
                        webAppSubnetId = _prompter.AskText(
                            "WebApp delegated subnet resource ID (Microsoft.Web/serverFarms + Microsoft.Sql):",
                            validate: v => string.IsNullOrWhiteSpace(v) ? "WebApp subnet ID is required." : null);
                        break;
                    case SqlNetworkExternal:
                        sqlMode = SqlProvisioningMode.External;
                        break;
                }
            }

            if (sqlMode == SqlProvisioningMode.External && string.IsNullOrWhiteSpace(sqlConnectionString))
            {
                sqlConnectionString = _prompter.AskSecret(
                    "External SQL Server connection string:",
                    v => string.IsNullOrWhiteSpace(v) ? "Connection string is required for external SQL mode." : null);
            }
        }

        var authMode = defaults.AuthMode ?? ChooseAuthMode(storageProvider);
        var identityAdminEmail = defaults.IdentityAdminEmail;
        var identityAdminPassword = defaults.IdentityAdminPassword;

        if (authMode == SetupAuthMode.Identity)
        {
            if (storageProvider != StorageProviderChoice.SqlServer)
            {
                throw new CommandException("--auth identity requires --storage-provider sqlserver.");
            }

            if (string.IsNullOrWhiteSpace(identityAdminEmail))
            {
                identityAdminEmail = _prompter.AskText(
                    "Initial WebApp admin email:",
                    validate: v => string.IsNullOrWhiteSpace(v) || !v.Contains('@', StringComparison.Ordinal)
                        ? "Enter a valid email address."
                        : null);
            }

            if (string.IsNullOrWhiteSpace(identityAdminPassword))
            {
                identityAdminPassword = _prompter.AskSecret(
                    "Initial WebApp admin password (>= 12 chars, upper + lower + digit):",
                    ValidateIdentityPassword);
            }
        }

        var platformPackage = defaults.PlatformPackage;
        var platformFeed = defaults.PlatformFeed;
        if (string.IsNullOrWhiteSpace(platformPackage))
        {
            var catalogChoice = _prompter.Choose(
                "Event catalog to deploy:",
                [
                    (CatalogDemo, "Built-in demo catalog (try NimBus immediately)"),
                    (CatalogPackage, "Custom contracts NuGet package (--platform-package <Id>@<Version>)"),
                ]);

            if (catalogChoice == CatalogPackage)
            {
                platformPackage = _prompter.AskText(
                    "Platform contracts package (Id@Version, e.g. Acme.Contracts@1.0.0):",
                    validate: v => string.IsNullOrWhiteSpace(v) || !v.Contains('@', StringComparison.Ordinal)
                        ? "Expected format <PackageId>@<Version>."
                        : null);
                var feedInput = _prompter.AskText("NuGet feed URL (leave blank for nuget.org):", string.Empty);
                platformFeed = string.IsNullOrWhiteSpace(feedInput) ? null : feedInput;
            }
        }

        var plan = new SetupWizardPlan(
            solutionId,
            environment,
            resourceGroupName,
            location,
            createResourceGroup,
            storageProvider,
            sqlMode,
            createNetwork,
            vnetPrefix,
            resolverSubnetId,
            webAppSubnetId,
            authMode,
            identityAdminEmail,
            identityAdminPassword,
            sqlConnectionString,
            platformPackage,
            platformFeed,
            ReproducibleCommand: string.Empty,
            Confirmed: false,
            ResourceNamePostfix: defaults.ResourceNamePostfix,
            ResolverPlan: defaults.ResolverPlan,
            ServiceBusNamespaceName: defaults.ServiceBusNamespaceName,
            AdminUserObjectIds: defaults.AdminUserObjectIds,
            AdminGroupObjectIds: defaults.AdminGroupObjectIds,
            ExtraArguments: defaults.ExtraArguments,
            SqlSku: sqlSku);

        var command = FormatReproducibleCommand(plan);
        plan = plan with { ReproducibleCommand = command };

        RenderPlanSummary(plan);
        var confirmed = defaults.AssumeYes || _prompter.Confirm("Proceed with Azure deployment?", defaultValue: true);
        return plan with { Confirmed = confirmed };
    }

    internal static string FormatReproducibleCommand(SetupWizardPlan plan)
    {
        var sb = new StringBuilder();
        var envVars = new List<string>();
        if (plan.StorageProvider == StorageProviderChoice.SqlServer && plan.SqlMode == SqlProvisioningMode.External)
        {
            envVars.Add($"{DeploymentSecrets.SqlConnectionStringEnvironmentVariable}='<sql-connection-string>'");
        }

        if (plan.AuthMode == SetupAuthMode.Identity)
        {
            envVars.Add($"{DeploymentSecrets.IdentityAdminPasswordEnvironmentVariable}='<admin-password>'");
        }

        if (envVars.Count > 0)
        {
            sb.Append(string.Join(' ', envVars)).Append(' ');
        }

        sb.Append("nb setup");
        sb.Append(CultureInfo.InvariantCulture, $" --solution-id {plan.SolutionId}");
        sb.Append(CultureInfo.InvariantCulture, $" --environment {plan.Environment}");
        sb.Append(CultureInfo.InvariantCulture, $" --resource-group {plan.ResourceGroupName}");

        if (plan.CreateResourceGroup)
        {
            sb.Append(" --create-resource-group");
        }

        if (!string.IsNullOrWhiteSpace(plan.Location))
        {
            sb.Append(CultureInfo.InvariantCulture, $" --location {plan.Location}");
        }

        if (!string.IsNullOrWhiteSpace(plan.ResourceNamePostfix))
        {
            sb.Append(CultureInfo.InvariantCulture, $" --resource-name-postfix {plan.ResourceNamePostfix}");
        }

        if (plan.ResolverPlan is { } explicitPlan)
        {
            sb.Append(CultureInfo.InvariantCulture, $" --resolver-plan {explicitPlan}");
        }

        sb.Append(CultureInfo.InvariantCulture, $" --storage-provider {(plan.StorageProvider == StorageProviderChoice.SqlServer ? "sqlserver" : "cosmos")}");

        if (plan.StorageProvider == StorageProviderChoice.SqlServer)
        {
            if (plan.SqlMode == SqlProvisioningMode.External)
            {
                sb.Append(" --sql-mode external");
            }
            else if (plan.CreateNetwork)
            {
                sb.Append(" --create-network");
                if (!string.IsNullOrWhiteSpace(plan.VnetAddressPrefix))
                {
                    sb.Append(CultureInfo.InvariantCulture, $" --vnet-address-prefix {plan.VnetAddressPrefix}");
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(plan.ResolverSubnetId))
                {
                    sb.Append(CultureInfo.InvariantCulture, $" --resolver-subnet-id {plan.ResolverSubnetId}");
                }

                if (!string.IsNullOrWhiteSpace(plan.WebAppSubnetId))
                {
                    sb.Append(CultureInfo.InvariantCulture, $" --webapp-subnet-id {plan.WebAppSubnetId}");
                }
            }

            if (plan.SqlMode != SqlProvisioningMode.External && !string.IsNullOrWhiteSpace(plan.SqlSku))
            {
                sb.Append(CultureInfo.InvariantCulture, $" --sql-sku {plan.SqlSku}");
            }
        }

        if (plan.AuthMode == SetupAuthMode.EntraAuto)
        {
            sb.Append(" --auth entra-auto");
            if (plan.AdminUserObjectIds is { Count: > 0 })
            {
                foreach (var oid in plan.AdminUserObjectIds)
                {
                    sb.Append(CultureInfo.InvariantCulture, $" --admin-user-oid {oid}");
                }
            }

            if (plan.AdminGroupObjectIds is { Count: > 0 })
            {
                foreach (var oid in plan.AdminGroupObjectIds)
                {
                    sb.Append(CultureInfo.InvariantCulture, $" --admin-group-oid {oid}");
                }
            }
        }
        else if (plan.AuthMode == SetupAuthMode.Identity && !string.IsNullOrWhiteSpace(plan.IdentityAdminEmail))
        {
            sb.Append(CultureInfo.InvariantCulture, $" --auth identity --identity-admin-email {plan.IdentityAdminEmail}");
        }

        if (!string.IsNullOrWhiteSpace(plan.PlatformPackage))
        {
            sb.Append(CultureInfo.InvariantCulture, $" --platform-package {plan.PlatformPackage}");
            if (!string.IsNullOrWhiteSpace(plan.PlatformFeed))
            {
                sb.Append(CultureInfo.InvariantCulture, $" --platform-feed {plan.PlatformFeed}");
            }
        }

        if (plan.ExtraArguments is { Count: > 0 })
        {
            foreach (var extra in plan.ExtraArguments)
            {
                sb.Append(' ').Append(extra);
            }
        }

        return sb.ToString();
    }

    internal static string? ValidateIdentityPassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 12)
        {
            return "Password must be at least 12 characters long.";
        }

        if (!password.Any(char.IsUpper) || !password.Any(char.IsLower) || !password.Any(char.IsDigit))
        {
            return "Password must include at least one uppercase letter, one lowercase letter, and one digit.";
        }

        return null;
    }

    private SetupAuthMode ChooseAuthMode(StorageProviderChoice storageProvider)
    {
        var choices = new List<(SetupAuthMode Value, string Label)>
        {
            (SetupAuthMode.EntraAuto, "Microsoft Entra ID — auto-create app registration, secretless Managed Identity OIDC (recommended)"),
        };

        if (storageProvider == StorageProviderChoice.SqlServer)
        {
            choices.Add((SetupAuthMode.Identity, "Username & password (NimBus.Extensions.Identity)"));
        }

        choices.Add((SetupAuthMode.None, "Skip for now (configure WebApp sign-in manually later)"));
        return _prompter.Choose("Select WebApp sign-in method:", choices);
    }

    private static string? ValidateNamePart(string value)
    {
        try
        {
            _ = NamingConventions.NormalizePart(value);
            return null;
        }
        catch (CommandException ex)
        {
            return ex.Message;
        }
    }

    private static string? ValidateDerivedNameCombination(string solutionId, string environment, string? resourceNamePostfix)
    {
        try
        {
            var names = NamingConventions.Build(solutionId, environment, serviceBusNamespaceName: null, resourceNamePostfix);
            DoctorService.ValidateCoreResourceLengths(names, storageProvider: null);
            ResourceNaming.ValidateDerivedNames(
                names,
                serviceBusNamespaceOverride: null,
                sqlServerOverride: null,
                new ResourceNaming.DerivedNameScope(UsesCosmos: true, ProvisionsSqlServer: true, CreatesResolverContentShare: false));
            return null;
        }
        catch (CommandException ex)
        {
            return ex.Message;
        }
    }

    private async Task<string?> TryGetResourceGroupLocationAsync(string resourceGroupName, CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(["group", "show", "--name", resourceGroupName, "--query", "location", "--output", "tsv"], cancellationToken).ConfigureAwait(false);
        if (result.Succeeded && !string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return result.StandardOutput.Trim();
        }

        return null;
    }

    private static void RenderPlanSummary(SetupWizardPlan plan)
    {
        var names = NamingConventions.Build(plan.SolutionId, plan.Environment, plan.ServiceBusNamespaceName, plan.ResourceNamePostfix);
        var resolverPlanLabel = plan.ResolverPlan switch
        {
            ResolverPlanChoice.ElasticPremium => "Elastic Premium (EP1)",
            ResolverPlanChoice.FlexConsumption => "Flex Consumption (FC1, scale to zero)",
            _ => "Existing plan if deployed, else Flex Consumption (FC1, scale to zero)",
        };

        var table = new Table()
            .Border(TableBorder.Rounded)
            .Title("[bold]NimBus Azure Deployment Plan[/]")
            .AddColumn("Item")
            .AddColumn("Selection");

        table.AddRow("Resource group", $"{Markup.Escape(plan.ResourceGroupName)}{(plan.CreateResourceGroup ? $" (will create in {Markup.Escape(plan.Location ?? string.Empty)})" : " (existing)")}");
        table.AddRow("WebApp URL", $"https://{Markup.Escape(names.WebAppName)}.azurewebsites.net");
        table.AddRow("Service Bus", Markup.Escape(names.ServiceBusNamespace));
        table.AddRow("Resolver", $"{Markup.Escape(names.ResolverFunctionAppName)} ({resolverPlanLabel})");
        table.AddRow(
            "Message store",
            plan.StorageProvider == StorageProviderChoice.SqlServer
                ? FormatSqlStoreSummary(names.SqlServerName, plan.SqlMode, plan.SqlSku)
                : $"Cosmos DB ({Markup.Escape(names.CosmosAccountName)}, ~$300+/mo)");
        if (plan.CreateNetwork)
        {
            table.AddRow("Starter VNet", $"vnet-{Markup.Escape(names.SolutionId)}-{Markup.Escape(names.Environment)} + delegated subnets + NAT Gateway (~$35/mo)");
        }

        table.AddRow(
            "WebApp sign-in",
            plan.AuthMode switch
            {
                SetupAuthMode.EntraAuto => "Entra ID (auto-created, secretless Managed Identity FIC)",
                SetupAuthMode.Identity => $"Username & password ({Markup.Escape(plan.IdentityAdminEmail ?? string.Empty)})",
                _ => "Skipped (WebApp will not start until configured)",
            });
        table.AddRow("Event catalog", string.IsNullOrWhiteSpace(plan.PlatformPackage) ? "Built-in demo catalog" : Markup.Escape(plan.PlatformPackage));

        AnsiConsole.Write(table);
        CliOutput.WriteLine("Equivalent non-interactive command (safe for CI/CD; supply any secret env vars separately):");
        CliOutput.WriteLine($"  {plan.ReproducibleCommand}");
    }

    private static string FormatSqlStoreSummary(string sqlServerName, SqlProvisioningMode sqlMode, string? sqlSku)
    {
        if (sqlMode == SqlProvisioningMode.External)
        {
            return "External SQL Server";
        }

        if (string.IsNullOrWhiteSpace(sqlSku))
        {
            return $"Azure SQL Server ({Markup.Escape(sqlServerName)}, keeps the size of an existing database, otherwise {SqlDatabaseSize.DefaultSku} ~$15/mo if new)";
        }

        var skuDetail = string.Equals(sqlSku, SqlDatabaseSize.DefaultSku, StringComparison.OrdinalIgnoreCase)
            ? $"{SqlDatabaseSize.DefaultSku} ~$15/mo"
            : Markup.Escape(sqlSku);
        return $"Azure SQL Server ({Markup.Escape(sqlServerName)}, {skuDetail})";
    }

    private static SetupWizardPlan BuildCancelledPlan(SetupWizardDefaults defaults) => new(
        defaults.SolutionId ?? string.Empty,
        defaults.Environment ?? string.Empty,
        defaults.ResourceGroupName ?? string.Empty,
        defaults.Location,
        defaults.CreateResourceGroup,
        defaults.StorageProvider ?? StorageProviderChoice.SqlServer,
        defaults.SqlMode ?? SqlProvisioningMode.Provision,
        defaults.CreateNetwork,
        defaults.VnetAddressPrefix,
        defaults.ResolverSubnetId,
        defaults.WebAppSubnetId,
        defaults.AuthMode ?? SetupAuthMode.None,
        defaults.IdentityAdminEmail,
        defaults.IdentityAdminPassword,
        defaults.SqlConnectionString,
        defaults.PlatformPackage,
        defaults.PlatformFeed,
        ReproducibleCommand: string.Empty,
        Confirmed: false,
        ResourceNamePostfix: defaults.ResourceNamePostfix,
        ResolverPlan: defaults.ResolverPlan,
        ServiceBusNamespaceName: defaults.ServiceBusNamespaceName,
        AdminUserObjectIds: defaults.AdminUserObjectIds,
        AdminGroupObjectIds: defaults.AdminGroupObjectIds,
        ExtraArguments: defaults.ExtraArguments,
        SqlSku: defaults.SqlSku);
}
