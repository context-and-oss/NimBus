#pragma warning disable CA1707, CA2007

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public class StarterNetworkDeployerTests
{
    private const string StarterResolverSubnetId =
        "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-nimbus-dev/providers/Microsoft.Network/virtualNetworks/vnet-nimbus-dev/subnets/snet-resolver";

    private const string StarterWebAppSubnetId =
        "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-nimbus-dev/providers/Microsoft.Network/virtualNetworks/vnet-nimbus-dev/subnets/snet-webapp";

    [TestMethod]
    [DataRow(null, "10.42.0.0/22", "10.42.0.0/24", "10.42.1.0/24")]
    [DataRow("10.80.0.0/22", "10.80.0.0/22", "10.80.0.0/24", "10.80.1.0/24")]
    [DataRow("172.16.4.5/23", "172.16.4.0/23", "172.16.4.0/24", "172.16.5.0/24")]
    public void ComputeStarterNetworkPrefixes_derives_two_slash24_subnets(
        string? input,
        string expectedVnet,
        string expectedResolver,
        string expectedWebApp)
    {
        var (vnet, resolver, webApp) = AzureBootstrapService.ComputeStarterNetworkPrefixes(input);
        Assert.AreEqual(expectedVnet, vnet);
        Assert.AreEqual(expectedResolver, resolver);
        Assert.AreEqual(expectedWebApp, webApp);
    }

    [TestMethod]
    [DataRow("not-a-cidr")]
    [DataRow("10.42.0.0/24")]
    [DataRow("10.42.0.0/30")]
    [DataRow("::1/64")]
    public void ComputeStarterNetworkPrefixes_rejects_invalid_or_too_small_prefixes(string invalid)
    {
        Assert.Throws<CommandException>(() => AzureBootstrapService.ComputeStarterNetworkPrefixes(invalid));
    }

    [TestMethod]
    public async Task CreateNetwork_fails_fast_for_cosmos_storage()
    {
        var az = new RecordingAzureCliRunner();
        var deployer = new InfrastructureDeployer(new CommandContext(null), az);

        var options = new InfrastructureOptions(
            "nimbus",
            "dev",
            "rg-nimbus-dev",
            ResourceNamePostFix: null,
            Location: "northeurope",
            WebAppVersion: "1.0.0",
            StorageProvider: StorageProviderChoice.Cosmos,
            CreateNetwork: true);

        await Assert.ThrowsExactlyAsync<CommandException>(() => deployer.ApplyAsync(options, CancellationToken.None));
        Assert.IsEmpty(az.Commands);
    }

    [TestMethod]
    public async Task CreateNetwork_fails_fast_when_combined_with_private_mode_or_explicit_subnets()
    {
        var az = new RecordingAzureCliRunner();
        var deployer = new InfrastructureDeployer(new CommandContext(null), az);

        var privateOptions = new InfrastructureOptions(
            "nimbus",
            "dev",
            "rg-nimbus-dev",
            ResourceNamePostFix: null,
            Location: "northeurope",
            WebAppVersion: "1.0.0",
            StorageProvider: StorageProviderChoice.SqlServer,
            SqlMode: SqlProvisioningMode.Provision,
            Network: new NetworkOptions(Mode: NetworkModeChoice.Private),
            CreateNetwork: true);

        await Assert.ThrowsExactlyAsync<CommandException>(() => deployer.ApplyAsync(privateOptions, CancellationToken.None));

        var explicitSubnetOptions = privateOptions with
        {
            Network = new NetworkOptions(ResolverSubnetId: StarterResolverSubnetId),
        };

        await Assert.ThrowsExactlyAsync<CommandException>(() => deployer.ApplyAsync(explicitSubnetOptions, CancellationToken.None));
        Assert.IsEmpty(az.Commands);
    }

    [TestMethod]
    public async Task VnetAddressPrefix_without_CreateNetwork_fails_fast()
    {
        var az = new RecordingAzureCliRunner();
        var deployer = new InfrastructureDeployer(new CommandContext(null), az);

        var options = new InfrastructureOptions(
            "nimbus",
            "dev",
            "rg-nimbus-dev",
            ResourceNamePostFix: null,
            Location: "northeurope",
            WebAppVersion: "1.0.0",
            StorageProvider: StorageProviderChoice.SqlServer,
            SqlMode: SqlProvisioningMode.Provision,
            VnetAddressPrefix: "10.90.0.0/22");

        await Assert.ThrowsExactlyAsync<CommandException>(() => deployer.ApplyAsync(options, CancellationToken.None));
        Assert.IsEmpty(az.Commands);
    }

    [TestMethod]
    public async Task CreateNetwork_deploys_network_bicep_and_wires_subnets_into_core_and_webapp()
    {
        var fake = new SqlDeploymentFake();
        RespondAsStarterNetwork(fake);

        var options = SqlDeploymentFake.Options() with
        {
            Network = NetworkOptions.None,
            CreateNetwork = true,
            VnetAddressPrefix = "10.50.0.0/22",
        };

        await fake.Deployer().ApplyAsync(options, CancellationToken.None);

        var networkCmd = fake.Commands.Single(c => c.Any(a => a.EndsWith("deploy.network.bicep", StringComparison.OrdinalIgnoreCase)));
        CollectionAssert.Contains(networkCmd.ToArray(), "vnetAddressPrefix=10.50.0.0/22");
        CollectionAssert.Contains(networkCmd.ToArray(), "resolverSubnetPrefix=10.50.0.0/24");
        CollectionAssert.Contains(networkCmd.ToArray(), "webAppSubnetPrefix=10.50.1.0/24");
        CollectionAssert.Contains(networkCmd.ToArray(), "resolverPlan=FlexConsumption");

        var core = fake.CoreDeployments.Single();
        Assert.AreEqual(StarterResolverSubnetId, SqlDeploymentFake.Parameter(core, "resolverSubnetId"));
        Assert.AreEqual(StarterWebAppSubnetId, SqlDeploymentFake.Parameter(core, "managementSubnetId"));

        var webApp = fake.WebAppDeployments.Single();
        Assert.AreEqual(StarterWebAppSubnetId, SqlDeploymentFake.Parameter(webApp, "managementSubnetId"));

        Assert.AreEqual(StarterResolverSubnetId, fake.Tags["nimbus-network-resolver-subnet"]);
        Assert.AreEqual(StarterWebAppSubnetId, fake.Tags["nimbus-network-webapp-subnet"]);
    }

    [TestMethod]
    public async Task CreateNetwork_rerun_after_the_subnets_are_recorded_reuses_the_starter_network()
    {
        // A pipeline passes the same flags on every run. The first run records the starter
        // subnets on the resource group; the second must not read them back as explicit
        // --resolver-subnet-id / --webapp-subnet-id and refuse them as private-only options.
        var fake = new SqlDeploymentFake();
        RespondAsStarterNetwork(fake);
        var options = SqlDeploymentFake.Options() with
        {
            Network = NetworkOptions.None,
            CreateNetwork = true,
        };

        await fake.Deployer().ApplyAsync(options, CancellationToken.None);
        Assert.AreEqual(StarterResolverSubnetId, fake.Tags["nimbus-network-resolver-subnet"]);

        await fake.Deployer().ApplyAsync(options, CancellationToken.None);

        Assert.AreEqual(1, fake.Commands.Count(c => c.Any(a => a.EndsWith("deploy.network.bicep", StringComparison.OrdinalIgnoreCase))));
        var secondCore = fake.CoreDeployments.Last();
        Assert.AreEqual(StarterResolverSubnetId, SqlDeploymentFake.Parameter(secondCore, "resolverSubnetId"));
        Assert.AreEqual(StarterWebAppSubnetId, SqlDeploymentFake.Parameter(secondCore, "managementSubnetId"));
        Assert.AreEqual(StarterWebAppSubnetId, SqlDeploymentFake.Parameter(fake.WebAppDeployments.Last(), "managementSubnetId"));
        Assert.AreEqual(StarterResolverSubnetId, fake.Tags["nimbus-network-resolver-subnet"]);
        Assert.AreEqual(StarterWebAppSubnetId, fake.Tags["nimbus-network-webapp-subnet"]);
    }

    [TestMethod]
    public async Task CreateNetwork_does_not_deploy_network_bicep_when_management_plan_sku_is_invalid()
    {
        var fake = new SqlDeploymentFake();
        var options = SqlDeploymentFake.Options() with
        {
            Network = NetworkOptions.None,
            CreateNetwork = true,
            ManagementPlanSku = "F1",
        };

        await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(options, CancellationToken.None));
        Assert.IsFalse(fake.Commands.Any(c => c.Any(a => a.EndsWith("deploy.network.bicep", StringComparison.OrdinalIgnoreCase))),
            "Starter network must not be deployed when preflight SKU validation fails.");
    }

    [TestMethod]
    public async Task CreateNetwork_does_not_deploy_network_bicep_when_existing_sql_auth_server_lacks_credentials()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        var options = SqlDeploymentFake.Options() with
        {
            Network = NetworkOptions.None,
            CreateNetwork = true,
            SqlAdminLogin = null,
            SqlAdminPassword = null,
        };

        await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(options, CancellationToken.None));
        Assert.IsFalse(fake.Commands.Any(c => c.Any(a => a.EndsWith("deploy.network.bicep", StringComparison.OrdinalIgnoreCase))),
            "Starter network must not be deployed when SQL credential validation fails.");
    }

    [TestMethod]
    public void Network_bicep_template_declares_delegated_subnets_sql_endpoints_and_nat_gateway()
    {
        var context = new CommandContext(null);
        Assert.IsTrue(File.Exists(context.NetworkBicepPath), $"missing {context.NetworkBicepPath}");

        var template = File.ReadAllText(context.NetworkBicepPath);
        Assert.Contains("Microsoft.Network/natGateways", template, StringComparison.Ordinal);
        Assert.Contains("Microsoft.App/environments", template, StringComparison.Ordinal);
        Assert.Contains("Microsoft.Web/serverFarms", template, StringComparison.Ordinal);
        Assert.Contains("Microsoft.Sql", template, StringComparison.Ordinal);
        Assert.Contains("output resolverSubnetId string", template, StringComparison.Ordinal);
        Assert.Contains("output webAppSubnetId string", template, StringComparison.Ordinal);
    }

    // Answers the starter network deployment with the two starter subnets, and the subnet and
    // VNet reads that validate them.
    private static void RespondAsStarterNetwork(SqlDeploymentFake fake)
    {
        var originalResponder = fake.Cli.Responder;
        fake.Cli.Responder = args =>
        {
            if (args.Contains("deploy.network.bicep", StringComparer.OrdinalIgnoreCase)
                || args.Any(a => a.EndsWith("deploy.network.bicep", StringComparison.OrdinalIgnoreCase)))
            {
                return $$"""
                    {
                      "vnetId": { "value": "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-nimbus-dev/providers/Microsoft.Network/virtualNetworks/vnet-nimbus-dev" },
                      "resolverSubnetId": { "value": "{{StarterResolverSubnetId}}" },
                      "webAppSubnetId": { "value": "{{StarterWebAppSubnetId}}" }
                    }
                    """;
            }

            if (args.Contains("subnet", StringComparer.Ordinal) && args.Contains("show", StringComparer.Ordinal))
            {
                var isResolver = args.Any(a => a.Contains("snet-resolver", StringComparison.OrdinalIgnoreCase));
                var delegation = isResolver ? "Microsoft.App/environments" : "Microsoft.Web/serverFarms";
                var name = isResolver ? "snet-resolver" : "snet-webapp";
                return $$"""
                    {
                      "name": "{{name}}",
                      "delegations": [ "{{delegation}}" ],
                      "serviceEndpoints": [ "Microsoft.Sql" ]
                    }
                    """;
            }

            if (args.Contains("vnet", StringComparer.Ordinal) && args.Contains("show", StringComparer.Ordinal))
            {
                return "westeurope";
            }

            return originalResponder?.Invoke(args);
        };
    }
}
