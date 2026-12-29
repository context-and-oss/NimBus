using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NimBus.CommandLine;

internal sealed class InfrastructureDeployer
{
    private static readonly string[] RegisterEventGridArguments = ["provider", "register", "--namespace", "Microsoft.EventGrid"];

    private const string AllowAllAzureRuleName = "AllowAllWindowsAzureIps";
    private const string SqlDatabaseName = "MessageDatabase";

    private readonly CommandContext _context;
    private readonly IAzureCliRunner _az;
    private readonly PrivateEndpointDnsCheck _dnsCheck;
    private readonly ISqlDatabaseConnector _sql;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>How often, and how far apart, nb checks that the apps' Key Vault references resolve.</summary>
    internal const int KeyVaultReferenceChecks = 6;
    internal static readonly TimeSpan KeyVaultReferenceCheckInterval = TimeSpan.FromSeconds(30);

    public InfrastructureDeployer(
        CommandContext context,
        IAzureCliRunner az,
        PrivateEndpointDnsCheck? dnsCheck = null,
        ISqlDatabaseConnector? sql = null,
        TimeProvider? time = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _context = context;
        _az = az;
        _dnsCheck = dnsCheck ?? new PrivateEndpointDnsCheck(az);
        _sql = sql ?? new SqlClientDatabaseConnector();
        _time = time ?? TimeProvider.System;
        _delay = delay ?? Task.Delay;
    }

