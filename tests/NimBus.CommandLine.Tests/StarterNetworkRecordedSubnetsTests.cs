#pragma warning disable CA1707, CA2007

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// --create-network on a deployment that already recorded its app subnets: the starter network's
/// own pair may be deployed again, any other subnet stops the run before anything changes.
/// </summary>
[TestClass]
public class StarterNetworkRecordedSubnetsTests
{
    private const string ResolverSubnetTag = "nimbus-network-resolver-subnet";
    private const string WebAppSubnetTag = "nimbus-network-webapp-subnet";

    private const string StarterVnet =
        "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-nimbus-dev/providers/Microsoft.Network/virtualNetworks/vnet-nimbus-dev";

    private const string StarterResolverSubnet = StarterVnet + "/subnets/snet-resolver";
    private const string StarterWebAppSubnet = StarterVnet + "/subnets/snet-webapp";

    [TestMethod]
    [DataRow("public")]
    [DataRow("private")]
    public async Task CreateNetwork_refuses_recorded_customer_subnets_before_anything_is_deployed(string recordedMode)
    {
        // Recorded as private, the run leaves private mode, where the apps keep their subnets too.
        var fake = StarterNetworkFake().WithPublicSubnetsRecorded();
        fake.Tags["nimbus-network-mode"] = recordedMode;
        var tags = new Dictionary<string, string>(fake.Tags);
        var options = CreateNetworkOptions() with { Network = new NetworkOptions(Mode: NetworkModeChoice.Public) };

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(options, CancellationToken.None));

        Assert.Contains(SqlDeploymentFake.ResolverSubnet, error.Message, StringComparison.Ordinal);
        Assert.Contains(SqlDeploymentFake.WebAppSubnet, error.Message, StringComparison.Ordinal);
        Assert.Contains("remove --create-network", error.Message, StringComparison.Ordinal);
        Assert.Contains($"--resolver-subnet-id {StarterResolverSubnet} --webapp-subnet-id {StarterWebAppSubnet}", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(fake.Deployments);
        CollectionAssert.AreEquivalent(tags, fake.Tags);
    }

    [TestMethod]
    [DataRow(SqlDeploymentFake.ResolverSubnet, StarterWebAppSubnet)]
    [DataRow(StarterResolverSubnet, SqlDeploymentFake.WebAppSubnet)]
    [DataRow(null, SqlDeploymentFake.WebAppSubnet)]
    public async Task CreateNetwork_refuses_when_one_recorded_subnet_is_not_the_starter_networks(string? resolverSubnet, string webAppSubnet)
    {
        var fake = StarterNetworkFake().WithPublicSubnetsRecorded();
        fake.Tags[WebAppSubnetTag] = webAppSubnet;
        if (resolverSubnet is null)
        {
            fake.Tags.Remove(ResolverSubnetTag);
        }
        else
        {
            fake.Tags[ResolverSubnetTag] = resolverSubnet;
        }

        await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None));

        Assert.IsEmpty(fake.Deployments);
    }

    [TestMethod]
    public async Task CreateNetwork_accepts_the_recorded_starter_subnets_in_another_casing()
    {
        // Azure answers resource ids in varying casing.
        var fake = StarterNetworkFake().WithPublicSubnetsRecorded();
        fake.Tags[ResolverSubnetTag] = StarterResolverSubnet.Replace("resourceGroups/rg-nimbus-dev", "resourcegroups/RG-NimBus-Dev", StringComparison.Ordinal);
        fake.Tags[WebAppSubnetTag] = StarterWebAppSubnet.Replace("resourceGroups/rg-nimbus-dev", "resourcegroups/RG-NimBus-Dev", StringComparison.Ordinal);

        await fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None);

        Assert.AreEqual(StarterResolverSubnet, fake.SiteSubnets[SqlDeploymentFake.ResolverApp]);
        Assert.AreEqual(StarterWebAppSubnet, fake.SiteSubnets[SqlDeploymentFake.WebApp]);
    }

    [TestMethod]
    public async Task Both_ways_out_the_refusal_names_deploy()
    {
        var fake = StarterNetworkFake().WithPublicSubnetsRecorded();

        // Without the flag the recorded subnets stay.
        await fake.Deployer().ApplyAsync(CreateNetworkOptions() with { CreateNetwork = false }, CancellationToken.None);
        Assert.AreEqual(SqlDeploymentFake.ResolverSubnet, fake.SiteSubnets[SqlDeploymentFake.ResolverApp]);
        Assert.AreEqual(SqlDeploymentFake.WebAppSubnet, fake.SiteSubnets[SqlDeploymentFake.WebApp]);

        // Naming the starter pair moves the apps, after which the flag is accepted again.
        await fake.Deployer().ApplyAsync(
            SqlDeploymentFake.Options(new NetworkOptions(ResolverSubnetId: StarterResolverSubnet, WebAppSubnetId: StarterWebAppSubnet)),
            CancellationToken.None);
        Assert.AreEqual(StarterResolverSubnet, fake.Tags[ResolverSubnetTag]);
        Assert.AreEqual(StarterWebAppSubnet, fake.SiteSubnets[SqlDeploymentFake.WebApp]);

        await fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None);
        Assert.AreEqual(StarterWebAppSubnet, fake.SiteSubnets[SqlDeploymentFake.WebApp]);
    }

    [TestMethod]
    public void Network_bicep_template_uses_the_names_the_refusal_compares_with()
    {
        var template = File.ReadAllText(new CommandContext(null).NetworkBicepPath);

        Assert.Contains("var vnetName = 'vnet-${solutionId}-${environment}'", template, StringComparison.Ordinal);
        Assert.Contains("name: 'snet-resolver'", template, StringComparison.Ordinal);
        Assert.Contains("name: 'snet-webapp'", template, StringComparison.Ordinal);
    }

    private static InfrastructureOptions CreateNetworkOptions() =>
        SqlDeploymentFake.Options() with { Network = NetworkOptions.None, CreateNetwork = true };

    // The customer subnets the fake already has, plus the starter network deployment and its subnets.
    private static SqlDeploymentFake StarterNetworkFake()
    {
        var fake = new SqlDeploymentFake();
        fake.Subnets[StarterResolverSubnet] = new FakeSubnet("snet-resolver", "Microsoft.App/environments", new[] { "Microsoft.Sql" }, "westeurope");
        fake.Subnets[StarterWebAppSubnet] = new FakeSubnet("snet-webapp", "Microsoft.Web/serverFarms", new[] { "Microsoft.Sql" }, "westeurope");
        var respond = fake.Cli.Responder;
        fake.Cli.Responder = args => args.Any(a => a.EndsWith("deploy.network.bicep", StringComparison.OrdinalIgnoreCase))
            ? $$"""{ "resolverSubnetId": { "value": "{{StarterResolverSubnet}}" }, "webAppSubnetId": { "value": "{{StarterWebAppSubnet}}" } }"""
            : respond?.Invoke(args);
        return fake;
    }
}
