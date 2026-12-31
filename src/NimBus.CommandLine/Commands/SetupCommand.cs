using McMaster.Extensions.CommandLineUtils;
using Spectre.Console;
using static NimBus.CommandLine.CliHelpers;

namespace NimBus.CommandLine.Commands;

/// <summary>Registers the <c>nb setup</c> command group.</summary>
internal static class SetupCommand
{
    internal static void Register(CommandLineApplication app)
    {
        app.Command("setup", setupCommand =>
        {
            setupCommand.Description = "Run infrastructure deployment, topology provisioning, app deployment, and optional auth bootstrap in sequence. Runs interactively when required options are omitted on a terminal.";
            setupCommand.HelpOption(inherited: true);

            var solutionId = setupCommand.Option("--solution-id <ID>", "Solution identifier used in Azure resource names.", CommandOptionType.SingleValue);
            var environment = setupCommand.Option("--environment <NAME>", "Environment name used in Azure resource names.", CommandOptionType.SingleValue);
            var environmentSetting = setupCommand.Option(EnvironmentSetting.OptionTemplate, EnvironmentSetting.OptionDescription, CommandOptionType.SingleValue);
            var resourceGroup = setupCommand.Option("--resource-group <NAME>", "Azure resource group name.", CommandOptionType.SingleValue);
            var interactive = setupCommand.Option("-i|--interactive", "Launch the interactive setup wizard even when required options are provided.", CommandOptionType.NoValue);
            var assumeYes = Confirmation.AddYesOption(setupCommand);
            var createResourceGroup = setupCommand.Option("--create-resource-group", "Create the target Azure resource group in --location if it does not exist yet.", CommandOptionType.NoValue);
            var createNetwork = setupCommand.Option("--create-network", "With --storage-provider sqlserver --sql-mode provision (public mode): deploy a starter VNet, two delegated subnets with Microsoft.Sql service endpoints, and a NAT Gateway.", CommandOptionType.NoValue);
            var vnetAddressPrefix = setupCommand.Option("--vnet-address-prefix <CIDR>", "With --create-network: IPv4 CIDR block (/8 through /23) for the starter VNet (default: 10.42.0.0/22).", CommandOptionType.SingleValue);
            var auth = setupCommand.Option("--auth <MODE>", "WebApp sign-in bootstrap: none (default) | entra-auto (creates single-tenant Entra app with secretless Managed Identity FIC) | identity (SQL Server username/password).", CommandOptionType.SingleValue);
            var adminOptions = EntraAdminCommandOptions.Register(setupCommand, "With --auth entra-auto");
            var repoRoot = setupCommand.Option("--repo-root <PATH>", "Repository root for a source build. Implies --from-source.", CommandOptionType.SingleValue);
            var setupFromSource = setupCommand.Option("--from-source", "Build the applications from a repository clone instead of deploying the published release artifacts.", CommandOptionType.NoValue);
            var location = setupCommand.Option("--location <AZURE-REGION>", "Azure region for new resources. Defaults to the resource group's region; existing resources keep theirs.", CommandOptionType.SingleValue);
            var resourceNamePostfix = setupCommand.Option(ResourceNaming.PostfixOptionTemplate, ResourceNaming.PostfixOptionDescription, CommandOptionType.SingleValue);
            var setupFuncStorageAccountName = setupCommand.Option(ResourceNaming.FuncStorageAccountOptionTemplate, ResourceNaming.FuncStorageAccountOptionDescription, CommandOptionType.SingleValue);
            var webAppVersion = setupCommand.Option("--webapp-version <VALUE>", "Version string stored in the web app settings.", CommandOptionType.SingleValue);
            var configuration = setupCommand.Option("--configuration <NAME>", "Build configuration passed to dotnet publish.", CommandOptionType.SingleValue);
            var setupResolverPlan = setupCommand.Option("--resolver-plan <PLAN>", "Hosting plan for the resolver Function App: ElasticPremium | FlexConsumption. Defaults to the existing plan when one is deployed, otherwise 'FlexConsumption' (FC1, scale-to-zero Linux).", CommandOptionType.SingleValue);
            var setupResolverMaxSessions = setupCommand.Option("--resolver-max-sessions <N>", "Resolver Service Bus session concurrency per instance (1-200). Defaults to the template value (16). Applied as a template-owned host override.", CommandOptionType.SingleValue);
            var setupResolverMaxInstances = setupCommand.Option("--resolver-max-instances <N>", "Resolver Function App instance ceiling. Elastic Premium: 0 (no cap, default) to 10, applied as functionAppScaleLimit. Flex Consumption: 1-1000, applied as maximumInstanceCount (default 100).", CommandOptionType.SingleValue);
            var setupResolverAlwaysReady = setupCommand.Option("--resolver-always-ready <N>", "Flex Consumption only: Resolver instances kept warm (0-1000). Defaults to 0 (scale to zero; the first message after an idle period waits for a cold start). Always-ready instances are billed while idle. Template-owned: pass it on every run to keep it.", CommandOptionType.SingleValue);
            var setupManagementPlanSku = setupCommand.Option("--management-plan-sku <SKU>", "SKU for the management App Service Plan hosting the WebApp. Defaults to the existing plan's SKU when one is deployed, otherwise 'B1' for dev/development and 'S1' for other environments.", CommandOptionType.SingleValue);
            var setupStorageProvider = setupCommand.Option("--storage-provider <PROVIDER>", "Storage provider for NimBus message persistence: cosmos | sqlserver. Defaults to 'cosmos' for backwards compatibility.", CommandOptionType.SingleValue);
            var setupSqlMode = setupCommand.Option("--sql-mode <MODE>", $"When --storage-provider is sqlserver: 'provision' deploys a new Azure SQL resource; 'external' reads the connection string from {DeploymentSecrets.SqlConnectionStringEnvironmentVariable}.", CommandOptionType.SingleValue);
            var setupSqlAdminLogin = setupCommand.Option("--sql-admin-login <VALUE>", SqlEntraAdministrator.AdminLoginOptionDescription, CommandOptionType.SingleValue);
            var setupSqlEntraAdmin = setupCommand.Option(SqlEntraAdministrator.EntraAdminOptionTemplate, SqlEntraAdministrator.EntraAdminOptionDescription, CommandOptionType.SingleValue);
            var setupSqlEntraOnly = setupCommand.Option(SqlEntraAdministrator.EntraOnlyOptionTemplate, SqlEntraAdministrator.EntraOnlyOptionDescription, CommandOptionType.NoValue);
            var setupSqlServerName = setupCommand.Option("--sql-server-name <NAME>", "Override the SQL server name (default: 'sql-{solution-id}-{environment}'). Use this when the default DNS name is held in Azure's global namespace from a recent delete (24-72h cooldown).", CommandOptionType.SingleValue);
            var setupSqlSku = setupCommand.Option(SqlDatabaseSize.OptionTemplate, SqlDatabaseSize.OptionDescription, CommandOptionType.SingleValue);
            var setupIdentityAdminEmail = setupCommand.Option("--identity-admin-email <EMAIL>", "When using --storage-provider sqlserver, enables username/password sign-in and seeds this email as the first admin on first boot.", CommandOptionType.SingleValue);
            var setupAssembly = setupCommand.Option("-a|--assembly <PATH>",
                "Host assembly exposing a public parameterless IPlatform; default is the built-in platform. Required to provision a catalog that is not compiled into this CLI.",
                CommandOptionType.SingleValue);
            var setupPackage = setupCommand.Option("--platform-package <ID@VERSION>",
                "NuGet package containing your IPlatform catalog, e.g. Acme.Contracts@1.4.0. Provisions your topology and deploys the catalog with the WebApp — no local build required.",
                CommandOptionType.SingleValue);
            var setupFeed = setupCommand.Option("--platform-feed <URL>",
                $"Feed serving --platform-package (default: {PlatformPackage.FeedEnvironmentVariable}, else the artifact feed, else nuget.org).",
                CommandOptionType.SingleValue);
            var setupPlatform = setupCommand.Option("--platform <TYPE>",
                "IPlatform type name when the assembly or package exposes more than one",
                CommandOptionType.SingleValue);
            var setupUseBuiltInCatalog = setupCommand.Option(
                PlatformCatalogGuard.UseBuiltInCatalogOption,
                PlatformCatalogGuard.UseBuiltInCatalogDescription,
                CommandOptionType.NoValue);
            var setupNetworkOptions = NetworkCommandOptions.Register(setupCommand);
            var setupAlertMailOptions = AlertMailCommandOptions.Register(setupCommand);
            var setupAlertWebhookOptions = AlertWebhookCommandOptions.Register(setupCommand);
            var setupMonitorOptions = MonitorCommandOptions.Register(setupCommand);
            var setupKeyVaultOptions = KeyVaultCommandOptions.Register(setupCommand);
            var setupCostVisibility = setupCommand.Option($"{CostVisibilitySelection.Option} <MODE>",
                "on | off. Optional Azure Cost Management visibility in the WebApp (Site Owner only, 6h cache). 'on' enables it and grants resource-group Cost Management Reader; 'off' disables it and removes the role assignment. Omitting keeps existing settings (off on new deployments).",
                CommandOptionType.SingleValue);

            setupCommand.OnExecuteAsync(async cancellationToken =>
            {
                var az = new AzureCliRunner();
                var secrets = DeploymentSecrets.Load();
                var setupEnvironmentSetting = EnvironmentSetting.ParseOption(environmentSetting.Value());

                var missingRequired = !solutionId.HasValue() || !environment.HasValue() || !resourceGroup.HasValue();
                var runInteractive = interactive.HasValue() || (missingRequired && Confirmation.IsInteractive());

                if (interactive.HasValue() && !Confirmation.IsInteractive())
                {
                    throw new CommandException("--interactive requires an interactive terminal. Supply --solution-id, --environment, and --resource-group for non-interactive runs.");
                }

                if (!runInteractive && missingRequired)
                {
                    var missing = new List<string>();
                    if (!solutionId.HasValue()) missing.Add("--solution-id");
                    if (!environment.HasValue()) missing.Add("--environment");
                    if (!resourceGroup.HasValue()) missing.Add("--resource-group");
                    throw new CommandException(
                        $"Missing required option(s): {string.Join(", ", missing)}. Pass them explicitly or run 'nb setup' in an interactive terminal.");
                }

                var effectiveSolutionId = solutionId.Value();
                var effectiveEnvironment = environment.Value();
                var effectiveResourceGroup = resourceGroup.Value();
                var effectiveLocation = location.Value();
                var effectiveCreateRg = createResourceGroup.HasValue();
                var effectiveCreateNetwork = createNetwork.HasValue();
                var effectiveVnetPrefix = vnetAddressPrefix.Value();
                var effectiveStorageProvider = setupStorageProvider.HasValue() ? ParseStorageProvider(setupStorageProvider.Value()) : (StorageProviderChoice?)null;
                var effectiveSqlMode = setupSqlMode.HasValue() ? ParseSqlMode(setupSqlMode.Value()) : (SqlProvisioningMode?)null;
                var rawSqlSku = setupSqlSku.HasValue() ? (setupSqlSku.Value() ?? string.Empty) : null;
                if (rawSqlSku is not null
                    && (effectiveStorageProvider == StorageProviderChoice.Cosmos || effectiveSqlMode == SqlProvisioningMode.External))
                {
                    throw new CommandException($"{SqlDatabaseSize.Option} applies only with --storage-provider sqlserver --sql-mode provision.");
                }

                var effectiveSqlSku = SqlDatabaseSize.ParseOption(rawSqlSku);
                var effectiveAuthMode = auth.HasValue() ? EntraAuthSetupService.ParseAuthMode(auth.Value()) : (SetupAuthMode?)null;
                var effectiveIdentityEmail = setupIdentityAdminEmail.Value();
                var effectiveIdentityPassword = secrets.IdentityAdminPassword;
                var effectiveSqlConnectionString = secrets.SqlConnectionString;
                var effectivePackage = setupPackage.Value();
                var effectiveFeed = setupFeed.Value();
                var setupNetwork = setupNetworkOptions.Build();
                var explicitResolverPlan = PlanSelection.ParseResolverPlanOption(setupResolverPlan.Value());

                if (runInteractive)
                {
                    var extraArgs = CollectWizardExtraArguments(setupCommand);
                    var wizard = new SetupWizard(az);
                    var plan = await wizard.RunAsync(
                        new SetupWizardDefaults(
                            SolutionId: effectiveSolutionId,
                            Environment: effectiveEnvironment,
                            ResourceGroupName: effectiveResourceGroup,
                            Location: effectiveLocation,
                            CreateResourceGroup: effectiveCreateRg,
                            StorageProvider: effectiveStorageProvider,
                            SqlMode: effectiveSqlMode,
                            CreateNetwork: effectiveCreateNetwork,
                            VnetAddressPrefix: effectiveVnetPrefix,
                            ResolverSubnetId: setupNetwork.ResolverSubnetId,
                            WebAppSubnetId: setupNetwork.WebAppSubnetId,
                            AuthMode: effectiveAuthMode,
                            IdentityAdminEmail: effectiveIdentityEmail,
                            IdentityAdminPassword: effectiveIdentityPassword,
                            SqlConnectionString: effectiveSqlConnectionString,
                            PlatformPackage: effectivePackage,
                            PlatformFeed: effectiveFeed,
                            AssumeYes: assumeYes.HasValue(),
                            ResourceNamePostfix: resourceNamePostfix.Value(),
                            ResolverPlan: explicitResolverPlan,
                            ServiceBusNamespaceName: setupNetworkOptions.ServiceBusNamespaceName,
                            AdminUserObjectIds: adminOptions.AdminUserObjectIds,
                            AdminGroupObjectIds: adminOptions.AdminGroupObjectIds,
                            ExtraArguments: extraArgs,
                            SqlSku: effectiveSqlSku),
                        cancellationToken).ConfigureAwait(false);

                    if (!plan.Confirmed)
                    {
                        CliOutput.WriteLine("Deployment cancelled.");
                        return 1;
                    }

                    effectiveSolutionId = plan.SolutionId;
                    effectiveEnvironment = plan.Environment;
                    effectiveResourceGroup = plan.ResourceGroupName;
                    effectiveLocation = plan.Location;
                    effectiveCreateRg = plan.CreateResourceGroup;
                    effectiveStorageProvider = plan.StorageProvider;
                    effectiveSqlMode = plan.SqlMode;
                    effectiveCreateNetwork = plan.CreateNetwork;
                    effectiveVnetPrefix = plan.VnetAddressPrefix;
                    setupNetwork = setupNetwork with
                    {
                        ResolverSubnetId = plan.ResolverSubnetId ?? setupNetwork.ResolverSubnetId,
                        WebAppSubnetId = plan.WebAppSubnetId ?? setupNetwork.WebAppSubnetId,
                    };
                    effectiveAuthMode = plan.AuthMode;
                    effectiveIdentityEmail = plan.IdentityAdminEmail;
                    effectiveIdentityPassword = plan.IdentityAdminPassword;
                    effectiveSqlConnectionString = plan.SqlConnectionString;
                    effectivePackage = plan.PlatformPackage;
                    effectiveFeed = plan.PlatformFeed;
                    effectiveSqlSku = plan.SqlSku;
                }

                var providerChoice = effectiveStorageProvider ?? StorageProviderChoice.Cosmos;
                var sqlProvisioningMode = effectiveSqlMode ?? SqlProvisioningMode.Provision;
                var explicitAuthProvided = effectiveAuthMode.HasValue;
                var authMode = effectiveAuthMode ?? (!string.IsNullOrWhiteSpace(effectiveIdentityEmail) ? SetupAuthMode.Identity : SetupAuthMode.None);

                if (explicitAuthProvided && authMode != SetupAuthMode.Identity && !string.IsNullOrWhiteSpace(effectiveIdentityEmail))
                {
                    throw new CommandException($"--auth {auth.Value()} cannot be combined with --identity-admin-email.");
                }

                if (adminOptions.HasAny && authMode != SetupAuthMode.EntraAuto)
                {
                    throw new CommandException("--admin-user-oid and --admin-group-oid apply only with --auth entra-auto.");
                }

                var context = CommandContext.Create(repoRoot.Value());
                // Parse the capacity and network options before the platform package
                // download so a malformed value fails before any network work.
                var setupResolverMaxSessionsValue = PlanSelection.ParseResolverMaxSessionsOption(setupResolverMaxSessions.Value());
                var setupResolverMaxInstancesValue = PlanSelection.ParseResolverMaxInstancesOption(setupResolverMaxInstances.Value());
                var setupResolverAlwaysReadyValue = PlanSelection.ParseResolverAlwaysReadyOption(setupResolverAlwaysReady.Value());
                var setupServiceBusCapacity = setupNetworkOptions.ServiceBusCapacity;
                var setupDnsWait = setupNetworkOptions.DnsWait;
                var setupProvisionsSql = providerChoice == StorageProviderChoice.SqlServer
                    && sqlProvisioningMode == SqlProvisioningMode.Provision;
                effectiveSqlSku = SqlDatabaseSize.ValidateAndParse(effectiveSqlSku, providerChoice, sqlProvisioningMode);
                NetworkSelection.ValidateSyntax(setupNetwork, appSubnetsInPublicMode: setupProvisionsSql);
                var setupAlertMail = setupAlertMailOptions.Build(secrets);
                var setupAlertWebhook = setupAlertWebhookOptions.Build(secrets);
                var setupMonitor = setupMonitorOptions.Build();
                var setupKeyVault = setupKeyVaultOptions.Build();
                var setupCostVisibilityValue = CostVisibilitySelection.Parse(setupCostVisibility.Value());

                if (providerChoice == StorageProviderChoice.SqlServer)
                {
                    if (sqlProvisioningMode == SqlProvisioningMode.External && string.IsNullOrWhiteSpace(effectiveSqlConnectionString))
                        throw new InvalidOperationException($"Environment variable '{DeploymentSecrets.SqlConnectionStringEnvironmentVariable}' is required when --sql-mode is 'external'.");
                }

                if (authMode == SetupAuthMode.Identity)
                {
                    if (providerChoice != StorageProviderChoice.SqlServer)
                        throw new InvalidOperationException("--auth identity and --identity-admin-email require --storage-provider sqlserver.");
                    if (string.IsNullOrWhiteSpace(effectiveIdentityEmail))
                        throw new InvalidOperationException("--identity-admin-email is required when --auth is 'identity'.");
                    if (string.IsNullOrWhiteSpace(effectiveIdentityPassword))
                        throw new InvalidOperationException($"Environment variable '{DeploymentSecrets.IdentityAdminPasswordEnvironmentVariable}' is required when --identity-admin-email is set.");
                }
                else if (!string.IsNullOrWhiteSpace(effectiveIdentityEmail))
                {
                    if (providerChoice != StorageProviderChoice.SqlServer)
                        throw new InvalidOperationException("--identity-admin-email requires --storage-provider sqlserver.");
                    if (string.IsNullOrWhiteSpace(effectiveIdentityPassword))
                        throw new InvalidOperationException($"Environment variable '{DeploymentSecrets.IdentityAdminPasswordEnvironmentVariable}' is required when --identity-admin-email is set.");
                }

                if (!string.IsNullOrWhiteSpace(effectivePackage) && setupAssembly.HasValue())
                {
                    throw new CommandException("--assembly and --platform-package cannot be combined. Pass one or the other.");
                }

                PlatformCatalogGuard.ValidateOptions(
                    setupUseBuiltInCatalog.HasValue(),
                    !string.IsNullOrWhiteSpace(effectivePackage),
                    setupAssembly.HasValue(),
                    AppDeploymentTarget.All);

                var setupPlatformPackage = !string.IsNullOrWhiteSpace(effectivePackage)
                    ? await PlatformPackage.ResolveAsync(PlatformHttpClient, effectivePackage!, effectiveFeed, setupPlatform.Value(), cancellationToken).ConfigureAwait(false)
                    : setupAssembly.HasValue()
                        ? PlatformPackage.FromAssembly(setupAssembly.Value()!, setupPlatform.Value())
                        : null;
                var setupPlatformFactory = setupPlatformPackage?.CreateFactory()
                    ?? PlatformLoader.CreateFactory(null, setupPlatform.Value());
                var infra = new InfrastructureDeployer(context, az);
                var topology = new ServiceBusTopologyProvisioner(az, setupPlatformFactory);
                var apps = new AppDeploymentService(az, DeploymentArtifactSource.Create(
                    context,
                    setupFromSource.HasValue(),
                    repoRoot.HasValue(),
                    configuration.Value(),
                    effectiveSolutionId!,
                    effectiveEnvironment!), setupPlatformPackage);

                var bootstrap = new AzureBootstrapService(az);
                var precheckedCatalog = await EnsureCatalogAndProvidersAsync(
                    az,
                    effectiveSolutionId!,
                    effectiveEnvironment!,
                    effectiveResourceGroup!,
                    resourceNamePostfix.Value(),
                    hasCustomCatalog: setupPlatformPackage is not null,
                    useBuiltInCatalog: setupUseBuiltInCatalog.HasValue(),
                    providerChoice,
                    effectiveCreateNetwork,
                    explicitResolverPlan,
                    cancellationToken,
                    bootstrap).ConfigureAwait(false);

                var infraOptions = new InfrastructureOptions(
                    effectiveSolutionId!,
                    effectiveEnvironment!,
                    effectiveResourceGroup!,
                    resourceNamePostfix.Value(),
                    effectiveLocation,
                    webAppVersion.HasValue() ? webAppVersion.Value()! : $"local-{DateTime.UtcNow:yyyyMMddHHmmss}",
                    providerChoice,
                    sqlProvisioningMode,
                    effectiveSqlConnectionString,
                    setupSqlAdminLogin.Value(),
                    secrets.SqlAdminPassword,
                    setupSqlServerName.Value(),
                    PlanSelection.ParseResolverPlanOption(setupResolverPlan.Value()),
                    effectiveIdentityEmail,
                    effectiveIdentityPassword,
                    setupManagementPlanSku.Value(),
                    ResolverMaxConcurrentSessions: setupResolverMaxSessionsValue,
                    ResolverMaxInstances: setupResolverMaxInstancesValue,
                    Network: setupNetwork,
                    ServiceBusCapacity: setupServiceBusCapacity,
                    ServiceBusNamespaceName: setupNetworkOptions.ServiceBusNamespaceName,
                    DnsWait: setupDnsWait,
                    AlertMail: setupAlertMail,
                    FuncStorageAccountName: setupFuncStorageAccountName.Value(),
                    AlertWebhook: setupAlertWebhook,
                    ResolverAlwaysReady: setupResolverAlwaysReadyValue,
                    Monitor: setupMonitor,
                    KeyVault: setupKeyVault,
                    SqlEntraAdmin: setupSqlEntraAdmin.Value(),
                    SqlEntraOnly: setupSqlEntraOnly.HasValue(),
                    CostVisibility: setupCostVisibilityValue,
                    CreateResourceGroup: effectiveCreateRg,
                    CreateNetwork: effectiveCreateNetwork,
                    VnetAddressPrefix: effectiveVnetPrefix,
                    EnvironmentSetting: setupEnvironmentSetting,
                    SqlSku: effectiveSqlSku);

                var topologyOptions = new TopologyOptions(effectiveSolutionId!, effectiveEnvironment!, effectiveResourceGroup!, setupNetworkOptions.ServiceBusNamespaceName, setupDnsWait, resourceNamePostfix.Value());
                var appOptions = BuildAppDeploymentOptions(
                    effectiveSolutionId!,
                    effectiveEnvironment!,
                    effectiveResourceGroup!,
                    configuration.HasValue() ? configuration.Value() : null,
                    setupDnsWait,
                    resourceNamePostfix.Value(),
                    setupUseBuiltInCatalog.HasValue(),
                    precheckedCatalog);

                await infra.ApplyAsync(infraOptions, cancellationToken).ConfigureAwait(false);
                await topology.ApplyAsync(topologyOptions, cancellationToken).ConfigureAwait(false);

                // See the topology apply command: managed identity cannot create the
                // per-endpoint Cosmos containers lazily, so provision them here.
                if (providerChoice == StorageProviderChoice.Cosmos)
                {
                    await new EndpointContainerProvisioner(az, setupPlatformFactory).ApplyAsync(topologyOptions, cancellationToken).ConfigureAwait(false);
                }

                await apps.DeployAsync(appOptions, cancellationToken).ConfigureAwait(false);

                EntraAuthSetupResult? entraResult = null;
                if (authMode == SetupAuthMode.EntraAuto)
                {
                    var entraService = new EntraAuthSetupService(az);
                    entraResult = await entraService.ConfigureAsync(
                        new EntraAuthSetupOptions(
                            effectiveSolutionId!,
                            effectiveEnvironment!,
                            effectiveResourceGroup!,
                            resourceNamePostfix.Value(),
                            AdminUserObjectIds: adminOptions.AdminUserObjectIds,
                            AdminGroupObjectIds: adminOptions.AdminGroupObjectIds),
                        cancellationToken).ConfigureAwait(false);
                }

                var deployedNames = await ResourceNaming.ResolveDeployedNamesAsync(
                    az,
                    effectiveSolutionId!,
                    effectiveEnvironment!,
                    effectiveResourceGroup!,
                    setupNetworkOptions.ServiceBusNamespaceName,
                    resourceNamePostfix.Value(),
                    cancellationToken).ConfigureAwait(false);

                var health = await bootstrap.ProbeWebAppHealthAsync(deployedNames.WebAppName, cancellationToken).ConfigureAwait(false);
                RenderCompletionSummary(deployedNames, providerChoice, authMode, entraResult, health);
                return 0;
            });
        });
    }