    public async Task ApplyAsync(InfrastructureOptions options, CancellationToken cancellationToken)
    {
        // Fail fast on a plan-specific --resolver-max-instances range error when the plan is
        // explicit, before the login and provider-registration side effects. An auto-pinned
        // plan is only known after discovery, so that case is validated in
        // DeployCoreInfrastructureAsync.
        if (options.ResolverPlan is { } explicitPlan)
        {
            _ = PlanSelection.ResolveResolverMaxInstances(options.ResolverMaxInstances, explicitPlan);
            _ = PlanSelection.ResolveResolverAlwaysReady(options.ResolverAlwaysReady, explicitPlan);
        }

        // Private networking options are checked the same way as far as they can
        // be before the recorded setup is read: malformed or contradictory values fail
        // before login or any Azure call.
        var explicitNetwork = options.Network ?? NetworkOptions.None;
        var provisionsSql = options.StorageProvider == StorageProviderChoice.SqlServer && options.SqlMode == SqlProvisioningMode.Provision;
        var requestedSqlSku = SqlDatabaseSize.ValidateAndParse(options.SqlSku, options.StorageProvider, options.SqlMode);
        if (!provisionsSql && (!string.IsNullOrWhiteSpace(options.SqlEntraAdmin) || options.SqlEntraOnly))
        {
            throw new CommandException("--sql-entra-admin and --sql-entra-only apply only with --storage-provider sqlserver --sql-mode provision.");
        }

        if (!string.IsNullOrWhiteSpace(options.SqlEntraAdmin))
        {
            _ = SqlEntraAdministrator.ParseOption(options.SqlEntraAdmin);
        }

        if (!string.IsNullOrWhiteSpace(options.VnetAddressPrefix) && !options.CreateNetwork)
        {
            throw new CommandException("--vnet-address-prefix requires --create-network.");
        }

        if (options.CreateNetwork)
        {
            _ = AzureBootstrapService.ComputeStarterNetworkPrefixes(options.VnetAddressPrefix);
            if (!provisionsSql)
            {
                throw new CommandException("--create-network applies only with --storage-provider sqlserver --sql-mode provision.");
            }

            if (explicitNetwork.Mode == NetworkModeChoice.Private)
            {
                throw new CommandException("--create-network cannot be combined with --network-mode private. Private deployments use customer-owned subnets.");
            }

            if (!string.IsNullOrWhiteSpace(explicitNetwork.ResolverSubnetId) || !string.IsNullOrWhiteSpace(explicitNetwork.WebAppSubnetId))
            {
                throw new CommandException("--create-network cannot be combined with --resolver-subnet-id or --webapp-subnet-id.");
            }
        }

        NetworkSelection.ValidateSyntax(explicitNetwork, appSubnetsInPublicMode: provisionsSql);
        if (!string.IsNullOrWhiteSpace(options.ServiceBusNamespaceName))
        {
            NetworkSelection.ValidateServiceBusNamespaceName(options.ServiceBusNamespaceName.Trim());
        }

        // Legacy naming options fail on malformed values before login too.
        _ = ResourceNaming.NormalizePostfix(options.ResourceNamePostFix);
        _ = ResourceNaming.NormalizeFuncStorageAccountName(options.FuncStorageAccountName);
        var explicitEnvironmentSetting = EnvironmentSetting.ParseOption(options.EnvironmentSetting);

        await _az.EnsureLoggedInAsync(cancellationToken).ConfigureAwait(false);

        if (options.CreateResourceGroup)
        {
            var bootstrap = new AzureBootstrapService(_az);
            await bootstrap.EnsureResourceGroupAsync(options.ResourceGroupName, options.Location, cancellationToken).ConfigureAwait(false);
        }

        // Provider registration is subscription-scoped, so an RG-scoped pipeline
        // identity cannot perform it — and nothing in the bicep deploys Event Grid
        // resources (the provider only backs optional storage-hook webhooks).
        // Warn instead of failing the whole deployment.
        var eventGridRegistration = await _az.TryRunAsync(
            RegisterEventGridArguments,
            cancellationToken).ConfigureAwait(false);
        if (!eventGridRegistration.Succeeded)
        {
            CliOutput.WriteLine(
                "Warning: could not register the Microsoft.EventGrid provider (requires subscription-level permission). Pre-register it once per subscription if you plan to use Event Grid storage hooks." +
                $"{Environment.NewLine}{eventGridRegistration.StandardError}".TrimEnd());
        }

        // The recorded setup completes whatever the command line leaves out.
        var resourceGroup = await ResourceGroupTags.ReadAsync(_az, options.ResourceGroupName, cancellationToken).ConfigureAwait(false);
        var stored = NetworkIntent.FromTags(resourceGroup.Tags);
        var (network, serviceBusNamespaceName) = NetworkIntent.Merge(explicitNetwork, options.ServiceBusNamespaceName, stored);
        if (stored is { State: not NetworkState.Public } && explicitNetwork.Mode is null)
        {
            CliOutput.WriteLine($"Using the network setup recorded on '{options.ResourceGroupName}' ({NetworkIntent.ToTagValue(stored.State)}).");
        }

        // Legacy naming: a recorded postfix or storage account fills in a missing option, and a
        // different one fails before anything deploys.
        var resourceNamePostfix = ResourceNaming.ResolvePostfix(options.ResourceNamePostFix, resourceGroup.Tags, options.ResourceGroupName);
        var funcStorageAccountName = ResourceNaming.ResolveFuncStorageAccountName(options.FuncStorageAccountName, resourceGroup.Tags, options.ResourceGroupName);

        var names = NamingConventions.Build(options.SolutionId, options.Environment, serviceBusNamespaceName, resourceNamePostfix, funcStorageAccountName);
        var (existingLocations, resourceNames, existingPlanNames) = await DiscoverExistingResourcesAsync(options.ResourceGroupName, cancellationToken).ConfigureAwait(false);

        // The first postfix decision on a resource group: a postfix (or its absence) that does
        // not match the existing deployment would create a second set next to it.
        if (!resourceGroup.Tags.TryGetValue(ResourceNaming.PostfixTag, out var recordedPostfix) || string.IsNullOrWhiteSpace(recordedPostfix))
        {
            ResourceNaming.GuardAgainstParallelDeployment(names, existingLocations.Keys, options.ResourceGroupName);
        }

        // Resolved once, before anything is recorded or deployed, and reused by every deployment
        // of this run, so both templates and both SQL passes agree on it.
        var inResourceList = resourceNames?.Contains(names.WebAppName);
        var liveEnvironment = await LiveEnvironment.ReadAsync(_az, resourceGroup.Id, options.ResourceGroupName, names.WebAppName, inResourceList, cancellationToken).ConfigureAwait(false);

        // The template preserves settings of an existing site only when it is told of one. A resource
        // list that does not show the site is no proof here: permissions can shorten it.
        if (liveEnvironment.SiteExists is null && inResourceList != true)
        {
            throw new CommandException(
                $"Could not establish whether the WebApp exists, so nothing was deployed: {liveEnvironment.Problem}. " +
                $"Deploying an existing WebApp as a new one would drop its sign-in settings, so {EnvironmentSetting.Option} does not replace this check. Fix that and rerun.");
        }

        var webAppExists = liveEnvironment.SiteExists ?? true;
        var environmentSetting = EnvironmentSetting.Resolve(
            explicitEnvironmentSetting,
            names.Environment,
            liveEnvironment,
            new EnvironmentAlertImpact(
                options.Monitor?.Alerts,
                Notifies: options.Monitor?.ActionGroupId is not null || options.Monitor?.AlertEmail is not null,
                ExternalSql: options.StorageProvider == StorageProviderChoice.SqlServer && options.SqlMode == SqlProvisioningMode.External));
        foreach (var line in environmentSetting.Report)
        {
            CliOutput.WriteLine(line);
        }

        var planDiscovery = await DiscoverExistingPlansAsync(options.ResourceGroupName, cancellationToken).ConfigureAwait(false);

        // An existing deployment pins its plan choices (like the location pins):
        // EP <-> Flex cannot convert in place, and re-runs must not silently
        // rescale the management plan. Explicit CLI flags still win.
        planDiscovery.Plans.TryGetValue(names.CoreAppServicePlanName, out var existingCorePlan);
        planDiscovery.Plans.TryGetValue(names.ManagementAppServicePlanName, out var existingManagementPlan);

        if (options.ResolverPlan is null
            && existingPlanNames.Contains(names.CoreAppServicePlanName)
            && string.IsNullOrWhiteSpace(existingCorePlan?.Tier))
        {
            var reason = DescribePlanLookupFailure(planDiscovery, names.CoreAppServicePlanName, "plan tier");
            throw new CommandException(
                $"Could not read the plan tier of existing core App Service Plan '{names.CoreAppServicePlanName}', so nothing was deployed: {reason}. " +
                "Fix that and rerun, or pass --resolver-plan <ElasticPremium|FlexConsumption> to state it.");
        }

        var resolverPlan = PlanSelection.ResolveResolverPlan(options.ResolverPlan, existingCorePlan?.Tier);
        if (options.ResolverPlan is null && existingCorePlan is not null)
        {
            CliOutput.WriteLine($"Pinning resolver plan to the existing '{names.CoreAppServicePlanName}' plan type ({resolverPlan}).");
        }

        if (string.IsNullOrWhiteSpace(options.ManagementPlanSku)
            && existingPlanNames.Contains(names.ManagementAppServicePlanName)
            && string.IsNullOrWhiteSpace(existingManagementPlan?.SkuName))
        {
            var reason = DescribePlanLookupFailure(planDiscovery, names.ManagementAppServicePlanName, "SKU");
            throw new CommandException(
                $"Could not read the SKU of existing management App Service Plan '{names.ManagementAppServicePlanName}', so nothing was deployed: {reason}. " +
                "Deploying without it could resize the plan to the default SKU. Fix that and rerun, or pass --management-plan-sku <SKU> to state it.");
        }

        var managementPlanSku = PlanSelection.ResolveManagementPlanSku(options.ManagementPlanSku, existingManagementPlan?.SkuName, names.Environment);
        if (string.IsNullOrWhiteSpace(options.ManagementPlanSku) && existingManagementPlan is not null)
        {
            CliOutput.WriteLine($"Pinning management plan SKU to the existing '{names.ManagementAppServicePlanName}' SKU ({managementPlanSku}).");
        }

        // Checked once the plan is known: a new Elastic Premium Resolver derives its content
        // share name from the app name. Still before anything is recorded or deployed.
        ResourceNaming.ValidateDerivedNames(
            names,
            serviceBusNamespaceName,
            options.SqlServerName,
            new ResourceNaming.DerivedNameScope(
                UsesCosmos: options.StorageProvider == StorageProviderChoice.Cosmos,
                ProvisionsSqlServer: options.StorageProvider == StorageProviderChoice.SqlServer && options.SqlMode == SqlProvisioningMode.Provision,
                CreatesResolverContentShare: resolverPlan == ResolverPlanChoice.ElasticPremium && !existingLocations.ContainsKey(names.ResolverFunctionAppName)));
        var keyVault = KeyVaultSelection.ResolveVaultName(options.KeyVault ?? KeyVaultDeployment.None, names);
        options = options with { KeyVault = keyVault };
        if (resourceNamePostfix is not null)
        {
            CliOutput.WriteLine(ResourceNaming.DescribePostfix(names, PostfixedNames(options, names, serviceBusNamespaceName)));
        }

        // The existing namespace decides the Service Bus tier (Azure cannot convert Standard
        // to Premium in place) and guards against silently reopening a private deployment.
        var existingServiceBus = await DiscoverServiceBusAsync(options.ResourceGroupName, names.ServiceBusNamespace, cancellationToken).ConfigureAwait(false);
        var networkMode = NetworkSelection.ResolveNetworkMode(
            network.Mode,
            explicitlyRequested: explicitNetwork.Mode is not null,
            network.AllowPublicAccess,
            existingServiceBus,
            names.ServiceBusNamespace);
        network = network with { Mode = networkMode };

        // A provisioned SQL server in public mode admits only the apps' subnets.
        // Subnets not given now come from the record, including a private one
        // the deployment is leaving.
        if (options.CreateNetwork && networkMode == NetworkModeChoice.Private)
        {
            throw new CommandException("--create-network cannot be used on a private deployment. Private deployments use customer-owned subnets.");
        }

        var publicSqlNetwork = provisionsSql && networkMode == NetworkModeChoice.Public;
        // With --create-network the starter network supplies the subnets, below. Reading back the
        // recorded ones here would present them as explicit subnet options, which --create-network
        // refuses. Recorded subnets that are not the starter network's are the customer's, and the
        // starter network must not replace them.
        var recordedSubnets = NetworkIntent.RecordedAppSubnets(resourceGroup.Tags);
        if (publicSqlNetwork && options.CreateNetwork)
        {
            RefuseToReplaceRecordedSubnets(recordedSubnets, resourceGroup.Id, options, names);
        }
        else if (publicSqlNetwork)
        {
            network = network with
            {
                ResolverSubnetId = network.ResolverSubnetId ?? stored?.Network.ResolverSubnetId,
                WebAppSubnetId = network.WebAppSubnetId ?? stored?.Network.WebAppSubnetId,
            };
        }

        // When --create-network is requested, the two public-SQL subnets are deployed below
        // only after every preflight check (transitions, SQL credentials, plan SKU) has passed.
        NetworkSelection.ValidateOptions(network, appSubnetsInPublicMode: provisionsSql && !options.CreateNetwork);

        var isPrivate = networkMode == NetworkModeChoice.Private;
        var (serviceBusSku, serviceBusCapacity) = NetworkSelection.ResolveServiceBusSku(isPrivate, existingServiceBus, options.ServiceBusCapacity, names.ServiceBusNamespace);

        var deploymentExists = existingServiceBus is not null
            || existingLocations.ContainsKey(names.ResolverFunctionAppName)
            || existingLocations.ContainsKey(names.WebAppName);
        var currentState = NetworkIntent.CurrentState(stored, existingServiceBus);
        var targetState = NetworkIntent.TargetState(networkMode, network.AllowPublicAccess);
        NetworkIntent.ValidateTransition(currentState, targetState, deploymentExists, network.SkipTransition);

        // The SQL server's state decides the stages of this run. Read strictly,
        // before anything is recorded or deployed.
        var sqlServerName = EffectiveSqlServerName(options, names);
        SqlServerState? sqlState = null;
        SqlDatabaseSizePlan? sqlDatabaseSize = null;
        if (provisionsSql)
        {
            sqlState = await SqlServerState.ReadAsync(_az, options.ResourceGroupName, sqlServerName, resourceGroup.Tags, cancellationToken).ConfigureAwait(false);
            if (sqlState.AcceptsSqlLogins && (string.IsNullOrWhiteSpace(options.SqlAdminLogin) || string.IsNullOrWhiteSpace(options.SqlAdminPassword)))
            {
                throw new CommandException(
                    $"--sql-admin-login and environment variable '{DeploymentSecrets.SqlAdminPasswordEnvironmentVariable}' are required when --sql-mode is 'provision'.");
            }

            if (options.SqlEntraOnly && sqlState.Exists && !sqlState.TaggedManagedIdentity)
            {
                throw new CommandException(
                    $"--sql-entra-only turns SQL authentication off on '{sqlServerName}', which is safe only once the apps sign in with managed identity. " +
                    "This deployment has not finished that move yet: run once without --sql-entra-only first, then rerun with it.");
            }

            var databaseState = sqlState.Exists
                ? await SqlDatabaseSize.ReadDatabaseStateAsync(_az, options.ResourceGroupName, sqlServerName, SqlDatabaseName, cancellationToken).ConfigureAwait(false)
                : new SqlDatabaseState(Exists: false, CurrentServiceObjective: null);
            sqlDatabaseSize = SqlDatabaseSize.Resolve(SqlDatabaseName, sqlServerName, databaseState, requestedSqlSku);
            SqlDatabaseSize.EnsureCoreTemplateSupports(_context.CoreBicepPath, sqlDatabaseSize);
        }

        // Pass 2 locks everything, so this is the last chance to stop: the endpoints exist
        // from pass 1, and a runner that does not resolve them now would lock itself out of
        // the topology and app deployment steps that follow.
        if (currentState == NetworkState.PrivateTransition && targetState == NetworkState.Private)
        {
            await PrivateNetworkPreflight.RunAsync(
                _dnsCheck,
                options.ResourceGroupName,
                new[]
                {
                    PrivateEndpointNames.ServiceBus(names.ServiceBusNamespace),
                    PrivateEndpointNames.Site(names.ResolverFunctionAppName),
                    PrivateEndpointNames.Site(names.WebAppName),
                },
                options.DnsWait,
                failOnMismatch: true,
                "turning public access off",
                cancellationToken).ConfigureAwait(false);
        }
        if (existingServiceBus is { IsPremium: true } && !isPrivate)
        {
            CliOutput.WriteLine($"Keeping the existing Premium Service Bus namespace '{names.ServiceBusNamespace}' ({serviceBusCapacity} messaging unit(s)).");
        }

        ResolvedNetwork? privateNetwork = null;
        if (isPrivate)
        {
            NetworkSelection.ValidateManagementPlanSku(managementPlanSku);
            privateNetwork = await ResolvePrivateNetworkAsync(options, network, names, resolverPlan, existingLocations, resourceGroup.Location, cancellationToken).ConfigureAwait(false);
            options = options with { KeyVault = await EnsureKeyVaultZoneAsync(options.KeyVault!, privateNetwork, cancellationToken).ConfigureAwait(false) };
            CliOutput.WriteLine(network.AllowPublicAccess
                ? "Network mode: private-transition (private endpoints and VNet integration; public access stays on)."
                : "Network mode: private (public network access off).");
        }

        AppSubnets? publicSqlSubnets = null;
        if (publicSqlNetwork)
        {
            NetworkSelection.ValidateManagementPlanSku(managementPlanSku);
            var sqlLocation = sqlState?.Location
                ?? LocationOf(existingLocations, sqlServerName)
                ?? options.Location
                ?? resourceGroup.Location;
            if (options.CreateNetwork)
            {
                // A recorded pair is the starter network's own (checked above). Its template declares
                // the whole network, so deploying it again could undo what was added since.
                if (recordedSubnets is ({ } recordedResolverSubnetId, { } recordedWebAppSubnetId))
                {
                    await CheckStarterNetworkRangeAsync(options.VnetAddressPrefix, NetworkSelection.VnetIdOf(recordedResolverSubnetId), names, cancellationToken).ConfigureAwait(false);
                    CliOutput.WriteLine($"Using the starter network '{StarterVnetName(names)}' from an earlier run; it is not deployed again, so changes made to it stay.");
                    network = network with
                    {
                        ResolverSubnetId = recordedResolverSubnetId,
                        WebAppSubnetId = recordedWebAppSubnetId,
                    };
                }
                else
                {
                    var starterLocation = LocationOf(existingLocations, names.ResolverFunctionAppName)
                        ?? LocationOf(existingLocations, names.WebAppName)
                        ?? sqlLocation;
                    var (createdResolverSubnetId, createdWebAppSubnetId) = await DeployStarterNetworkAsync(
                        options,
                        names,
                        resolverPlan,
                        starterLocation,
                        cancellationToken).ConfigureAwait(false);

                    network = network with
                    {
                        ResolverSubnetId = createdResolverSubnetId,
                        WebAppSubnetId = createdWebAppSubnetId,
                    };
                }

                NetworkSelection.ValidateOptions(network, appSubnetsInPublicMode: true);
            }

            publicSqlSubnets = await ResolvePublicSqlSubnetsAsync(options, network, names, resolverPlan, existingLocations, resourceGroup.Location, sqlLocation, cancellationToken).ConfigureAwait(false);
            CliOutput.WriteLine("Network mode: public. The SQL server admits only the Resolver's and the WebApp's subnets.");
        }

        // The administrator is decided before anything changes: a token that cannot be read
        // stops the run here.
        var sqlAdmin = sqlState is null
            ? null
            : await SqlEntraAdministrator.ResolveAsync(_az, options.SqlEntraAdmin, sqlState, cancellationToken).ConfigureAwait(false);

        var serviceBus = new ServiceBusDeployment(serviceBusSku, serviceBusCapacity, serviceBusNamespaceName);

        // A reused storage account keeps its SKU and kind; an unusable kind fails here, before
        // anything is recorded or deployed.
        var funcStorage = funcStorageAccountName is null
            ? null
            : new FuncStorageDeployment(
                funcStorageAccountName,
                await DiscoverFuncStorageAccountAsync(options.ResourceGroupName, funcStorageAccountName, cancellationToken).ConfigureAwait(false));

        // Azure Monitor (production hardening part 1): an existing Application Insights component
        // keeps its workspace and an existing NimBus workspace keeps its retention and pricing
        // tier. Read before anything is recorded or deployed: a guess could move telemetry or
        // shorten retention, and neither can be undone.
        var monitor = await ResolveMonitorAsync(options, names, existingLocations, resourceGroup.Id, cancellationToken).ConfigureAwait(false);

        // Private mode left a reused account at Deny with no bypass. Keeping that while the
        // cleanup removes the private endpoints and VNet integration would cut the Resolver
        // off from its storage, so leaving private reopens the firewall (its rules are kept).
        var leavesPrivate = targetState != NetworkState.Private
            && (currentState == NetworkState.Private || NetworkIntent.NeedsCleanup(stored, targetState));
        if (leavesPrivate && funcStorage?.Existing is { NetworkAcls: { } lockedAcls } reused)
        {
            CliOutput.WriteLine($"Reopening the firewall of the storage account '{funcStorage.Name}' (default action Allow, Azure services bypass) as the deployment leaves private mode.");
            funcStorage = funcStorage with { Existing = reused with { NetworkAcls = ReopenNetworkAcls(lockedAcls) } };
        }

        // Record the intent before deploying: an interrupted run then converges on the next
        // one, and a validation failure above never records a setup that cannot deploy. A
        // deployment that never used private mode or a namespace override gets no tags.
        // Leaving private mode records a pending cleanup with the intent, so an interrupted
        // cleanup still runs on the next deployment; it is cleared only once it finishes.
        var needsCleanup = NetworkIntent.NeedsCleanup(stored, targetState);
        if (stored is not null || isPrivate || publicSqlNetwork || !string.IsNullOrWhiteSpace(serviceBusNamespaceName))
        {
            var desired = new Dictionary<string, string>(NetworkIntent.ToTags(network, serviceBusNamespaceName), StringComparer.OrdinalIgnoreCase);
            if (needsCleanup)
            {
                desired[NetworkIntent.CleanupPendingTag] = NetworkIntent.CleanupPendingValue;
            }

            await RecordNetworkIntentAsync(resourceGroup, desired, cancellationToken).ConfigureAwait(false);
        }

        await RecordResourceNamesAsync(resourceGroup, resourceNamePostfix, funcStorageAccountName, cancellationToken).ConfigureAwait(false);

        var userStep = new SqlUserStep(_az, _sql, _time);
        if (sqlState is { Exists: true } && targetState != NetworkState.Private)
        {
            await userStep.DeleteStaleFirewallRulesAsync(options.ResourceGroupName, sqlServerName, cancellationToken).ConfigureAwait(false);
        }

        // The stages: an existing password server keeps the password string
        // until both users are verified, then moves in a second pass; every other state makes
        // one managed-identity pass. The user step always follows the first pass.
        var passes = sqlState is null
            ? new[] { SqlAppAuth.Password }
            : sqlState.NeedsPasswordPass
                ? new[] { SqlAppAuth.Password, SqlAppAuth.ManagedIdentity }
                : new[] { SqlAppAuth.ManagedIdentity };
        var sql = sqlState is null || sqlAdmin is null || sqlDatabaseSize is null
            ? null
            : new SqlDeployment(sqlAdmin, EntraOnly: !sqlState.AcceptsSqlLogins, SendCredentials: sqlState.AcceptsSqlLogins, publicSqlSubnets, sqlDatabaseSize);

        if (sql?.DatabaseSize.BeforeDeployMessage is { } databaseSizeMessage)
        {
            CliOutput.WriteLine(databaseSizeMessage);
        }

        WebAppInputs? webAppInputs = null;
        for (var pass = 0; pass < passes.Length; pass++)
        {
            var sqlAppAuth = passes[pass];
            if (sql is not null)
            {
                CliOutput.WriteLine(sqlAppAuth == SqlAppAuth.Password
                    ? "SQL: the apps keep the password connection string until their database users are verified."
                    : "SQL: the apps sign in with their managed identities.");
            }

            CliOutput.WriteLine("Deploying core infrastructure...");
            await DeployCoreInfrastructureAsync(options, names, environmentSetting, resolverPlan, managementPlanSku, existingLocations, serviceBus, privateNetwork, funcStorage, monitor, sql, sqlAppAuth, cancellationToken).ConfigureAwait(false);

            // The template stops declaring the allow-all-Azure rule once a server is private, but
            // an incremental deployment does not delete it.
            if (pass == 0 && targetState == NetworkState.Private && provisionsSql)
            {
                await DeleteSqlAllowAzureRuleAsync(options.ResourceGroupName, sqlServerName, cancellationToken).ConfigureAwait(false);
            }

            webAppInputs ??= await ReadWebAppInputsAsync(options, names, cancellationToken).ConfigureAwait(false);

            CliOutput.WriteLine("Deploying web app infrastructure...");
            await DeployWebAppInfrastructureAsync(
                options,
                names,
                environmentSetting,
                webAppExists,
                webAppInputs,
                ResolveSqlConnectionString(options, names, sqlAppAuth),
                PlanSelection.SupportsAlwaysOn(managementPlanSku),
                existingLocations,
                serviceBus,
                privateNetwork,
                monitor,
                sql is null ? null : sqlAppAuth,
                publicSqlSubnets,
                cancellationToken).ConfigureAwait(false);

            if (pass == 0 && sql is not null)
            {
                await RunSqlUserStepAsync(options, names, resourceGroup, sqlServerName, targetState, userStep, cancellationToken).ConfigureAwait(false);
            }
        }

        // On a first deployment, or the run that moves secrets into the vault, the apps restart
        // with their new Key Vault references while the role assignment that lets them read the
        // vault may still be propagating; an unresolved reference leaves the literal reference
        // string in the setting until App Service fetches it again.
        if (options.KeyVault!.UsesVault)
        {
            await EnsureKeyVaultReferencesResolveAsync(
                resourceGroup.Id,
                new[] { names.ResolverFunctionAppName, names.WebAppName },
                cancellationToken).ConfigureAwait(false);
        }

        // Written only after the user step verified both users, so an interrupted move
        // repeats from its first stage on the next run.
        if (sqlState is { TaggedManagedIdentity: false })
        {
            await _az.EnsureSuccessAsync(
                TagUpdateArguments(resourceGroup.Id, "Merge", new Dictionary<string, string> { [SqlServerState.AuthTag] = SqlServerState.ManagedIdentityTagValue }),
                cancellationToken,
                $"The apps now sign in to SQL with managed identity, but the {SqlServerState.AuthTag} tag could not be written to the resource group. " +
                "The next run repeats the (idempotent) move; allow the tag to end that.").ConfigureAwait(false);
        }

        // Leaving private mode: both deployments above reopened public access while the
        // private endpoints and VNet integration still existed, so clients kept working on
        // either path. Only now is the private network taken down. Runs on
        // every public deployment that has a record, so an interrupted cleanup continues.
        if (needsCleanup)
        {
            await new PrivateNetworkCleanup(_az).RunAsync(
                options.ResourceGroupName,
                PrivateNetworkCleanup.OwnerValue(names),
                names,
                stored!.Network.DnsMode,
                cancellationToken,
                keepVnetIntegration: publicSqlNetwork).ConfigureAwait(false);

            await _az.EnsureSuccessAsync(
                TagUpdateArguments(
                    resourceGroup.Id,
                    "Delete",
                    new Dictionary<string, string> { [NetworkIntent.CleanupPendingTag] = NetworkIntent.CleanupPendingValue }),
                cancellationToken,
                "The private network cleanup finished, but its pending marker could not be removed from the resource group. The next public deployment repeats the (now empty) cleanup.").ConfigureAwait(false);
        }

        if (sqlState is { Exists: true })
        {
            await FinishSqlNetworkPathAsync(options.ResourceGroupName, sqlServerName, names, targetState, publicSqlSubnets, cancellationToken).ConfigureAwait(false);
        }

        if (sqlState is not null)
        {
            if (options.SqlEntraOnly && sqlState.Exists && sqlState.AcceptsSqlLogins)
            {
                CliOutput.WriteLine($"Turning SQL authentication off on '{sqlServerName}' (--sql-entra-only).");
                await _az.EnsureSuccessAsync(
                    new[] { "sql", "server", "ad-only-auth", "enable", "--resource-group", options.ResourceGroupName, "--name", sqlServerName },
                    cancellationToken,
                    $"Could not turn SQL authentication off on '{sqlServerName}'. The apps already use managed identity; rerun with --sql-entra-only.").ConfigureAwait(false);
            }
            else if (sqlState.AcceptsSqlLogins)
            {
                CliOutput.WriteLine(
                    $"Notice: '{sqlServerName}' still accepts SQL logins (the admin login and password). The apps no longer need them: " +
                    "rerun with --sql-entra-only to turn SQL authentication off.");
            }
        }

        if (sql?.DatabaseSize.ResizeToSku is { } targetSqlSku)
        {
            if (sql.DatabaseSize.BeforeResizeMessage is { } resizeMessage)
            {
                CliOutput.WriteLine(resizeMessage);
            }

            var inspectCommand = $"az sql db show --resource-group {options.ResourceGroupName} --server {sqlServerName} --name {SqlDatabaseName} --query currentServiceObjectiveName --output tsv";
            await _az.EnsureSuccessAsync(
                new[]
                {
                    "sql", "db", "update",
                    "--resource-group", options.ResourceGroupName,
                    "--server", sqlServerName,
                    "--name", SqlDatabaseName,
                    "--service-objective", targetSqlSku,
                },
                cancellationToken,
                $"Infrastructure deployment succeeded, but changing the size of SQL database '{SqlDatabaseName}' on '{sqlServerName}' from {sql.DatabaseSize.FromServiceObjective} to {targetSqlSku} failed and the database size could not be confirmed. " +
                $"Check the current size with: {inspectCommand}").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The user step and its network path. In the private state nb runs
    /// in-network: the SQL private endpoint must resolve first, and no firewall rule is added.
    /// </summary>
    private async Task RunSqlUserStepAsync(
        InfrastructureOptions options,
        DeploymentNames names,
        ResourceGroupInfo resourceGroup,
        string sqlServerName,
        NetworkState targetState,
        SqlUserStep userStep,
        CancellationToken cancellationToken)
    {
        if (targetState == NetworkState.Private)
        {
            await PrivateNetworkPreflight.RunAsync(
                _dnsCheck,
                options.ResourceGroupName,
                new[] { PrivateEndpointNames.SqlServer(sqlServerName) },
                options.DnsWait,
                failOnMismatch: true,
                "creating the database users",
                cancellationToken).ConfigureAwait(false);
        }

        var sitesPrefix = $"{resourceGroup.Id}/providers/Microsoft.Web/sites/";
        await userStep.RunAsync(
            options.ResourceGroupName,
            sqlServerName,
            new SqlConnectionTarget($"{sqlServerName}.database.windows.net", SqlDatabaseName),
            new[]
            {
                new SqlAppIdentity(names.ResolverFunctionAppName, sitesPrefix + names.ResolverFunctionAppName),
                new SqlAppIdentity(names.WebAppName, sitesPrefix + names.WebAppName),
            },
            allowTemporaryFirewallRule: targetState != NetworkState.Private,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The allow-all-Azure rule on an existing server. Public state: deleted
    /// once both apps are on their subnets and both virtual network rules are Ready, else left
    /// in place and the run fails naming what is missing. Private-transition: left until the
    /// switch to private, with a notice. Private: already deleted after the core deployment.
    /// </summary>
    private async Task FinishSqlNetworkPathAsync(
        string resourceGroupName,
        string serverName,
        DeploymentNames names,
        NetworkState targetState,
        AppSubnets? subnets,
        CancellationToken cancellationToken)
    {
        if (targetState == NetworkState.Private || !await SqlAllowAzureRuleExistsAsync(resourceGroupName, serverName, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (targetState == NetworkState.PrivateTransition || subnets is null)
        {
            CliOutput.WriteLine(
                $"Notice: the '{AllowAllAzureRuleName}' firewall rule is still on '{serverName}' and admits every Azure tenant. " +
                "It is deleted on the switch to --network-mode private.");
            return;
        }

        var missing = new List<string>();
        await CheckSiteSubnetAsync("functionapp", resourceGroupName, names.ResolverFunctionAppName, subnets.ResolverSubnetId, missing, cancellationToken).ConfigureAwait(false);
        await CheckSiteSubnetAsync("webapp", resourceGroupName, names.WebAppName, subnets.WebAppSubnetId, missing, cancellationToken).ConfigureAwait(false);

        var rules = await _az.TryRunAsync(
            new[]
            {
                "sql", "server", "vnet-rule", "list",
                "--resource-group", resourceGroupName,
                "--server", serverName,
                "--query", "[].{subnet:virtualNetworkSubnetId, state:state}",
                "--output", "json",
            },
            cancellationToken).ConfigureAwait(false);
        var ruleStates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (rules.Succeeded)
        {
            try
            {
                using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(rules.StandardOutput) ? "[]" : rules.StandardOutput);
                if (document.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var rule in document.RootElement.EnumerateArray())
                    {
                        if (rule.TryGetProperty("subnet", out var subnet) && subnet.ValueKind == JsonValueKind.String)
                        {
                            ruleStates[subnet.GetString()!] = rule.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String ? state.GetString()! : "unknown";
                        }
                    }
                }
            }
            catch (JsonException)
            {
                missing.Add("the server's virtual network rules could not be read");
            }
        }
        else
        {
            missing.Add($"the server's virtual network rules could not be read ({rules.StandardError.Trim()})");
        }

        foreach (var subnetId in new[] { subnets.ResolverSubnetId, subnets.WebAppSubnetId })
        {
            if (!ruleStates.TryGetValue(subnetId, out var state))
            {
                missing.Add($"no virtual network rule admits '{subnetId}'");
            }
            else if (!string.Equals(state, "Ready", StringComparison.OrdinalIgnoreCase))
            {
                missing.Add($"the virtual network rule for '{subnetId}' is {state}, not Ready");
            }
        }

        if (missing.Count > 0)
        {
            throw new CommandException(
                $"The '{AllowAllAzureRuleName}' firewall rule stays on '{serverName}' until the apps reach the server through their subnets: " +
                $"{string.Join("; ", missing)}. Rerun the same command once that is fixed.");
        }

        CliOutput.WriteLine($"Deleting the '{AllowAllAzureRuleName}' firewall rule from '{serverName}': both apps now reach it through their subnets.");
        await _az.EnsureSuccessAsync(
            new[] { "sql", "server", "firewall-rule", "delete", "--resource-group", resourceGroupName, "--server", serverName, "--name", AllowAllAzureRuleName },
            cancellationToken,
            $"Could not delete the '{AllowAllAzureRuleName}' firewall rule from '{serverName}'. Rerun the same command, or delete it manually.").ConfigureAwait(false);
    }

    private async Task CheckSiteSubnetAsync(string appKind, string resourceGroupName, string appName, string expectedSubnetId, List<string> missing, CancellationToken cancellationToken)
    {
        // az answers 'functionapp show' for a Flex Consumption app with the site as ARM returns it,
        // its fields under 'properties'; for other apps the fields are at the top level.
        var result = await _az.TryRunAsync(
            new[] { appKind, "show", "--resource-group", resourceGroupName, "--name", appName, "--query", "properties.virtualNetworkSubnetId || virtualNetworkSubnetId", "--output", "tsv" },
            cancellationToken).ConfigureAwait(false);
        var actual = result.Succeeded ? result.StandardOutput.Trim() : string.Empty;
        if (!string.Equals(actual, expectedSubnetId, StringComparison.OrdinalIgnoreCase))
        {
            missing.Add($"'{appName}' is not integrated with '{expectedSubnetId}'{(actual.Length > 0 && !actual.StartsWith('[') ? $" (it uses '{actual}')" : string.Empty)}");
        }
    }

    private async Task<bool> SqlAllowAzureRuleExistsAsync(string resourceGroupName, string serverName, CancellationToken cancellationToken)
    {
        var existing = await _az.TryRunAsync(
            new[] { "sql", "server", "firewall-rule", "show", "--resource-group", resourceGroupName, "--server", serverName, "--name", AllowAllAzureRuleName, "--output", "json" },
            cancellationToken).ConfigureAwait(false);
        if (!existing.Succeeded)
        {
            // Only a confirmed "not found" means the rule is gone. Any other failure
            // (authorization, a transient error) must not read as absent, or the run would
            // report success while the rule still admits every Azure tenant.
            if (IsResourceNotFound(existing.StandardError))
            {
                return false;
            }

            throw new CommandException(
                $"Could not read the '{AllowAllAzureRuleName}' firewall rule of '{serverName}', so the run cannot tell whether it still admits every Azure tenant. " +
                $"Rerun the same command once this is fixed.{Environment.NewLine}{existing.StandardError}".TrimEnd());
        }

        return !string.IsNullOrWhiteSpace(existing.StandardOutput) && !existing.StandardOutput.TrimStart().StartsWith('[');
    }

    /// <summary>
    /// True when az reports that the resource (or its parent) does not exist, as opposed to an
    /// authorization or transient failure. Matches ParentResourceNotFound too.
    /// </summary>
    private static bool IsResourceNotFound(string standardError) =>
        standardError.Contains("ResourceNotFound", StringComparison.OrdinalIgnoreCase);

    /// <summary>The inputs of the WebApp deployment read from the core deployment's resources.</summary>
    private async Task<WebAppInputs> ReadWebAppInputsAsync(InfrastructureOptions options, DeploymentNames names, CancellationToken cancellationToken)
    {
        CliOutput.WriteLine("Preparing web app infrastructure inputs...");
        await _az.EnsureExtensionAsync("application-insights", cancellationToken).ConfigureAwait(false);

        // No Application Insights API key: the query API stopped accepting them on 2026-03-31.
        // The WebApp queries with its managed identity, which deploy.webapp.bicep grants Reader
        // on the component.
        var cosmosAccountEndpoint = options.StorageProvider == StorageProviderChoice.Cosmos
            ? await GetCosmosAccountEndpointAsync(options.ResourceGroupName, names.CosmosAccountName, cancellationToken).ConfigureAwait(false)
            : string.Empty;
        var appInsightsAppId = await _az.CaptureValueAsync(
            new[]
            {
                "monitor", "app-insights", "component", "show",
                "--app", names.AppInsightsName,
                "--resource-group", options.ResourceGroupName,
                "--query", "appId",
                "--output", "tsv",
            },
            cancellationToken,
            $"Failed to read Application Insights app id for '{names.AppInsightsName}'.").ConfigureAwait(false);

        return new WebAppInputs(appInsightsAppId, cosmosAccountEndpoint, GetServiceBusFullyQualifiedNamespace(names.ServiceBusNamespace));
    }

    private async Task DeleteSqlAllowAzureRuleAsync(string resourceGroupName, string serverName, CancellationToken cancellationToken)
    {
        const string ruleName = AllowAllAzureRuleName;
        if (!await SqlAllowAzureRuleExistsAsync(resourceGroupName, serverName, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        CliOutput.WriteLine($"Deleting the '{ruleName}' firewall rule from '{serverName}': it admits every Azure tenant and has no place on a private server.");
        await _az.EnsureSuccessAsync(
            new[] { "sql", "server", "firewall-rule", "delete", "--resource-group", resourceGroupName, "--server", serverName, "--name", ruleName },
            cancellationToken,
            $"Could not delete the '{ruleName}' firewall rule from '{serverName}'. Public access is already off; delete the rule manually.").ConfigureAwait(false);
    }

    /// <summary>
    /// The location pins of the resources in the group, the names of all of them (null when the
    /// list could not be read in full), and the names of existing App Service Plans
    /// (<c>Microsoft.Web/serverfarms</c>).
    /// </summary>
    private async Task<(Dictionary<string, string> Locations, HashSet<string>? Names, HashSet<string> PlanNames)> DiscoverExistingResourcesAsync(string resourceGroupName, CancellationToken cancellationToken)
    {
        var locations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var planNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = await _az.TryRunAsync(
            new[]
            {
                "resource", "list",
                "--resource-group", resourceGroupName,
                // Unlike '[].{..}', map keeps a null record, which marks the list as incomplete.
                "--query", "map(&{name:name, location:location, type:type}, @)",
                "--output", "json",
            },
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return (locations, null, planNames);
        }

        var complete = true;
        try
        {
            using var doc = JsonDocument.Parse(result.StandardOutput, LiveEnvironment.UniqueProperties);
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                var name = LiveEnvironment.StringOf(element, "name");
                if (string.IsNullOrWhiteSpace(name))
                {
                    complete = false;
                    continue;
                }

                // A name with an invisible or look-alike character must not pass for another resource.
                complete &= name == name.Trim() && name.All(ch => char.IsAscii(ch) && !char.IsControl(ch));
                names.Add(name);
                if (string.Equals(LiveEnvironment.StringOf(element, "type"), "Microsoft.Web/serverfarms", StringComparison.OrdinalIgnoreCase))
                {
                    planNames.Add(name);
                }

                var location = LiveEnvironment.StringOf(element, "location");
                if (!string.IsNullOrWhiteSpace(location))
                {
                    locations[name] = location;
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Not the expected list: proceed with the pins read so far.
            complete = false;
        }

        return (locations, complete ? names : null, planNames);
    }

    private async Task<PlanDiscoveryResult> DiscoverExistingPlansAsync(string resourceGroupName, CancellationToken cancellationToken)
    {
        // The generic `az resource list` does not reliably populate sku, so ask the
        // Web resource provider directly; one call covers both NimBus plans.
        var plans = new Dictionary<string, ExistingAppServicePlan>(StringComparer.OrdinalIgnoreCase);
        var subject = $"the App Service plans in '{resourceGroupName}'";
        var result = await _az.TryRunAsync(
            new[]
            {
                "appservice", "plan", "list",
                "--resource-group", resourceGroupName,
                "--query", "map(&{name:name, skuName:sku.name, tier:sku.tier}, @)",
                "--output", "json",
            },
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return new PlanDiscoveryResult(plans, LiveEnvironment.FailureOf(result, subject));
        }

        if (string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return new PlanDiscoveryResult(plans, LiveEnvironment.UnexpectedAnswer(subject));
        }

        try
        {
            using var doc = JsonDocument.Parse(result.StandardOutput);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return new PlanDiscoveryResult(plans, LiveEnvironment.UnexpectedAnswer(subject));
            }

            foreach (var element in doc.RootElement.EnumerateArray())
            {
                // Unrelated broken or nameless entries never fail valid target plans.
                var name = LiveEnvironment.StringOf(element, "name");
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var skuName = LiveEnvironment.StringOf(element, "skuName")?.Trim() ?? string.Empty;
                var tier = LiveEnvironment.StringOf(element, "tier")?.Trim() ?? string.Empty;
                plans[name] = new ExistingAppServicePlan(skuName, tier);
            }

            return new PlanDiscoveryResult(plans, Problem: null);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return new PlanDiscoveryResult(plans, LiveEnvironment.UnexpectedAnswer(subject));
        }
    }

    private static string DescribePlanLookupFailure(PlanDiscoveryResult discovery, string planName, string property) =>
        discovery.Problem is not null ? discovery.Problem
        : !discovery.Plans.ContainsKey(planName) ? $"'{planName}' was not returned by 'az appservice plan list'"
        : $"'{planName}' had no {property} in the answer";

    private static void AddPinnedLocation(List<string> arguments, Dictionary<string, string> existingLocations, string resourceName, string bicepParamName, List<(string Name, string Location)> pinned)
    {
        if (existingLocations.TryGetValue(resourceName, out var location) && !string.IsNullOrWhiteSpace(location))
        {
            arguments.Add($"{bicepParamName}={location}");
            pinned.Add((resourceName, location));
        }
    }

    private static string ResolveSqlConnectionString(InfrastructureOptions options, DeploymentNames names, SqlAppAuth sqlAppAuth)
    {
        if (options.StorageProvider != StorageProviderChoice.SqlServer) return string.Empty;
        if (options.SqlMode == SqlProvisioningMode.External)
        {
            return options.SqlConnectionString ?? string.Empty;
        }

        var sqlServerName = EffectiveSqlServerName(options, names);

        // No user id and no password: the app signs in as its own managed identity.
        if (sqlAppAuth == SqlAppAuth.ManagedIdentity)
        {
            return $"Server=tcp:{sqlServerName}.database.windows.net,1433;Initial Catalog={SqlDatabaseName};Authentication=Active Directory Managed Identity;Encrypt=true;";
        }

        var builder = new DbConnectionStringBuilder
        {
            ["Server"] = $"tcp:{sqlServerName}.database.windows.net,1433",
            ["Initial Catalog"] = SqlDatabaseName,
            ["User ID"] = options.SqlAdminLogin ?? string.Empty,
            ["Password"] = options.SqlAdminPassword ?? string.Empty,
            ["Encrypt"] = true,
        };

        return builder.ConnectionString;
    }

    private static string EffectiveSqlServerName(InfrastructureOptions options, DeploymentNames names) =>
        string.IsNullOrWhiteSpace(options.SqlServerName)
            ? names.SqlServerName
            : options.SqlServerName!.ToLowerInvariant();

    private async Task DeployCoreInfrastructureAsync(
        InfrastructureOptions options,
        DeploymentNames names,
        EnvironmentSetting environmentSetting,
        ResolverPlanChoice resolverPlan,
        string managementPlanSku,
        Dictionary<string, string> existingLocations,
        ServiceBusDeployment serviceBus,
        ResolvedNetwork? privateNetwork,
        FuncStorageDeployment? funcStorage,
        MonitorPlan monitor,
        SqlDeployment? sql,
        SqlAppAuth sqlAppAuth,
        CancellationToken cancellationToken)
    {
        var storageProviderParam = options.StorageProvider == StorageProviderChoice.SqlServer ? "sqlserver" : "cosmos";
        var sqlModeParam = options.SqlMode == SqlProvisioningMode.External ? "external" : "provision";
        var resolverPlanParam = resolverPlan == ResolverPlanChoice.FlexConsumption ? "FlexConsumption" : "ElasticPremium";

        var arguments = new List<string>
        {
            "deployment", "group", "create",
            "--resource-group", options.ResourceGroupName,
            "--template-file", _context.CoreBicepPath,
            "--parameters",
            $"solutionId={names.SolutionId}",
            $"environment={names.Environment}",
            $"resolverId={NimBus.Core.Messages.Constants.ResolverId}",
            $"storageProvider={storageProviderParam}",
            $"sqlMode={sqlModeParam}",
            $"resolverPlan={resolverPlanParam}",
            $"managementPlanSku={managementPlanSku}",
        };
        AddEnvironmentSettingParameter(arguments, environmentSetting);

        // An existing Elastic Premium Resolver keeps the content share its code lives on:
        // WEBSITE_CONTENTSHARE must not change between deployments.
        if (resolverPlan == ResolverPlanChoice.ElasticPremium && existingLocations.ContainsKey(names.ResolverFunctionAppName))
        {
            var existingShare = await ReadResolverContentShareAsync(options.ResourceGroupName, names.ResolverFunctionAppName, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(existingShare))
            {
                arguments.Add($"existingResolverContentShare={existingShare}");
            }
        }

        if (sql is not null)
        {
            AddSqlParameters(arguments, sql, sqlAppAuth, options);
        }

        if (!string.IsNullOrWhiteSpace(options.SqlServerName))
        {
            arguments.Add($"sqlServerName={EffectiveSqlServerName(options, names)}");
        }

        if (!string.IsNullOrWhiteSpace(options.Location))
        {
            arguments.Add($"locationParam={options.Location}");
        }

        // Resolver capacity: nothing is passed when the options are unset, so the
        // Bicep defaults (16 sessions, no Elastic Premium cap, Flex maximum 100) apply.
        if (options.ResolverMaxConcurrentSessions is { } resolverMaxConcurrentSessions)
        {
            arguments.Add(FormattableString.Invariant($"resolverMaxConcurrentSessions={resolverMaxConcurrentSessions}"));
        }

        if (PlanSelection.ResolveResolverMaxInstances(options.ResolverMaxInstances, resolverPlan) is { } resolverMaxInstances)
        {
            arguments.Add(FormattableString.Invariant($"{resolverMaxInstances.ParameterName}={resolverMaxInstances.Value}"));
        }

        // Template-owned like the instance ceiling: a run without the option applies the default (0).
        if (PlanSelection.ResolveResolverAlwaysReady(options.ResolverAlwaysReady, resolverPlan) is { } alwaysReady)
        {
            arguments.Add(FormattableString.Invariant($"resolverAlwaysReady={alwaysReady}"));
        }

        AddAlertMailParameters(arguments, options.AlertMail, includeResolverOnly: true);
        if (options.AlertWebhook is { BearerTokens.Count: > 0 } alertWebhookTokens)
        {
            arguments.Add($"alertWebhookBearerTokens={JsonSerializer.Serialize(alertWebhookTokens.BearerTokens.Select(token => new { urlPrefix = token.UrlPrefix, audience = token.Audience }))}");
        }
        AddServiceBusParameters(arguments, serviceBus);
        AddResourceNamePostfixParameter(arguments, names);
        AddMonitorParameters(arguments, monitor);
        AddKeyVaultParameters(arguments, options.KeyVault);
        if (monitor.ExistingWorkspace is { } existingWorkspace)
        {
            // Explicit --monitor-retention-days wins (AddMonitorParameters); otherwise the
            // workspace keeps what it has, so a redeployment never shortens retention.
            if (monitor.Options.RetentionDays is null && existingWorkspace.RetentionDays is { } retention)
            {
                arguments.Add(FormattableString.Invariant($"monitorRetentionDays={retention}"));
            }

            if (existingWorkspace.Sku is { } sku)
            {
                arguments.Add($"logAnalyticsSku={sku}");
            }
        }

        if (monitor.ExistingComponent is { } component)
        {
            arguments.Add("appInsightsExists=true");
            arguments.Add($"appInsightsWorkspaceId={component.WorkspaceId ?? string.Empty}");
        }

        // Nothing is passed without an override, so the template's derived name and its
        // Standard_LRS / StorageV2 defaults apply exactly as before.
        if (funcStorage is not null)
        {
            arguments.Add($"funcStorageAccountName={funcStorage.Name}");
            if (funcStorage.Existing is { } existing)
            {
                arguments.Add($"funcStorageSkuName={existing.SkuName}");
                arguments.Add($"funcStorageKind={existing.Kind}");
                if (existing.NetworkAcls is { } networkAcls)
                {
                    arguments.Add($"funcStorageNetworkAcls={networkAcls}");
                }
            }
        }

        if (privateNetwork is not null)
        {
            AddSharedNetworkParameters(arguments, privateNetwork);
            arguments.Add($"resolverSubnetId={privateNetwork.ResolverSubnetId}");
            if (privateNetwork.DnsMode == PrivateDnsModeChoice.Create && privateNetwork.DnsLinkVnetIds.Count > 0)
            {
                arguments.Add($"privateDnsLinkVnetIds={JsonSerializer.Serialize(privateNetwork.DnsLinkVnetIds)}");
            }
        }

        var pinned = new List<(string Name, string Location)>();
        AddPinnedLocation(arguments, existingLocations, names.ServiceBusNamespace, "serviceBusLocation", pinned);
        AddPinnedLocation(arguments, existingLocations, names.AppInsightsName, "appInsightsLocation", pinned);
        if (monitor.Options.WorkspaceId is null)
        {
            AddPinnedLocation(arguments, existingLocations, names.LogAnalyticsWorkspaceName, "logAnalyticsLocation", pinned);
        }

        if ((options.KeyVault ?? KeyVaultDeployment.None).CreatesVault)
        {
            AddPinnedLocation(arguments, existingLocations, names.KeyVaultName, "keyVaultLocation", pinned);
        }
        AddPinnedLocation(arguments, existingLocations, names.CosmosAccountName, "cosmosLocation", pinned);
        AddPinnedLocation(arguments, existingLocations, EffectiveSqlServerName(options, names), "sqlLocation", pinned);
        AddPinnedLocation(arguments, existingLocations, names.FuncStorageAccountName, "funcStorageLocation", pinned);
        AddPinnedLocation(arguments, existingLocations, names.ManagementAppServicePlanName, "managementAppServicePlanLocation", pinned);
        AddPinnedLocation(arguments, existingLocations, names.CoreAppServicePlanName, "coreAppServicePlanLocation", pinned);
        AddPinnedLocation(arguments, existingLocations, names.ResolverFunctionAppName, "resolverFunctionAppLocation", pinned);

        if (pinned.Count > 0)
        {
            CliOutput.WriteLine($"Pinning {pinned.Count} existing resource(s) to their current location:");
            foreach (var (name, location) in pinned)
            {
                CliOutput.WriteLine($"  {name} → {location}");
            }
        }

        if (sql?.Subnets is { } appSubnets)
        {
            arguments.Add($"resolverSubnetId={appSubnets.ResolverSubnetId}");
            arguments.Add($"managementSubnetId={appSubnets.WebAppSubnetId}");
        }

        using var command = new AzureDeploymentCommand(arguments);

        // The admin password only while the server still accepts SQL logins.
        if (sql is { SendCredentials: true })
        {
            command.AddSecureParameter("sqlAdminPassword", options.SqlAdminPassword ?? string.Empty);
        }

        // The Resolver's SqlConnection for an external server (#391). A provisioned server's
        // connection string is built by the template.
        if (options.StorageProvider == StorageProviderChoice.SqlServer && options.SqlMode == SqlProvisioningMode.External)
        {
            command.AddSecureParameter("sqlConnectionString", ResolveSqlConnectionString(options, names, SqlAppAuth.Password));
        }

        if (options.AlertMail?.SmtpPassword is { } alertMailSmtpPassword)
        {
            command.AddSecureParameter("alertMailSmtpPassword", alertMailSmtpPassword);
        }

        if (options.AlertWebhook is { } alertWebhook)
        {
            command.AddSecureParameter("alertWebhookSigningKey", alertWebhook.SigningKey);
        }

        await _az.EnsureSuccessAsync(
            command.BuildArguments(),
            _context.DeployDirectory,
            cancellationToken,
            "Core infrastructure deployment failed.").ConfigureAwait(false);
    }

    /// <summary>
    /// The provisioned SQL server's identity settings: the Entra administrator,
    /// whether SQL authentication is off, how the apps sign in, and the admin login only while
    /// the server accepts SQL logins.
    /// </summary>
    private static void AddSqlParameters(List<string> arguments, SqlDeployment sql, SqlAppAuth sqlAppAuth, InfrastructureOptions options)
    {
        arguments.Add($"sqlAppAuth={ToParameterValue(sqlAppAuth)}");
        arguments.Add($"sqlEntraAdminObjectId={sql.Admin.ObjectId}");
        arguments.Add($"sqlEntraAdminLogin={sql.Admin.Login}");
        if (sql.Admin.PrincipalType is { } principalType)
        {
            arguments.Add($"sqlEntraAdminPrincipalType={principalType}");
        }

        if (sql.Admin.TenantId is { } tenantId)
        {
            arguments.Add($"sqlEntraAdminTenantId={tenantId}");
        }

        arguments.Add($"sqlEntraOnly={(sql.EntraOnly ? "true" : "false")}");
        if (!sql.DatabaseSize.DeployDatabase)
        {
            arguments.Add("deploySqlDatabase=false");
        }
        else if (sql.DatabaseSize.CreateSku is { } sqlDatabaseSku)
        {
            arguments.Add($"sqlDatabaseSku={sqlDatabaseSku}");
        }

        if (sql.SendCredentials)
        {
            arguments.Add($"sqlAdminLogin={options.SqlAdminLogin}");
        }
    }

    private static string ToParameterValue(SqlAppAuth sqlAppAuth) =>
        sqlAppAuth == SqlAppAuth.ManagedIdentity ? "managed-identity" : "password";

    /// <summary>
    /// Alert mail for the Resolver (endpoint alerts) and the WebApp (alert rules). Nothing is passed when it is off, so the template
    /// leaves the settings out; the Resolver's app settings are template-owned, so that also
    /// turns off alert mail an earlier run turned on. Unset optional values keep the template
    /// defaults. The password is a secure parameter, never a process argument.
    /// </summary>
    private static void AddAlertMailParameters(List<string> arguments, AlertMailDeployment? alertMail, bool includeResolverOnly)
    {
        if (alertMail is null)
        {
            return;
        }

        arguments.Add($"alertMailSmtpHost={alertMail.SmtpHost}");
        arguments.Add($"alertMailFrom={alertMail.From}");
        if (alertMail.SmtpPort is { } port)
        {
            arguments.Add(FormattableString.Invariant($"alertMailSmtpPort={port}"));
        }

        if (alertMail.SmtpUseSsl is { } useSsl)
        {
            arguments.Add($"alertMailSmtpUseSsl={(useSsl ? "true" : "false")}");
        }

        if (alertMail.SmtpUsername is { } username)
        {
            arguments.Add($"alertMailSmtpUsername={username}");
        }

        if (alertMail.WebAppUrl is { } webAppUrl)
        {
            arguments.Add($"alertMailWebAppUrl={webAppUrl}");
        }

        if (includeResolverOnly && alertMail.IncludeErrorText is { } includeErrorText)
        {
            arguments.Add($"alertMailIncludeErrorText={(includeErrorText ? "true" : "false")}");
        }
    }

    private async Task DeployWebAppInfrastructureAsync(
        InfrastructureOptions options,
        DeploymentNames names,
        EnvironmentSetting environmentSetting,
        bool webAppExists,
        WebAppInputs inputs,
        string sqlConnectionString,
        bool alwaysOnEnabled,
        Dictionary<string, string> existingLocations,
        ServiceBusDeployment serviceBus,
        ResolvedNetwork? privateNetwork,
        MonitorPlan monitor,
        SqlAppAuth? sqlAppAuth,
        AppSubnets? publicSqlSubnets,
        CancellationToken cancellationToken)
    {
        var (appInsightsAppId, cosmosAccountEndpoint, serviceBusFullyQualifiedNamespace) = inputs;
        var arguments = new List<string>
        {
            "deployment", "group", "create",
            "--resource-group", options.ResourceGroupName,
            "--template-file", _context.WebAppBicepPath,
            "--parameters",
            $"solutionId={names.SolutionId}",
            $"environment={names.Environment}",
            $"webAppVersion={options.WebAppVersion}",
            $"appInsightsAppId={appInsightsAppId}",
            $"cosmosAccountEndpoint={cosmosAccountEndpoint}",
            $"serviceBusFullyQualifiedNamespace={serviceBusFullyQualifiedNamespace}",
            $"alwaysOnEnabled={(alwaysOnEnabled ? "true" : "false")}",
            // Lets the template read the site's current app settings and preserve the
            // out-of-band ones (AzureAd__*, ServiceBusManagement__*) across the
            // full-replace appSettings deployment.
            $"webAppExists={(webAppExists ? "true" : "false")}",
        };
        AddEnvironmentSettingParameter(arguments, environmentSetting);

        if (!string.IsNullOrWhiteSpace(options.IdentityAdminEmail))
        {
            arguments.Add($"identityAdminEmail={options.IdentityAdminEmail}");
        }

        if (!string.IsNullOrWhiteSpace(options.Location))
        {
            arguments.Add($"locationParam={options.Location}");
        }

        if (!string.IsNullOrWhiteSpace(serviceBus.NamespaceName))
        {
            arguments.Add($"serviceBusNamespaceName={serviceBus.NamespaceName}");
        }

        AddResourceNamePostfixParameter(arguments, names);
        AddWebAppMonitorParameters(arguments, monitor);
        AddKeyVaultParameters(arguments, options.KeyVault);
        if (options.CostVisibility is { } costVisibility)
        {
            arguments.Add($"costVisibility={CostVisibilitySelection.ToParameterValue(costVisibility)}");
        }

        if (privateNetwork is not null)
        {
            AddSharedNetworkParameters(arguments, privateNetwork);
            arguments.Add($"managementSubnetId={privateNetwork.WebAppSubnetId}");
        }
        else if (publicSqlSubnets is not null)
        {
            arguments.Add($"managementSubnetId={publicSqlSubnets.WebAppSubnetId}");
        }

        if (sqlAppAuth is { } auth)
        {
            arguments.Add($"sqlAppAuth={ToParameterValue(auth)}");
        }

        var pinned = new List<(string Name, string Location)>();
        AddPinnedLocation(arguments, existingLocations, names.WebAppName, "webAppLocation", pinned);
        AddPinnedLocation(arguments, existingLocations, names.ManagementAppServicePlanName, "managementAppServicePlanLocation", pinned);
        AddAlertMailParameters(arguments, options.AlertMail, includeResolverOnly: false);
        if (options.AlertWebhook is { BearerTokens.Count: > 0 } webAppAlertWebhookTokens)
        {
            arguments.Add($"alertWebhookBearerTokens={JsonSerializer.Serialize(webAppAlertWebhookTokens.BearerTokens.Select(token => new { urlPrefix = token.UrlPrefix, audience = token.Audience }))}");
        }

        // The template takes no instrumentation key: the WebApp registers Application Insights
        // from the connection string the template sets.
        using var command = new AzureDeploymentCommand(arguments);
        command.AddSecureParameter("sqlConnectionString", sqlConnectionString);
        if (!string.IsNullOrWhiteSpace(options.IdentityAdminEmail))
        {
            command.AddSecureParameter("identityAdminPassword", options.IdentityAdminPassword ?? string.Empty);
        }

        // The WebApp derives each webhook subscription's signing secret from the same key the
        // Resolver signs with, and it also delivers alert rule notices itself, so
        // it gets the same mail settings and token prefixes.
        if (options.AlertWebhook is { } alertWebhook)
        {
            command.AddSecureParameter("alertWebhookSigningKey", alertWebhook.SigningKey);
        }

        if (options.AlertMail?.SmtpPassword is { } alertMailSmtpPassword)
        {
            command.AddSecureParameter("alertMailSmtpPassword", alertMailSmtpPassword);
        }

        await _az.EnsureSuccessAsync(
            command.BuildArguments(),
            _context.DeployDirectory,
            cancellationToken,
            "Web app infrastructure deployment failed.").ConfigureAwait(false);

        if (options.CostVisibility == false)
        {
            await RemoveCostManagementReaderRoleAsync(options.ResourceGroupName, names.WebAppName, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RemoveCostManagementReaderRoleAsync(string resourceGroupName, string webAppName, CancellationToken cancellationToken)
    {
        // Incremental Bicep deployments do not delete omitted role assignments; explicitly remove
        // Cost Management Reader on the resource group when the operator passes --cost-visibility off.
        var identity = await _az.TryRunAsync(
            new[]
            {
                "webapp", "identity", "show",
                "--resource-group", resourceGroupName,
                "--name", webAppName,
                "--query", "principalId",
                "--output", "tsv",
            },
            cancellationToken).ConfigureAwait(false);

        var principalId = identity.Succeeded ? identity.StandardOutput.Trim() : string.Empty;
        if (string.IsNullOrWhiteSpace(principalId))
        {
            return;
        }

        var delete = await _az.TryRunAsync(
            new[]
            {
                "role", "assignment", "delete",
                "--assignee-object-id", principalId,
                "--role", CostVisibilitySelection.CostManagementReaderRoleId,
                "--resource-group", resourceGroupName,
            },
            cancellationToken).ConfigureAwait(false);

        if (delete.Succeeded)
        {
            CliOutput.WriteLine($"Removed Cost Management Reader role assignment for '{webAppName}' on '{resourceGroupName}'.");
        }
    }

    private Task<string> GetCosmosAccountEndpointAsync(string resourceGroupName, string cosmosAccountName, CancellationToken cancellationToken) =>
        _az.CaptureValueAsync(
            new[]
            {
                "cosmosdb", "show",
                "--resource-group", resourceGroupName,
                "--name", cosmosAccountName,
                "--query", "documentEndpoint",
                "--output", "tsv",
            },
            cancellationToken,
            $"Failed to read the Cosmos DB endpoint for '{cosmosAccountName}'.");

    private static string GetServiceBusFullyQualifiedNamespace(string namespaceName) =>
        $"{namespaceName}.servicebus.windows.net";

    private async Task<string?> ReadResolverContentShareAsync(string resourceGroupName, string functionAppName, CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(
            new[]
            {
                "functionapp", "config", "appsettings", "list",
                "--resource-group", resourceGroupName,
                "--name", functionAppName,
                "--query", "[?name=='WEBSITE_CONTENTSHARE'].value | [0]",
                "--output", "tsv",
            },
            cancellationToken).ConfigureAwait(false);

        // Guessing here would repoint the Resolver at another share, so an unreadable setting
        // stops the deployment. A readable but absent setting gets the stable default name.
        if (!result.Succeeded)
        {
            throw new CommandException(
                $"Could not read WEBSITE_CONTENTSHARE of '{functionAppName}'. Deploying without it could move the Resolver to a different content share. {result.StandardError}".Trim());
        }

        var share = result.StandardOutput.Trim();
        return share.Length > 0 && !share.StartsWith('[') ? share : null;
    }

    /// <summary>
    /// Writes the desired network tags and removes stale NimBus network tags. Merge and
    /// delete touch only the named tags, so the customer's own tags stay as they are.
    /// </summary>
    private async Task RecordNetworkIntentAsync(ResourceGroupInfo resourceGroup, IReadOnlyDictionary<string, string> desired, CancellationToken cancellationToken)
    {
        var (merge, delete) = NetworkIntent.TagChanges(resourceGroup.Tags, desired);
        const string failure =
            "Could not record the network setup as tags on the resource group; an Azure Policy may forbid tag changes there. " +
            "Allow the nimbus-network-* tags, or pass the full set of network options on every run.";

        if (merge.Count > 0)
        {
            await _az.EnsureSuccessAsync(
                TagUpdateArguments(resourceGroup.Id, "Merge", merge),
                cancellationToken,
                failure).ConfigureAwait(false);
        }

        if (delete.Count > 0)
        {
            await _az.EnsureSuccessAsync(
                TagUpdateArguments(resourceGroup.Id, "Delete", delete),
                cancellationToken,
                failure).ConfigureAwait(false);
        }
    }

    private static List<string> TagUpdateArguments(string resourceId, string operation, IReadOnlyDictionary<string, string> tags)
    {
        var arguments = new List<string> { "tag", "update", "--resource-id", resourceId, "--operation", operation, "--tags" };
        arguments.AddRange(tags.OrderBy(tag => tag.Key, StringComparer.Ordinal).Select(tag => $"{tag.Key}={tag.Value}"));
        return arguments;
    }

    private async Task<ExistingServiceBus?> DiscoverServiceBusAsync(string resourceGroupName, string namespaceName, CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(
            new[]
            {
                "servicebus", "namespace", "show",
                "--resource-group", resourceGroupName,
                "--name", namespaceName,
                "--query", "{tier:sku.tier, capacity:sku.capacity, publicNetworkAccess:publicNetworkAccess}",
                "--output", "json",
            },
            cancellationToken).ConfigureAwait(false);

        // A missing namespace (a fresh deployment) fails the show call.
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tier", out var tier) || tier.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var capacity = root.TryGetProperty("capacity", out var capacityElement) && capacityElement.ValueKind == JsonValueKind.Number
                ? capacityElement.GetInt32()
                : 0;
            var publicNetworkAccess = root.TryGetProperty("publicNetworkAccess", out var access) && access.ValueKind == JsonValueKind.String
                ? access.GetString()
                : null;

            return new ExistingServiceBus(tier.GetString()!, capacity, publicNetworkAccess);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the three customer subnets and checks them against their roles before anything
    /// deploys: a wrong delegation or region otherwise fails minutes into the deployment.
    /// </summary>
    private async Task<ResolvedNetwork> ResolvePrivateNetworkAsync(
        InfrastructureOptions options,
        NetworkOptions network,
        DeploymentNames names,
        ResolverPlanChoice resolverPlan,
        IReadOnlyDictionary<string, string> existingLocations,
        string? resourceGroupLocation,
        CancellationToken cancellationToken)
    {
        var vnetLocations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var privateEndpointSubnet = await DescribeSubnetAsync(network.PrivateEndpointSubnetId!, vnetLocations, cancellationToken).ConfigureAwait(false);
        var resolverSubnet = await DescribeSubnetAsync(network.ResolverSubnetId!, vnetLocations, cancellationToken).ConfigureAwait(false);
        var webAppSubnet = await DescribeSubnetAsync(network.WebAppSubnetId!, vnetLocations, cancellationToken).ConfigureAwait(false);

        // Each app stays where it is (or where its plan is); a new one goes to --location,
        // else to the resource group's region, as the templates' locationParam default does.
        var resolverLocation = LocationOf(existingLocations, names.ResolverFunctionAppName)
            ?? LocationOf(existingLocations, names.CoreAppServicePlanName)
            ?? options.Location
            ?? resourceGroupLocation;
        var webAppLocation = LocationOf(existingLocations, names.WebAppName)
            ?? LocationOf(existingLocations, names.ManagementAppServicePlanName)
            ?? options.Location
            ?? resourceGroupLocation;

        NetworkSelection.ValidateSubnet(privateEndpointSubnet, SubnetRole.PrivateEndpoints, resolverPlan, appLocation: null);
        NetworkSelection.ValidateSubnet(resolverSubnet, SubnetRole.Resolver, resolverPlan, resolverLocation);
        NetworkSelection.ValidateSubnet(webAppSubnet, SubnetRole.WebApp, resolverPlan, webAppLocation);

        await WarnIfProviderNotRegisteredAsync("Microsoft.Network", "private endpoints and DNS zones", cancellationToken).ConfigureAwait(false);
        if (resolverPlan == ResolverPlanChoice.FlexConsumption)
        {
            await WarnIfProviderNotRegisteredAsync("Microsoft.App", "the Flex Consumption subnet delegation", cancellationToken).ConfigureAwait(false);
        }

        return new ResolvedNetwork(
            network.AllowPublicAccess,
            privateEndpointSubnet.Id,
            resolverSubnet.Id,
            webAppSubnet.Id,
            // A private endpoint lives in its subnet's region, which can differ from the
            // region of the resource it connects to.
            privateEndpointSubnet.VnetLocation,
            network.DnsMode!.Value,
            network.DnsZoneScope?.Trim().TrimEnd('/'),
            network.DnsLinkVnetIds ?? Array.Empty<string>());
    }

    /// <summary>
    /// Reads and checks the two app subnets of a public provisioned SQL deployment before
    /// anything deploys: delegation, the Microsoft.Sql service endpoint and the region.
    /// </summary>
    private async Task<AppSubnets> ResolvePublicSqlSubnetsAsync(
        InfrastructureOptions options,
        NetworkOptions network,
        DeploymentNames names,
        ResolverPlanChoice resolverPlan,
        IReadOnlyDictionary<string, string> existingLocations,
        string? resourceGroupLocation,
        string? sqlLocation,
        CancellationToken cancellationToken)
    {
        var vnetLocations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var resolverSubnet = await DescribeSubnetAsync(network.ResolverSubnetId!.Trim(), vnetLocations, cancellationToken).ConfigureAwait(false);
        var webAppSubnet = await DescribeSubnetAsync(network.WebAppSubnetId!.Trim(), vnetLocations, cancellationToken).ConfigureAwait(false);

        var resolverLocation = LocationOf(existingLocations, names.ResolverFunctionAppName)
            ?? LocationOf(existingLocations, names.CoreAppServicePlanName)
            ?? options.Location
            ?? resourceGroupLocation;
        var webAppLocation = LocationOf(existingLocations, names.WebAppName)
            ?? LocationOf(existingLocations, names.ManagementAppServicePlanName)
            ?? options.Location
            ?? resourceGroupLocation;

        NetworkSelection.ValidatePublicSqlSubnet(resolverSubnet, SubnetRole.Resolver, resolverPlan, resolverLocation, sqlLocation);
        NetworkSelection.ValidatePublicSqlSubnet(webAppSubnet, SubnetRole.WebApp, resolverPlan, webAppLocation, sqlLocation);
        if (resolverPlan == ResolverPlanChoice.FlexConsumption)
        {
            await WarnIfProviderNotRegisteredAsync("Microsoft.App", "the Flex Consumption subnet delegation", cancellationToken).ConfigureAwait(false);
        }

        return new AppSubnets(resolverSubnet.Id, webAppSubnet.Id);
    }

    private async Task<SubnetInfo> DescribeSubnetAsync(string subnetId, Dictionary<string, string> vnetLocations, CancellationToken cancellationToken)
    {
        using var subnet = await _az.CaptureJsonAsync(
            new[]
            {
                "network", "vnet", "subnet", "show",
                "--ids", subnetId,
                "--query", "{name:name, delegations:delegations[].serviceName, serviceEndpoints:serviceEndpoints[].service}",
                "--output", "json",
            },
            cancellationToken,
            $"Could not read the subnet '{subnetId}'. Check that it exists and that the deploying identity can read it.").ConfigureAwait(false);

        var root = subnet.RootElement;
        var name = root.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString()!
            : NetworkSelection.SubnetNameOf(subnetId);
        var delegations = root.TryGetProperty("delegations", out var delegationElement) && delegationElement.ValueKind == JsonValueKind.Array
            ? delegationElement.EnumerateArray().Select(d => d.GetString()).OfType<string>().ToList()
            : new List<string>();

        var serviceEndpoints = root.TryGetProperty("serviceEndpoints", out var endpointElement) && endpointElement.ValueKind == JsonValueKind.Array
            ? endpointElement.EnumerateArray().Select(e => e.GetString()).OfType<string>().ToList()
            : new List<string>();

        var vnetId = NetworkSelection.VnetIdOf(subnetId);
        if (!vnetLocations.TryGetValue(vnetId, out var vnetLocation))
        {
            vnetLocation = await _az.CaptureValueAsync(
                new[] { "network", "vnet", "show", "--ids", vnetId, "--query", "location", "--output", "tsv" },
                cancellationToken,
                $"Could not read the virtual network '{vnetId}'.").ConfigureAwait(false);
            vnetLocations[vnetId] = vnetLocation;
        }

        return new SubnetInfo(subnetId, name, vnetLocation, delegations, serviceEndpoints);
    }

    private async Task WarnIfProviderNotRegisteredAsync(string providerNamespace, string neededFor, CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(
            new[] { "provider", "show", "--namespace", providerNamespace, "--query", "registrationState", "--output", "tsv" },
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded || !string.Equals(result.StandardOutput.Trim(), "Registered", StringComparison.OrdinalIgnoreCase))
        {
            CliOutput.WriteLine(
                $"Warning: the {providerNamespace} resource provider does not report as registered; {neededFor} need it. " +
                $"Run 'az provider register --namespace {providerNamespace}' once per subscription if the deployment fails.");
        }
    }

    private static string? LocationOf(IReadOnlyDictionary<string, string> existingLocations, string resourceName) =>
        existingLocations.TryGetValue(resourceName, out var location) && !string.IsNullOrWhiteSpace(location) ? location : null;

    private static void AddServiceBusParameters(List<string> arguments, ServiceBusDeployment serviceBus)
    {
        // Public deployments of a Standard namespace pass nothing, so their parameters stay
        // exactly as before; the template default is Standard.
        if (serviceBus.Sku is { } sku)
        {
            arguments.Add($"serviceBusSku={sku}");
        }

        if (serviceBus.Capacity is { } capacity)
        {
            arguments.Add(FormattableString.Invariant($"serviceBusCapacity={capacity}"));
        }

        if (!string.IsNullOrWhiteSpace(serviceBus.NamespaceName))
        {
            arguments.Add($"serviceBusNamespaceName={serviceBus.NamespaceName}");
        }
    }

    // Parameters both entry templates declare with the same meaning.
    private static void AddSharedNetworkParameters(List<string> arguments, ResolvedNetwork network)
    {
        arguments.Add("networkMode=private");
        arguments.Add($"allowPublicAccess={(network.AllowPublicAccess ? "true" : "false")}");
        arguments.Add($"privateEndpointSubnetId={network.PrivateEndpointSubnetId}");
        arguments.Add($"privateEndpointLocation={network.PrivateEndpointLocation}");
        arguments.Add($"privateDnsMode={NetworkSelection.ToParameterValue(network.DnsMode)}");
        if (network.DnsMode == PrivateDnsModeChoice.Existing)
        {
            arguments.Add($"privateDnsZoneScope={network.DnsZoneScope}");
        }
    }

    private sealed record ExistingAppServicePlan(string SkuName, string Tier);

    private sealed record PlanDiscoveryResult(
        Dictionary<string, ExistingAppServicePlan> Plans,
        string? Problem);

    private sealed record ExistingStorageAccount(string SkuName, string Kind, string? NetworkAcls);

    private sealed record FuncStorageDeployment(string Name, ExistingStorageAccount? Existing);

    /// <summary>
    /// The account's networkAcls with the default action and bypass of a public deployment;
    /// IP, VNet and resource access rules stay as they are.
    /// </summary>
    /// <summary>
    /// A value az returned, as JSON on one line for a deployment parameter. az prints JSON over
    /// several lines, and on Windows it runs through cmd.exe, which ends the command at the first
    /// line break: the text az printed must never be passed back as it came.
    /// </summary>
    internal static string SingleLineJson(JsonElement element) => JsonSerializer.Serialize(element);

    internal static string ReopenNetworkAcls(string networkAclsJson)
    {
        var acls = JsonNode.Parse(networkAclsJson) as JsonObject
            ?? throw new CommandException("Could not read the storage account's network rules.");
        acls["defaultAction"] = "Allow";
        acls["bypass"] = "AzureServices";
        return acls.ToJsonString();
    }

    // The names the legacy pipeline postfixed (see NamingConventions.Build), as deployed by
    // this run's storage provider.
    // An explicit name override wins over the postfix, so an overridden name is not listed.
    private static IEnumerable<string> PostfixedNames(InfrastructureOptions options, DeploymentNames names, string? serviceBusNamespaceOverride)
    {
        if (string.IsNullOrWhiteSpace(serviceBusNamespaceOverride))
        {
            yield return names.ServiceBusNamespace;
        }

        if (options.StorageProvider == StorageProviderChoice.Cosmos)
        {
            yield return names.CosmosAccountName;
        }
        else if (options.SqlMode == SqlProvisioningMode.Provision && string.IsNullOrWhiteSpace(options.SqlServerName))
        {
            yield return names.SqlServerName;
        }

        yield return names.ResolverFunctionAppName;
        yield return names.WebAppName;
    }

    private static void AddEnvironmentSettingParameter(List<string> arguments, EnvironmentSetting environmentSetting)
    {
        // Nothing is passed when the name applies, so those deployments' parameters stay as before.
        if (environmentSetting.Parameter is { } value)
        {
            arguments.Add($"environmentSetting={value}");
        }
    }

    private static void AddResourceNamePostfixParameter(List<string> arguments, DeploymentNames names)
    {
        // Nothing is passed without a postfix, so those deployments' parameters stay as before.
        if (names.ResourceNamePostfix is { } postfix)
        {
            arguments.Add($"resourceNamePostfix={postfix}");
        }
    }

    /// <summary>
    /// Records the legacy naming options on the resource group so later runs and the other
    /// commands use the same names. Only merged, never deleted: dropping a recorded value
    /// would let the next run deploy a second set of resources.
    /// </summary>
    private async Task RecordResourceNamesAsync(ResourceGroupInfo resourceGroup, string? postfix, string? funcStorageAccountName, CancellationToken cancellationToken)
    {
        var merge = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AddIfChanged(merge, resourceGroup.Tags, ResourceNaming.PostfixTag, postfix);
        AddIfChanged(merge, resourceGroup.Tags, ResourceNaming.FuncStorageAccountTag, funcStorageAccountName);
        if (merge.Count == 0)
        {
            return;
        }

        await _az.EnsureSuccessAsync(
            TagUpdateArguments(resourceGroup.Id, "Merge", merge),
            cancellationToken,
            "Could not record the resource naming options as tags on the resource group; an Azure Policy may forbid tag changes there. " +
            $"Allow the {ResourceNaming.PostfixTag} and {ResourceNaming.FuncStorageAccountTag} tags, or pass the same naming options to every command.").ConfigureAwait(false);

        static void AddIfChanged(Dictionary<string, string> merge, IReadOnlyDictionary<string, string> current, string tag, string? value)
        {
            if (value is not null && !(current.TryGetValue(tag, out var existing) && string.Equals(existing, value, StringComparison.Ordinal)))
            {
                merge[tag] = value;
            }
        }
    }

    /// <summary>
    /// SKU, kind and firewall of a reused function storage account, so the deployment keeps
    /// them instead of applying the template defaults (a kind change to StorageV2 cannot be
    /// undone, and the defaults would replace the account's network rules). Null only when the
    /// name is free, so the template creates the account. Any other failure to read it stops
    /// the run: assuming "new" would redeploy an existing account with the defaults.
    /// </summary>
    private async Task<ExistingStorageAccount?> DiscoverFuncStorageAccountAsync(string resourceGroupName, string accountName, CancellationToken cancellationToken)
    {
        // The generic resource view returns networkAcls in the ARM shape the template takes.
        var result = await _az.TryRunAsync(
            new[]
            {
                "resource", "show",
                "--resource-group", resourceGroupName,
                "--name", accountName,
                "--resource-type", "Microsoft.Storage/storageAccounts",
                "--query", "{sku:sku.name, kind:kind, networkAcls:properties.networkAcls}",
                "--output", "json",
            },
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            await EnsureFuncStorageAccountNameIsFreeAsync(resourceGroupName, accountName, result.StandardError, cancellationToken).ConfigureAwait(false);
            return null;
        }

        string? sku = null;
        string? kind = null;
        string? networkAcls = null;
        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                sku = root.TryGetProperty("sku", out var skuElement) && skuElement.ValueKind == JsonValueKind.String ? skuElement.GetString() : null;
                kind = root.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String ? kindElement.GetString() : null;
                networkAcls = root.TryGetProperty("networkAcls", out var aclElement) && aclElement.ValueKind == JsonValueKind.Object
                    ? SingleLineJson(aclElement)
                    : null;
            }
        }
        catch (JsonException)
        {
            // Reported below as an unreadable account.
        }

        if (string.IsNullOrWhiteSpace(sku) || string.IsNullOrWhiteSpace(kind))
        {
            throw new CommandException(
                $"Could not read the SKU and kind of the storage account '{accountName}' in '{resourceGroupName}'. " +
                "A reused account keeps them, so nothing was deployed.");
        }

        if (string.Equals(kind, "BlobStorage", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "FileStorage", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "BlockBlobStorage", StringComparison.OrdinalIgnoreCase))
        {
            throw new CommandException(
                $"The storage account '{accountName}' is of kind '{kind}', which cannot host a function app (it needs blob, queue, table and file storage). " +
                "Use a general-purpose account (StorageV2 or Storage) for --func-storage-account-name.");
        }

        // A Premium general-purpose account holds page blobs only: no queues or tables.
        if (sku.StartsWith("Premium_", StringComparison.OrdinalIgnoreCase))
        {
            throw new CommandException(
                $"The storage account '{accountName}' has the SKU '{sku}', which has no queue or table storage and cannot host a function app. " +
                "Use a Standard general-purpose account for --func-storage-account-name.");
        }

        CliOutput.WriteLine($"Keeping the existing storage account '{accountName}' ({sku}, {kind}) and its network rules for the Resolver.");
        return new ExistingStorageAccount(sku, kind, networkAcls);
    }

    /// <summary>
    /// The account could not be read in the deployment resource group. Creating it is safe only
    /// when the globally unique name is free; a taken name means the account is in another
    /// resource group or subscription, or this identity cannot read it.
    /// </summary>
    private async Task EnsureFuncStorageAccountNameIsFreeAsync(string resourceGroupName, string accountName, string showError, CancellationToken cancellationToken)
    {
        var check = await _az.TryRunAsync(
            new[]
            {
                "storage", "account", "check-name",
                "--name", accountName,
                "--query", "{available:nameAvailable, reason:reason}",
                "--output", "json",
            },
            cancellationToken).ConfigureAwait(false);

        bool? available = null;
        string? reason = null;
        if (check.Succeeded)
        {
            try
            {
                using var document = JsonDocument.Parse(check.StandardOutput);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    available = root.TryGetProperty("available", out var availableElement) && availableElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? availableElement.GetBoolean()
                        : null;
                    reason = root.TryGetProperty("reason", out var reasonElement) && reasonElement.ValueKind == JsonValueKind.String
                        ? reasonElement.GetString()
                        : null;
                }
            }
            catch (JsonException)
            {
                // Reported below as an unknown outcome.
            }
        }

        if (available == true)
        {
            return;
        }

        var detail = string.Join(
            Environment.NewLine,
            new[] { showError, check.StandardError }.Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => text.Trim()));
        var message = available == false
            ? $"The storage account name '{accountName}' is taken ({reason ?? "no reason given"}), but the account could not be read in resource group '{resourceGroupName}'. " +
                "It is in another resource group or subscription, or this identity cannot read it; --func-storage-account-name reuses an account in the deployment resource group only."
            : $"Could not tell whether the storage account '{accountName}' exists, so nothing was deployed.";
        throw new CommandException(detail.Length > 0 ? message + Environment.NewLine + detail : message);
    }

    /// <summary>
    /// The Azure Monitor options with what discovery found: the existing Application Insights
    /// component and the existing NimBus workspace, each null when this deployment creates it.
    /// <paramref name="ComponentWorkspaceId"/> is the workspace the component uses after this
    /// deployment, empty for a classic component.
    /// </summary>
    private sealed record MonitorPlan(
        MonitorDeployment Options,
        ExistingAppInsightsComponent? ExistingComponent,
        ExistingLogAnalyticsWorkspace? ExistingWorkspace,
        string ComponentWorkspaceId);

    private sealed record ExistingAppInsightsComponent(string? WorkspaceId);

    private sealed record ExistingLogAnalyticsWorkspace(int? RetentionDays, string? Sku);

    private async Task<MonitorPlan> ResolveMonitorAsync(
        InfrastructureOptions options,
        DeploymentNames names,
        Dictionary<string, string> existingLocations,
        string resourceGroupId,
        CancellationToken cancellationToken)
    {
        var monitor = options.Monitor ?? MonitorDeployment.None;

        ExistingAppInsightsComponent? component = null;
        if (existingLocations.ContainsKey(names.AppInsightsName))
        {
            component = await ReadAppInsightsComponentAsync(options.ResourceGroupName, names.AppInsightsName, cancellationToken).ConfigureAwait(false);
            CliOutput.WriteLine(component.WorkspaceId is { } workspace
                ? $"Keeping Application Insights '{names.AppInsightsName}' on its workspace '{workspace}'."
                : $"Warning: Application Insights '{names.AppInsightsName}' has no Log Analytics workspace (classic). It is left as it is: attaching a workspace cannot be undone. " +
                  "Microsoft has retired classic components, which no longer ingest telemetry; see docs/deployment.md (Workspace-based Application Insights) to migrate it.");
        }

        ExistingLogAnalyticsWorkspace? workspaceSettings = null;
        if (monitor.WorkspaceId is null && existingLocations.ContainsKey(names.LogAnalyticsWorkspaceName))
        {
            workspaceSettings = await ReadLogAnalyticsWorkspaceAsync(options.ResourceGroupName, names.LogAnalyticsWorkspaceName, cancellationToken).ConfigureAwait(false);
        }

        var deploymentWorkspaceId = monitor.WorkspaceId
            ?? $"{resourceGroupId}/providers/Microsoft.OperationalInsights/workspaces/{names.LogAnalyticsWorkspaceName}";
        var componentWorkspaceId = component is null ? deploymentWorkspaceId : component.WorkspaceId ?? string.Empty;
        return new MonitorPlan(monitor, component, workspaceSettings, componentWorkspaceId);
    }

    /// <summary>
    /// The existing component's workspace. Guessing would move telemetry to another workspace,
    /// so an unreadable component stops the deployment.
    /// </summary>
    private async Task<ExistingAppInsightsComponent> ReadAppInsightsComponentAsync(string resourceGroupName, string componentName, CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(
            new[]
            {
                "resource", "show",
                "--resource-group", resourceGroupName,
                "--name", componentName,
                "--resource-type", "Microsoft.Insights/components",
                "--query", "properties.WorkspaceResourceId",
                "--output", "tsv",
            },
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            throw new CommandException(
                $"Could not read the Log Analytics workspace of the Application Insights component '{componentName}'. Deploying without it could move its telemetry to another workspace. {result.StandardError}".Trim());
        }

        var workspace = result.StandardOutput.Trim();
        return new ExistingAppInsightsComponent(workspace.Length > 0 && workspace.StartsWith('/') ? workspace : null);
    }

    /// <summary>
    /// Retention and pricing tier of the existing NimBus workspace. An unreadable workspace stops
    /// the deployment: the template default could shorten retention, which deletes older data.
    /// </summary>
    private async Task<ExistingLogAnalyticsWorkspace> ReadLogAnalyticsWorkspaceAsync(string resourceGroupName, string workspaceName, CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(
            new[]
            {
                "resource", "show",
                "--resource-group", resourceGroupName,
                "--name", workspaceName,
                "--resource-type", "Microsoft.OperationalInsights/workspaces",
                "--query", "{retentionInDays:properties.retentionInDays, sku:properties.sku}",
                "--output", "json",
            },
            cancellationToken).ConfigureAwait(false);

        if (result.Succeeded)
        {
            try
            {
                using var document = JsonDocument.Parse(result.StandardOutput);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    int? retention = root.TryGetProperty("retentionInDays", out var retentionElement) && retentionElement.ValueKind == JsonValueKind.Number
                        ? retentionElement.GetInt32()
                        : null;
                    var sku = root.TryGetProperty("sku", out var skuElement) && skuElement.ValueKind == JsonValueKind.Object
                        ? SingleLineJson(skuElement)
                        : null;
                    CliOutput.WriteLine($"Keeping the Log Analytics workspace '{workspaceName}' ({(retention is { } days ? FormattableString.Invariant($"{days} days retention") : "retention unknown")}).");
                    return new ExistingLogAnalyticsWorkspace(retention, sku);
                }
            }
            catch (JsonException)
            {
                // Reported below.
            }
        }

        throw new CommandException(
            $"Could not read the retention of the Log Analytics workspace '{workspaceName}'. Deploying without it could shorten its retention. {result.StandardError}".Trim());
    }

    // Template defaults apply to whatever is not passed: 'audit' diagnostics, 30 days retention,
    // the NimBus workspace, alerts on with the default thresholds unless the environment setting is a development one.
    private static void AddMonitorParameters(List<string> arguments, MonitorPlan monitor)
    {
        AddAlertParameters(arguments, monitor.Options);
        if (monitor.Options.Diagnostics is { } diagnostics)
        {
            arguments.Add($"monitorDiagnostics={MonitorSelection.ToParameterValue(diagnostics)}");
        }

        if (monitor.Options.RetentionDays is { } retention)
        {
            arguments.Add(FormattableString.Invariant($"monitorRetentionDays={retention}"));
        }

        if (monitor.Options.WorkspaceId is { } workspaceId)
        {
            arguments.Add($"monitorWorkspaceId={workspaceId}");
        }
    }

    /// <summary>The platform alert options, which both templates take with the same meaning.</summary>
    private static void AddAlertParameters(List<string> arguments, MonitorDeployment monitor)
    {
        if (monitor.Alerts is { } alerts)
        {
            arguments.Add($"monitorAlerts={(alerts ? "on" : "off")}");
        }

        if (monitor.ActionGroupId is { } actionGroupId)
        {
            arguments.Add($"monitorActionGroupId={actionGroupId}");
        }

        if (monitor.AlertEmail is { } alertEmail)
        {
            arguments.Add($"monitorAlertEmail={alertEmail}");
        }

        if (monitor.AlertThresholds is { Count: > 0 } thresholds)
        {
            arguments.Add($"monitorAlertThresholds={JsonSerializer.Serialize(thresholds)}");
        }
    }

    private static void AddWebAppMonitorParameters(List<string> arguments, MonitorPlan monitor)
    {
        AddAlertParameters(arguments, monitor.Options);
        if (monitor.Options.Diagnostics is { } diagnostics)
        {
            arguments.Add($"monitorDiagnostics={MonitorSelection.ToParameterValue(diagnostics)}");
        }

        if (monitor.Options.WorkspaceId is { } workspaceId)
        {
            arguments.Add($"monitorWorkspaceId={workspaceId}");
        }

        if (monitor.ComponentWorkspaceId.Length > 0)
        {
            arguments.Add($"appInsightsWorkspaceId={monitor.ComponentWorkspaceId}");
        }
    }

    /// <summary>
    /// With <c>--private-dns existing</c>, the vault's private endpoint registers in the hub's
    /// privatelink.vaultcore.azure.net zone, which deployments made before the vault existed may
    /// lack. An explicit <c>--key-vault create</c> then stops before deploying; the default keeps
    /// the secrets as plain settings with a warning, so an existing private deployment still deploys.
    /// </summary>
    private async Task<KeyVaultDeployment> EnsureKeyVaultZoneAsync(KeyVaultDeployment keyVault, ResolvedNetwork network, CancellationToken cancellationToken)
    {
        if (!keyVault.CreatesVault || network.DnsMode != PrivateDnsModeChoice.Existing)
        {
            return keyVault;
        }

        var zoneId = $"{network.DnsZoneScope}/providers/Microsoft.Network/privateDnsZones/{KeyVaultPrivateDnsZone}";
        var zone = await _az.TryRunAsync(
            new[] { "network", "private-dns", "zone", "show", "--ids", zoneId, "--query", "id", "--output", "tsv" },
            cancellationToken).ConfigureAwait(false);
        if (zone.Succeeded && zone.StandardOutput.Trim().StartsWith('/'))
        {
            return keyVault;
        }

        var advice = $"Create the {KeyVaultPrivateDnsZone} zone in '{network.DnsZoneScope}' (linked to your VNets) to keep the deployment secrets in Key Vault, or pass {KeyVaultSelection.IdOption}.";
        if (keyVault.Mode == KeyVaultModeChoice.Create)
        {
            throw new CommandException($"The private DNS zone {KeyVaultPrivateDnsZone} was not found in '{network.DnsZoneScope}'. {advice}");
        }

        CliOutput.WriteLine($"Warning: the private DNS zone {KeyVaultPrivateDnsZone} was not found in '{network.DnsZoneScope}', so the deployment secrets stay plain app settings. {advice}");
        return keyVault with { Mode = KeyVaultModeChoice.None };
    }

    private const string KeyVaultPrivateDnsZone = "privatelink.vaultcore.azure.net";

    // Both templates take the same Key Vault parameters; nothing is passed for the default (create).
    private static void AddKeyVaultParameters(List<string> arguments, KeyVaultDeployment? keyVault)
    {
        if (keyVault?.Mode is { } mode)
        {
            arguments.Add($"keyVault={KeyVaultSelection.ToParameterValue(mode)}");
        }

        if (keyVault?.VaultId is { } vaultId)
        {
            arguments.Add($"keyVaultId={vaultId}");
        }
    }

    /// <summary>
    /// Waits until App Service has resolved every Key Vault reference of each app, forcing a refetch while it
    /// has not. Role assignments can take minutes to propagate, and App Service otherwise refetches only on the
    /// next configuration change or after 24 hours. Never fails the deployment: it warns and says what to do.
    /// </summary>
    private async Task EnsureKeyVaultReferencesResolveAsync(string resourceGroupId, IReadOnlyList<string> siteNames, CancellationToken cancellationToken)
    {
        foreach (var siteName in siteNames)
        {
            var siteId = $"{resourceGroupId}/providers/Microsoft.Web/sites/{siteName}";
            var pending = await ReadUnresolvedKeyVaultReferencesAsync(siteId, cancellationToken).ConfigureAwait(false);
            for (var check = 1; pending is { Count: > 0 } && check <= KeyVaultReferenceChecks; check++)
            {
                CliOutput.WriteLine($"Waiting for the Key Vault references of '{siteName}' to resolve ({DescribeReferences(pending)}); the role assignment can take a few minutes to propagate.");
                await _az.TryRunAsync(
                    new[] { "rest", "--method", "post", "--url", $"{siteId}/config/configreferences/appsettings/refresh?api-version=2022-03-01" },
                    cancellationToken).ConfigureAwait(false);
                await _delay(KeyVaultReferenceCheckInterval, cancellationToken).ConfigureAwait(false);
                pending = await ReadUnresolvedKeyVaultReferencesAsync(siteId, cancellationToken).ConfigureAwait(false);
            }

            if (pending is null)
            {
                CliOutput.WriteLine(
                    $"Warning: could not read the Key Vault reference status of '{siteName}'. If the app fails to start, check its Key Vault references in the portal (Environment variables) and restart it.");
            }
            else if (pending.Count > 0)
            {
                CliOutput.WriteLine(
                    $"Warning: Key Vault references of '{siteName}' are still unresolved ({DescribeReferences(pending)}). The app reads the reference text instead of the secret until they resolve. " +
                    $"Check that its identity has Key Vault Secrets User on the vault and can reach it, then run: az rest --method post --url \"{siteId}/config/configreferences/appsettings/refresh?api-version=2022-03-01\"");
            }
        }
    }

    /// <summary>Settings whose reference is not 'Resolved', with their status; null when the status could not be read.</summary>
    private async Task<IReadOnlyList<(string Setting, string Status)>?> ReadUnresolvedKeyVaultReferencesAsync(string siteId, CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(
            new[] { "rest", "--method", "get", "--url", $"{siteId}/config/configreferences/appsettings?api-version=2022-03-01", "--output", "json" },
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            if (!document.RootElement.TryGetProperty("value", out var references) || references.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var pending = new List<(string, string)>();
            foreach (var reference in references.EnumerateArray())
            {
                var name = reference.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? string.Empty : string.Empty;
                var status = reference.TryGetProperty("properties", out var properties) && properties.TryGetProperty("status", out var statusElement)
                    ? statusElement.GetString() ?? string.Empty
                    : string.Empty;
                if (!string.Equals(status, "Resolved", StringComparison.OrdinalIgnoreCase))
                {
                    pending.Add((name[(name.LastIndexOf('/') + 1)..], status.Length == 0 ? "unknown" : status));
                }
            }

            return pending;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string DescribeReferences(IEnumerable<(string Setting, string Status)> references) =>
        string.Join(", ", references.Select(reference => $"{reference.Setting}: {reference.Status}"));

    /// <summary>
    /// Stops --create-network when the resource group records app subnets other than the starter
    /// network's own, or only one subnet, which does not tell what the other app uses. The core
    /// deployment points the SQL server's rules at the new subnets before the WebApp joins them,
    /// so a silent switch could also cut the WebApp off from its database.
    /// </summary>
    private static void RefuseToReplaceRecordedSubnets((string? ResolverSubnetId, string? WebAppSubnetId) recorded, string resourceGroupId, InfrastructureOptions options, DeploymentNames names)
    {
        const string inAppHost = " In an Aspire AppHost, set CreateNetwork = false and add the two options to AdditionalArguments.";
        var withoutRange = string.IsNullOrWhiteSpace(options.VnetAddressPrefix)
            ? string.Empty
            : " Then also remove --vnet-address-prefix (in an AppHost, clear VnetAddressPrefix): it is refused without --create-network.";

        // The subnet names deploy.network.bicep uses.
        var starterSubnets = $"{resourceGroupId}/providers/Microsoft.Network/virtualNetworks/{StarterVnetName(names)}/subnets/";
        var starterResolverSubnetId = starterSubnets + "snet-resolver";
        var starterWebAppSubnetId = starterSubnets + "snet-webapp";

        var others = new List<string>();
        if (recorded.ResolverSubnetId is { } resolver && !string.Equals(resolver, starterResolverSubnetId, StringComparison.OrdinalIgnoreCase))
        {
            others.Add($"the Resolver's '{resolver}'");
        }

        if (recorded.WebAppSubnetId is { } webApp && !string.Equals(webApp, starterWebAppSubnetId, StringComparison.OrdinalIgnoreCase))
        {
            others.Add($"the WebApp's '{webApp}'");
        }

        if ((recorded.ResolverSubnetId is null) != (recorded.WebAppSubnetId is null))
        {
            var (recordedTag, missingTag, otherApp, missingStarterSubnetId) = recorded.WebAppSubnetId is null
                ? (NetworkIntent.ResolverSubnetTag, NetworkIntent.WebAppSubnetTag, "WebApp", starterWebAppSubnetId)
                : (NetworkIntent.WebAppSubnetTag, NetworkIntent.ResolverSubnetTag, "Resolver", starterResolverSubnetId);
            var dropOtherRange = string.IsNullOrWhiteSpace(options.VnetAddressPrefix)
                ? string.Empty
                : ", and remove --vnet-address-prefix (in an AppHost, clear VnetAddressPrefix) if the network does not have that range";

            // Restoring the tag helps only when that completes the starter network's own pair.
            var restore = others.Count == 0
                ? $"If the {otherApp} uses the starter network's own subnet {NetworkSelection.SubnetNameOf(missingStarterSubnetId)}, restore the tag {missingTag} with '{missingStarterSubnetId}'{dropOtherRange}. Otherwise replace"
                : "The recorded subnet is not the starter network's. To keep it, replace";
            throw new CommandException(
                $"The resource group '{options.ResourceGroupName}' has the tag {recordedTag} ('{recorded.ResolverSubnetId ?? recorded.WebAppSubnetId}') but not {missingTag}, " +
                "so --create-network cannot tell which subnets the apps use, and nothing was deployed. " +
                $"{restore} --create-network with both --resolver-subnet-id and --webapp-subnet-id." +
                inAppHost + withoutRange +
                $" Only to deploy the starter network as its template declares it and put both apps in it, remove {recordedTag} too and keep the options as they are.");
        }

        if (others.Count > 0)
        {
            throw new CommandException(
                $"--create-network would move this deployment off the subnets recorded on '{options.ResourceGroupName}' ({string.Join(" and ", others)}), so nothing was deployed. " +
                $"To keep them, replace --create-network with --resolver-subnet-id {recorded.ResolverSubnetId} --webapp-subnet-id {recorded.WebAppSubnetId}. " +
                $"To move to an existing starter network, replace it with --resolver-subnet-id {starterResolverSubnetId} --webapp-subnet-id {starterWebAppSubnetId}." +
                inAppHost + withoutRange);
        }
    }

    /// <summary>The name deploy.network.bicep gives the starter VNet.</summary>
    private static string StarterVnetName(DeploymentNames names) => $"vnet-{names.SolutionId}-{names.Environment}";

    /// <summary>
    /// An existing starter network keeps its address space, so a --vnet-address-prefix it does not
    /// have stops the run instead of being ignored. Without the option there is nothing to compare.
    /// </summary>
    private async Task CheckStarterNetworkRangeAsync(string? requestedPrefix, string vnetId, DeploymentNames names, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestedPrefix))
        {
            return;
        }

        using var addressSpace = await _az.CaptureJsonAsync(
            new[] { "network", "vnet", "show", "--ids", vnetId, "--query", "addressSpace.addressPrefixes", "--output", "json" },
            cancellationToken,
            $"Could not read the address space of the starter network '{vnetId}'.").ConfigureAwait(false);
        var existing = addressSpace.RootElement.ValueKind == JsonValueKind.Array
            ? addressSpace.RootElement.EnumerateArray().Select(prefix => prefix.GetString()).OfType<string>().ToList()
            : new List<string>();
        if (existing.Count == 0)
        {
            throw new CommandException(
                $"Azure reported no address space for the starter network '{vnetId}', so --vnet-address-prefix could not be compared with it and nothing was deployed. " +
                "Check the network, or remove --vnet-address-prefix to skip the comparison.");
        }

        var requested = AzureBootstrapService.ComputeStarterNetworkPrefixes(requestedPrefix).VnetPrefix;
        if (!existing.Contains(requested, StringComparer.OrdinalIgnoreCase))
        {
            throw new CommandException(
                $"--vnet-address-prefix {requested} differs from the address space of the starter network '{StarterVnetName(names)}' ({string.Join(", ", existing)}), " +
                "which exists already and is not deployed again, so nothing was deployed. " +
                "Remove --vnet-address-prefix (in an Aspire AppHost, clear VnetAddressPrefix).");
        }
    }

    private async Task<(string ResolverSubnetId, string WebAppSubnetId)> DeployStarterNetworkAsync(
        InfrastructureOptions options,
        DeploymentNames names,
        ResolverPlanChoice resolverPlan,
        string? location,
        CancellationToken cancellationToken)
    {
        var (vnetPrefix, resolverSubnetPrefix, webAppSubnetPrefix) = AzureBootstrapService.ComputeStarterNetworkPrefixes(options.VnetAddressPrefix);
        var planName = resolverPlan == ResolverPlanChoice.ElasticPremium ? "ElasticPremium" : "FlexConsumption";

        var args = new List<string>
        {
            "deployment", "group", "create",
            "--resource-group", options.ResourceGroupName,
            "--template-file", _context.NetworkBicepPath,
            "--parameters",
            $"solutionId={names.SolutionId}",
            $"environment={names.Environment}",
            $"resolverPlan={planName}",
            $"vnetAddressPrefix={vnetPrefix}",
            $"resolverSubnetPrefix={resolverSubnetPrefix}",
            $"webAppSubnetPrefix={webAppSubnetPrefix}",
            "--query", "properties.outputs",
            "--output", "json",
        };

        if (!string.IsNullOrWhiteSpace(location))
        {
            args.Insert(args.IndexOf("--query"), $"locationParam={location}");
        }

        CliOutput.WriteLine(
            $"Deploying starter VNet '{StarterVnetName(names)}' ({vnetPrefix}) with delegated subnets and NAT Gateway...");

        using var outputs = await _az.CaptureJsonAsync(
            args,
            cancellationToken,
            $"Failed to deploy starter network template '{_context.NetworkBicepPath}'.").ConfigureAwait(false);

        var root = outputs.RootElement;
        var resolverSubnetId = root.TryGetProperty("resolverSubnetId", out var resProp) && resProp.TryGetProperty("value", out var resVal)
            ? resVal.GetString()
            : null;
        var webAppSubnetId = root.TryGetProperty("webAppSubnetId", out var webProp) && webProp.TryGetProperty("value", out var webVal)
            ? webVal.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(resolverSubnetId) || string.IsNullOrWhiteSpace(webAppSubnetId))
        {
            throw new CommandException(
                "Starter network deployment did not return 'resolverSubnetId' and 'webAppSubnetId' outputs.");
        }

        return (resolverSubnetId, webAppSubnetId);
    }

    private sealed record ServiceBusDeployment(string? Sku, int? Capacity, string? NamespaceName);

    /// <summary>The two app subnets a public provisioned SQL server admits.</summary>
    private sealed record AppSubnets(string ResolverSubnetId, string WebAppSubnetId);

    /// <summary>
    /// A provisioned SQL server's settings for this run: its Entra administrator, whether SQL
    /// authentication is off (new servers, and servers already switched), whether the admin
    /// credentials are still sent, and the app subnets in public mode.
    /// </summary>
    private sealed record SqlDeployment(SqlEntraAdmin Admin, bool EntraOnly, bool SendCredentials, AppSubnets? Subnets, SqlDatabaseSizePlan DatabaseSize);

    private sealed record WebAppInputs(string AppInsightsAppId, string CosmosAccountEndpoint, string ServiceBusFullyQualifiedNamespace);

    private sealed record ResolvedNetwork(
        bool AllowPublicAccess,
        string PrivateEndpointSubnetId,
        string ResolverSubnetId,
        string WebAppSubnetId,
        string PrivateEndpointLocation,
        PrivateDnsModeChoice DnsMode,
        string? DnsZoneScope,
        IReadOnlyList<string> DnsLinkVnetIds);
}
