using McMaster.Extensions.CommandLineUtils;
using NimBus.Core.Events;
using NimBus.Core;
using NimBus.MessageStore;
using Spectre.Console;
using CoreAsyncApiFormat = NimBus.Core.Events.AsyncApiFormat;
using static NimBus.CommandLine.CliHelpers;

namespace NimBus.CommandLine.Commands;

/// <summary>Registers the <c>nb infra</c> command group.</summary>
internal static class InfraCommands
{
    internal static void Register(CommandLineApplication app)
    {
        app.Command("infra", infraCommand =>
        {
            infraCommand.Description = "Deploy Azure infrastructure using the repository bicep definitions.";
            infraCommand.HelpOption(inherited: true);

            infraCommand.Command("apply", applyCommand =>
            {
                applyCommand.Description = "Deploy the core and web app infrastructure resources.";
                applyCommand.HelpOption(inherited: true);

                var solutionId = applyCommand.Option("--solution-id <ID>", "Solution identifier used in Azure resource names.", CommandOptionType.SingleValue).IsRequired();
                var environment = applyCommand.Option("--environment <NAME>", "Environment name used in Azure resource names.", CommandOptionType.SingleValue).IsRequired();
                var environmentSetting = applyCommand.Option(EnvironmentSetting.OptionTemplate, EnvironmentSetting.OptionDescription, CommandOptionType.SingleValue);
                var resourceGroup = applyCommand.Option("--resource-group <NAME>", "Azure resource group name.", CommandOptionType.SingleValue).IsRequired();
                var repoRoot = applyCommand.Option("--repo-root <PATH>", "Repository root. Defaults to the current directory or a parent directory containing deploy/ and src/.", CommandOptionType.SingleValue);
                var location = applyCommand.Option("--location <AZURE-REGION>", "Azure region for new resources. Defaults to the resource group's region; existing resources keep theirs.", CommandOptionType.SingleValue);
                var resourceNamePostfix = applyCommand.Option(ResourceNaming.PostfixOptionTemplate, ResourceNaming.PostfixOptionDescription, CommandOptionType.SingleValue);
                var funcStorageAccountName = applyCommand.Option(ResourceNaming.FuncStorageAccountOptionTemplate, ResourceNaming.FuncStorageAccountOptionDescription, CommandOptionType.SingleValue);
                var webAppVersion = applyCommand.Option("--webapp-version <VALUE>", "Version string stored in the web app settings.", CommandOptionType.SingleValue);
                var storageProvider = applyCommand.Option("--storage-provider <PROVIDER>", "Storage provider for NimBus message persistence: cosmos | sqlserver. Defaults to 'cosmos' for backwards compatibility.", CommandOptionType.SingleValue);
                var sqlMode = applyCommand.Option("--sql-mode <MODE>", $"When --storage-provider is sqlserver: 'provision' deploys a new Azure SQL resource; 'external' reads the connection string from {DeploymentSecrets.SqlConnectionStringEnvironmentVariable}.", CommandOptionType.SingleValue);
                var sqlAdminLogin = applyCommand.Option("--sql-admin-login <VALUE>", SqlEntraAdministrator.AdminLoginOptionDescription, CommandOptionType.SingleValue);
                var sqlEntraAdmin = applyCommand.Option(SqlEntraAdministrator.EntraAdminOptionTemplate, SqlEntraAdministrator.EntraAdminOptionDescription, CommandOptionType.SingleValue);
                var sqlEntraOnly = applyCommand.Option(SqlEntraAdministrator.EntraOnlyOptionTemplate, SqlEntraAdministrator.EntraOnlyOptionDescription, CommandOptionType.NoValue);
                var sqlServerName = applyCommand.Option("--sql-server-name <NAME>", "Override the SQL server name (default: 'sql-{solution-id}-{environment}'). Use this when the default DNS name is held in Azure's global namespace from a recent delete (24-72h cooldown).", CommandOptionType.SingleValue);
                var sqlSku = applyCommand.Option(SqlDatabaseSize.OptionTemplate, SqlDatabaseSize.OptionDescription, CommandOptionType.SingleValue);
                var resolverPlan = applyCommand.Option("--resolver-plan <PLAN>", "Hosting plan for the resolver Function App: ElasticPremium | FlexConsumption. Defaults to the existing plan when one is deployed, otherwise 'FlexConsumption' (FC1, scale-to-zero Linux). 'ElasticPremium' (EP1, Windows) remains available.", CommandOptionType.SingleValue);
                var resolverMaxSessions = applyCommand.Option("--resolver-max-sessions <N>", "Resolver Service Bus session concurrency per instance (1-200). Defaults to the template value (16). Applied as a template-owned host override.", CommandOptionType.SingleValue);
                var resolverMaxInstances = applyCommand.Option("--resolver-max-instances <N>", "Resolver Function App instance ceiling. Elastic Premium: 0 (no cap, default) to 10, applied as functionAppScaleLimit. Flex Consumption: 1-1000, applied as maximumInstanceCount (default 100).", CommandOptionType.SingleValue);
                var resolverAlwaysReady = applyCommand.Option("--resolver-always-ready <N>", "Flex Consumption only: Resolver instances kept warm (0-1000). Defaults to 0 (scale to zero; the first message after an idle period waits for a cold start). Always-ready instances are billed while idle. Template-owned: pass it on every run to keep it.", CommandOptionType.SingleValue);
                var managementPlanSku = applyCommand.Option("--management-plan-sku <SKU>", "SKU for the management App Service Plan hosting the WebApp. Defaults to the existing plan's SKU when one is deployed, otherwise 'B1' for dev/development and 'S1' for other environments.", CommandOptionType.SingleValue);
                var networkOptions = NetworkCommandOptions.Register(applyCommand);
                var alertMailOptions = AlertMailCommandOptions.Register(applyCommand);
                var alertWebhookOptions = AlertWebhookCommandOptions.Register(applyCommand);
                var monitorOptions = MonitorCommandOptions.Register(applyCommand);
                var keyVaultOptions = KeyVaultCommandOptions.Register(applyCommand);
                var costVisibility = applyCommand.Option($"{CostVisibilitySelection.Option} <MODE>",
                    "on | off. Optional Azure Cost Management visibility in the WebApp (Site Owner only, 6h cache). 'on' enables it and grants resource-group Cost Management Reader; 'off' disables it and removes the role assignment. Omitting keeps existing settings (off on new deployments).",
                    CommandOptionType.SingleValue);
                var createResourceGroup = applyCommand.Option("--create-resource-group",
                    "Create the target Azure resource group in --location if it does not exist yet.",
                    CommandOptionType.NoValue);
                var createNetwork = applyCommand.Option("--create-network",
                    "With --storage-provider sqlserver --sql-mode provision (public mode): deploy a starter VNet, two delegated subnets with Microsoft.Sql service endpoints, and a NAT Gateway.",
                    CommandOptionType.NoValue);
                var vnetAddressPrefix = applyCommand.Option("--vnet-address-prefix <CIDR>",
                    "With --create-network: IPv4 CIDR block (/8 through /23) for the starter VNet (default: 10.42.0.0/22).",
                    CommandOptionType.SingleValue);

                applyCommand.OnExecuteAsync(async cancellationToken =>
                {
                    var context = CommandContext.Create(repoRoot.Value());
                    var az = new AzureCliRunner();
                    var deployer = new InfrastructureDeployer(context, az);

                    var providerChoice = ParseStorageProvider(storageProvider.Value());
                    var sqlProvisioningMode = ParseSqlMode(sqlMode.Value());
                    var resolverPlanChoice = PlanSelection.ParseResolverPlanOption(resolverPlan.Value());
                    var resolverMaxSessionsValue = PlanSelection.ParseResolverMaxSessionsOption(resolverMaxSessions.Value());
                    var resolverMaxInstancesValue = PlanSelection.ParseResolverMaxInstancesOption(resolverMaxInstances.Value());
                    var resolverAlwaysReadyValue = PlanSelection.ParseResolverAlwaysReadyOption(resolverAlwaysReady.Value());
                    var network = networkOptions.Build();
                    var serviceBusCapacity = networkOptions.ServiceBusCapacity;
                    var secrets = DeploymentSecrets.Load();
                    var alertMail = alertMailOptions.Build(secrets);
                    var alertWebhook = alertWebhookOptions.Build(secrets);
                    var monitor = monitorOptions.Build();
                    var keyVault = keyVaultOptions.Build();
                    var costVisibilityValue = CostVisibilitySelection.Parse(costVisibility.Value());
                    var rawSqlSku = sqlSku.HasValue() ? (sqlSku.Value() ?? string.Empty) : null;
                    var sqlSkuValue = SqlDatabaseSize.ValidateAndParse(rawSqlSku, providerChoice, sqlProvisioningMode);

                    if (providerChoice == StorageProviderChoice.SqlServer)
                    {
                        // A provisioned server needs the admin login and password only while it
                        // exists with SQL authentication on; the deployer checks that once it
                        // has read the server.
                        if (sqlProvisioningMode == SqlProvisioningMode.External && string.IsNullOrWhiteSpace(secrets.SqlConnectionString))
                            throw new InvalidOperationException($"Environment variable '{DeploymentSecrets.SqlConnectionStringEnvironmentVariable}' is required when --sql-mode is 'external'.");
                    }

                    var options = new InfrastructureOptions(
                        solutionId.Value()!,
                        environment.Value()!,
                        resourceGroup.Value()!,
                        resourceNamePostfix.Value(),
                        location.Value(),
                        webAppVersion.HasValue() ? webAppVersion.Value()! : $"local-{DateTime.UtcNow:yyyyMMddHHmmss}",
                        providerChoice,
                        sqlProvisioningMode,
                        secrets.SqlConnectionString,
                        sqlAdminLogin.Value(),
                        secrets.SqlAdminPassword,
                        sqlServerName.Value(),
                        resolverPlanChoice,
                        ManagementPlanSku: managementPlanSku.Value(),
                        ResolverMaxConcurrentSessions: resolverMaxSessionsValue,
                        ResolverMaxInstances: resolverMaxInstancesValue,
                        Network: network,
                        ServiceBusCapacity: serviceBusCapacity,
                        ServiceBusNamespaceName: networkOptions.ServiceBusNamespaceName,
                        DnsWait: networkOptions.DnsWait,
                        AlertMail: alertMail,
                        FuncStorageAccountName: funcStorageAccountName.Value(),
                        AlertWebhook: alertWebhook,
                        ResolverAlwaysReady: resolverAlwaysReadyValue,
                        Monitor: monitor,
                        KeyVault: keyVault,
                        SqlEntraAdmin: sqlEntraAdmin.Value(),
                        SqlEntraOnly: sqlEntraOnly.HasValue(),
                        CostVisibility: costVisibilityValue,
                        CreateResourceGroup: createResourceGroup.HasValue(),
                        CreateNetwork: createNetwork.HasValue(),
                        VnetAddressPrefix: vnetAddressPrefix.Value(),
                        EnvironmentSetting: environmentSetting.Value(),
                        SqlSku: sqlSkuValue);

                    await deployer.ApplyAsync(options, cancellationToken).ConfigureAwait(false);
                    return 0;
                });
            });
        });
    }
}