    internal static AppDeploymentOptions BuildAppDeploymentOptions(
        string solutionId,
        string environment,
        string resourceGroupName,
        string? configuration,
        TimeSpan? dnsWait,
        string? resourceNamePostfix,
        bool useBuiltInCatalog,
        PrecheckedPlatformCatalog? precheckedCatalog) =>
        new(
            solutionId,
            environment,
            resourceGroupName,
            !string.IsNullOrWhiteSpace(configuration) ? configuration : "Release",
            DnsWait: dnsWait,
            ResourceNamePostfix: resourceNamePostfix,
            UseBuiltInCatalog: useBuiltInCatalog,
            PrecheckedCatalog: precheckedCatalog);

    internal static async Task<PrecheckedPlatformCatalog?> EnsureCatalogAndProvidersAsync(
        IAzureCliRunner az,
        string solutionId,
        string environment,
        string resourceGroupName,
        string? resourceNamePostfix,
        bool hasCustomCatalog,
        bool useBuiltInCatalog,
        StorageProviderChoice storageProvider,
        bool usesStarterNetwork,
        ResolverPlanChoice? explicitResolverPlan,
        CancellationToken cancellationToken,
        AzureBootstrapService? bootstrap = null)
    {
        await az.EnsureLoggedInAsync(cancellationToken).ConfigureAwait(false);
        PrecheckedPlatformCatalog? prechecked = null;
        if (!hasCustomCatalog)
        {
            prechecked = await PlatformCatalogGuard.EnsureSetupAllowedAsync(
                az,
                solutionId,
                environment,
                resourceGroupName,
                resourceNamePostfix,
                useBuiltInCatalog,
                cancellationToken).ConfigureAwait(false);
        }

        await (bootstrap ?? new AzureBootstrapService(az))
            .EnsureProvidersRegisteredAsync(storageProvider, usesStarterNetwork, cancellationToken, explicitResolverPlan)
            .ConfigureAwait(false);
        return prechecked;
    }

    private static void RenderCompletionSummary(
        DeploymentNames names,
        StorageProviderChoice storageProvider,
        SetupAuthMode authMode,
        EntraAuthSetupResult? entraResult,
        WebAppHealthProbeResult health)
    {
        var webAppUrl = $"https://{names.WebAppName}.azurewebsites.net";
        var table = new Table()
            .Border(TableBorder.Rounded)
            .Title("[bold green]NimBus Deployment Complete[/]")
            .AddColumn("Component")
            .AddColumn("Details");

        table.AddRow("WebApp", Markup.Escape(webAppUrl));
        table.AddRow("WebApp health", Markup.Escape(health.Message));
        table.AddRow("Service Bus", Markup.Escape($"{names.ServiceBusNamespace}.servicebus.windows.net"));
        table.AddRow("Resolver", Markup.Escape(names.ResolverFunctionAppName));
        table.AddRow("Storage", storageProvider == StorageProviderChoice.SqlServer ? "Azure SQL Server" : "Azure Cosmos DB");
        table.AddRow(
            "Sign-in",
            authMode switch
            {
                SetupAuthMode.EntraAuto when entraResult is not null => $"Entra ID (ClientId {Markup.Escape(entraResult.ClientId)}, secretless Managed Identity FIC)",
                SetupAuthMode.Identity => "Username & password (NimBus.Extensions.Identity)",
                _ => "Not configured yet — run 'nb auth entra' or set AzureAd__* settings before opening the WebApp",
            });

        AnsiConsole.Write(table);
    }

    private static readonly HashSet<string> WizardHandledOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "help",
        "interactive",
        "yes",
        "solution-id",
        "environment",
        "resource-group",
        "create-resource-group",
        "location",
        "resource-name-postfix",
        "resolver-plan",
        "storage-provider",
        "sql-mode",
        "sql-sku",
        "create-network",
        "vnet-address-prefix",
        "resolver-subnet-id",
        "webapp-subnet-id",
        "auth",
        "identity-admin-email",
        "admin-user-oid",
        "admin-group-oid",
        "platform-package",
        "platform-feed",
    };

    internal static IReadOnlyList<string> CollectWizardExtraArguments(CommandLineApplication command)
    {
        var extra = new List<string>();
        foreach (var option in command.Options)
        {
            if (!option.HasValue() || string.IsNullOrWhiteSpace(option.LongName) || WizardHandledOptions.Contains(option.LongName))
            {
                continue;
            }

            if (option.OptionType == CommandOptionType.NoValue)
            {
                extra.Add($"--{option.LongName}");
            }
            else
            {
                foreach (var val in option.Values)
                {
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        // Printed as part of a command: a value with spaces must stay one argument.
                        extra.Add(val.Any(char.IsWhiteSpace) ? $"--{option.LongName} \"{val}\"" : $"--{option.LongName} {val}");
                    }
                }
            }
        }

        return extra;
    }
}
