#pragma warning disable CA1707, CA2007

using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// --create-network on a deployment that already recorded its app subnets: the starter network's
/// own pair is used as it is, any other subnet stops the run before anything changes.
/// </summary>
[TestClass]
[DoNotParallelize]
public class StarterNetworkRecordedSubnetsTests
{
    private const string ModeTag = "nimbus-network-mode";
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
        fake.Tags[ModeTag] = recordedMode;
        var options = CreateNetworkOptions() with { Network = new NetworkOptions(Mode: NetworkModeChoice.Public) };

        var error = await RefusedBeforeAnyChange(fake, options);

        Assert.Contains(SqlDeploymentFake.ResolverSubnet, error.Message, StringComparison.Ordinal);
        Assert.Contains(SqlDeploymentFake.WebAppSubnet, error.Message, StringComparison.Ordinal);
        Assert.Contains($"replace --create-network with --resolver-subnet-id {SqlDeploymentFake.ResolverSubnet} --webapp-subnet-id {SqlDeploymentFake.WebAppSubnet}", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("--vnet-address-prefix", error.Message, StringComparison.Ordinal);
        Assert.Contains($"--resolver-subnet-id {StarterResolverSubnet} --webapp-subnet-id {StarterWebAppSubnet}", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(SqlDeploymentFake.ResolverSubnet, StarterWebAppSubnet)]
    [DataRow(StarterResolverSubnet, SqlDeploymentFake.WebAppSubnet)]
    public async Task CreateNetwork_refuses_when_one_recorded_subnet_is_not_the_starter_networks(string resolverSubnet, string webAppSubnet)
    {
        var fake = StarterNetworkFake().WithPublicSubnetsRecorded();
        fake.Tags[ResolverSubnetTag] = resolverSubnet;
        fake.Tags[WebAppSubnetTag] = webAppSubnet;

        await RefusedBeforeAnyChange(fake, CreateNetworkOptions());
    }

    [TestMethod]
    [DataRow(ResolverSubnetTag, StarterResolverSubnet, WebAppSubnetTag, StarterWebAppSubnet)]
    [DataRow(WebAppSubnetTag, StarterWebAppSubnet, ResolverSubnetTag, StarterResolverSubnet)]
    [DataRow(ResolverSubnetTag, SqlDeploymentFake.ResolverSubnet, WebAppSubnetTag, null)]
    [DataRow(WebAppSubnetTag, SqlDeploymentFake.WebAppSubnet, ResolverSubnetTag, null)]
    public async Task CreateNetwork_refuses_an_incomplete_record_and_names_the_missing_tag(string recordedTag, string recordedSubnet, string missingTag, string? restoredSubnet)
    {
        var fake = StarterNetworkFake().WithPublicSubnetsRecorded();
        fake.Tags[recordedTag] = recordedSubnet;
        fake.Tags.Remove(missingTag);

        var error = await RefusedBeforeAnyChange(fake, CreateNetworkOptions());

        Assert.Contains($"has the tag {recordedTag} ('{recordedSubnet}') but not {missingTag}", error.Message, StringComparison.Ordinal);
        Assert.Contains($"remove {recordedTag} too", error.Message, StringComparison.Ordinal);
        Assert.Contains("replace --create-network with both --resolver-subnet-id and --webapp-subnet-id", error.Message, StringComparison.OrdinalIgnoreCase);

        if (restoredSubnet is null)
        {
            // No value of the missing tag makes this the starter network's pair.
            Assert.DoesNotContain("restore", error.Message, StringComparison.OrdinalIgnoreCase);
            return;
        }

        var subnetName = restoredSubnet[(restoredSubnet.LastIndexOf('/') + 1)..];
        Assert.Contains($"uses the starter network's own subnet {subnetName}, restore the tag {missingTag} with '{restoredSubnet}'", error.Message, StringComparison.Ordinal);
        fake.Tags[missingTag] = restoredSubnet;
        await fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None);
        Assert.AreEqual(0, NetworkDeployments(fake));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task The_refusal_says_to_drop_the_address_range_with_the_flag(bool completeRecord)
    {
        var fake = StarterNetworkFake().WithPublicSubnetsRecorded();
        if (!completeRecord)
        {
            fake.Tags.Remove(WebAppSubnetTag);
        }

        var error = await RefusedBeforeAnyChange(fake, CreateNetworkOptions() with { VnetAddressPrefix = "10.80.0.0/22" });

        Assert.Contains("remove --vnet-address-prefix", error.Message, StringComparison.Ordinal);
        Assert.Contains("clear VnetAddressPrefix", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task The_advice_to_restore_a_tag_says_when_the_address_range_must_go_too()
    {
        var fake = RecordedStarterPair("10.42.0.0/22");
        fake.Tags.Remove(WebAppSubnetTag);
        var options = CreateNetworkOptions() with { VnetAddressPrefix = "10.80.0.0/22" };

        var error = await RefusedBeforeAnyChange(fake, options);
        Assert.Contains("and remove --vnet-address-prefix (in an AppHost, clear VnetAddressPrefix) if the network does not have that range", error.Message, StringComparison.Ordinal);

        fake.Tags[WebAppSubnetTag] = StarterWebAppSubnet;
        await RefusedBeforeAnyChange(fake, options);
        await fake.Deployer().ApplyAsync(options with { VnetAddressPrefix = null }, CancellationToken.None);
        Assert.AreEqual(0, NetworkDeployments(fake));
    }

    [TestMethod]
    public async Task CreateNetwork_refuses_recorded_customer_subnets_when_the_mode_tag_is_missing()
    {
        var fake = StarterNetworkFake().WithPublicSubnetsRecorded();
        fake.Tags.Remove(ModeTag);

        await RefusedBeforeAnyChange(fake, CreateNetworkOptions());
    }

    [TestMethod]
    public async Task Rerun_uses_the_recorded_starter_subnets_when_the_mode_tag_is_missing()
    {
        var fake = StarterNetworkFake();
        await fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None);
        fake.Tags.Remove(ModeTag);

        await fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None);

        Assert.AreEqual(1, NetworkDeployments(fake));
        Assert.AreEqual(StarterWebAppSubnet, fake.SiteSubnets[SqlDeploymentFake.WebApp]);
        Assert.AreEqual("public", fake.Tags[ModeTag]);
    }

    [TestMethod]
    public async Task CreateNetwork_accepts_the_recorded_starter_subnets_in_another_casing()
    {
        // Azure answers resource ids in varying casing.
        var fake = StarterNetworkFake().WithPublicSubnetsRecorded();
        fake.Tags[ResolverSubnetTag] = StarterResolverSubnet.Replace("resourceGroups/rg-nimbus-dev", "resourcegroups/RG-NimBus-Dev", StringComparison.Ordinal);
        fake.Tags[WebAppSubnetTag] = StarterWebAppSubnet.Replace("resourceGroups/rg-nimbus-dev", "resourcegroups/RG-NimBus-Dev", StringComparison.Ordinal);

        await fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None);

        Assert.AreEqual(StarterResolverSubnet, fake.SiteSubnets[SqlDeploymentFake.ResolverApp], ignoreCase: true);
        Assert.AreEqual(StarterWebAppSubnet, fake.SiteSubnets[SqlDeploymentFake.WebApp], ignoreCase: true);
        Assert.AreEqual(0, NetworkDeployments(fake));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(ModeTag)]
    [DataRow(WebAppSubnetTag)]
    public async Task Both_ways_out_the_refusal_names_deploy(string? missingTag)
    {
        var fake = StarterNetworkFake().WithPublicSubnetsRecorded();
        if (missingTag is not null)
        {
            fake.Tags.Remove(missingTag);
        }

        // Naming the recorded pair keeps the apps where they are.
        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);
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
    [DataRow("10.80.0.0/22", "10.80.0.0/22")]
    [DataRow("10.80.0.0/22", " 10.80.1.7/22 ")]
    [DataRow("10.80.0.0/22", null)]
    [DataRow(null, null)]
    [DataRow(null, "10.42.0.0/22")]
    public async Task Rerun_with_the_same_address_range_or_none_uses_the_starter_network_without_deploying_it(string? firstRange, string? rerunRange)
    {
        var fake = StarterNetworkFake();
        await fake.Deployer().ApplyAsync(CreateNetworkOptions() with { VnetAddressPrefix = firstRange }, CancellationToken.None);
        Assert.AreEqual(1, NetworkDeployments(fake));

        await fake.Deployer().ApplyAsync(CreateNetworkOptions() with { VnetAddressPrefix = rerunRange }, CancellationToken.None);

        Assert.AreEqual(1, NetworkDeployments(fake));
        Assert.AreEqual(2, fake.CoreDeployments.Count());
        Assert.AreEqual(StarterResolverSubnet, SqlDeploymentFake.Parameter(fake.CoreDeployments.Last(), "resolverSubnetId"));
        Assert.AreEqual(StarterWebAppSubnet, SqlDeploymentFake.Parameter(fake.WebAppDeployments.Last(), "managementSubnetId"));
    }

    [TestMethod]
    public async Task Rerun_says_in_one_line_that_the_starter_network_is_not_deployed_again()
    {
        var fake = StarterNetworkFake();
        await fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None);
        var output = new StringWriter();
        var originalOut = Console.Out;
        Console.SetOut(output);
        try
        {
            await fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None);
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        var line = output.ToString().Split(Environment.NewLine).Single(l => l.Contains("starter", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("'vnet-nimbus-dev'", line, StringComparison.Ordinal);
        Assert.Contains("not deployed again", line, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("10.80.0.0/22", "10.90.0.0/22")]
    [DataRow("10.80.0.0/22", "10.80.0.0/21")]
    [DataRow(null, "10.80.0.0/22")]
    public async Task Rerun_with_another_address_range_is_refused_before_anything_is_deployed(string? firstRange, string rerunRange)
    {
        var fake = StarterNetworkFake();
        await fake.Deployer().ApplyAsync(CreateNetworkOptions() with { VnetAddressPrefix = firstRange }, CancellationToken.None);

        var error = await RefusedBeforeAnyChange(fake, CreateNetworkOptions() with { VnetAddressPrefix = rerunRange });

        Assert.Contains(rerunRange, error.Message, StringComparison.Ordinal);
        Assert.Contains(firstRange ?? "10.42.0.0/22", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Rerun_accepts_the_first_range_after_the_network_was_given_another_one_too()
    {
        var fake = RecordedStarterPair("10.99.0.0/24", "10.42.0.0/22");

        await fake.Deployer().ApplyAsync(CreateNetworkOptions() with { VnetAddressPrefix = "10.42.0.0/22" }, CancellationToken.None);

        Assert.AreEqual(0, NetworkDeployments(fake));
        Assert.AreEqual(StarterWebAppSubnet, fake.SiteSubnets[SqlDeploymentFake.WebApp]);
    }

    [TestMethod]
    public async Task The_range_refusal_names_all_ranges_and_advises_only_to_drop_the_option()
    {
        // nb itself does not accept the /24, so passing a range of this network is no advice.
        var fake = RecordedStarterPair("10.99.0.0/24", "10.42.0.0/22");

        var error = await RefusedBeforeAnyChange(fake, CreateNetworkOptions() with { VnetAddressPrefix = "10.80.0.0/22" });

        Assert.Contains("(10.99.0.0/24, 10.42.0.0/22)", error.Message, StringComparison.Ordinal);
        Assert.Contains("Remove --vnet-address-prefix", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("pass a range", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Rerun_with_a_range_says_so_when_the_network_reports_no_address_space()
    {
        var fake = RecordedStarterPair();

        var error = await RefusedBeforeAnyChange(fake, CreateNetworkOptions() with { VnetAddressPrefix = "10.42.0.0/22" });

        Assert.Contains($"Azure reported no address space for the starter network '{StarterVnet}'", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("()", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("pass a range", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("10.42.0.0/22", "Could not read the address space of the starter network '" + StarterVnet + "'")]
    [DataRow(null, "Could not read the subnet '" + StarterResolverSubnet + "'")]
    public async Task Rerun_stops_when_the_recorded_starter_network_cannot_be_read(string? range, string expected)
    {
        var fake = RecordedStarterPair();
        fake.FailWhen = args => args.Contains("network") && args.Contains("show");

        var error = await RefusedBeforeAnyChange(fake, CreateNetworkOptions() with { VnetAddressPrefix = range });

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task First_run_interrupted_before_the_subnets_are_recorded_deploys_the_starter_network_again()
    {
        var fake = StarterNetworkFake();
        fake.InterruptWhen = args => args.Contains("tag", StringComparer.Ordinal) && args.Contains("update", StringComparer.Ordinal);
        await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None));
        Assert.AreEqual(1, NetworkDeployments(fake));
        Assert.IsEmpty(fake.CoreDeployments);

        fake.InterruptWhen = null;
        await fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None);

        Assert.AreEqual(2, NetworkDeployments(fake));
        Assert.AreEqual(StarterWebAppSubnet, fake.SiteSubnets[SqlDeploymentFake.WebApp]);
    }

    [TestMethod]
    public async Task Removing_the_two_recorded_subnet_tags_deploys_the_starter_network_again()
    {
        var fake = StarterNetworkFake();
        await fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None);
        fake.Tags.Remove(ResolverSubnetTag);
        fake.Tags.Remove(WebAppSubnetTag);

        await fake.Deployer().ApplyAsync(CreateNetworkOptions(), CancellationToken.None);

        Assert.AreEqual(2, NetworkDeployments(fake));
        Assert.AreEqual(StarterResolverSubnet, fake.Tags[ResolverSubnetTag]);
        Assert.AreEqual(StarterWebAppSubnet, fake.Tags[WebAppSubnetTag]);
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

    // Looks at the commands the refused run issued: the starter network deployment is not in the
    // list of recorded deployments.
    private static async Task<CommandException> RefusedBeforeAnyChange(SqlDeploymentFake fake, InfrastructureOptions options)
    {
        var earlierCommands = fake.Commands.Count;

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(options, CancellationToken.None));

        var issued = fake.Commands.Skip(earlierCommands).ToList();
        Assert.IsNotEmpty(issued);
        Assert.IsFalse(issued.Any(SqlManagedIdentityDeployerTests.IsDeployment), "The refused run started a deployment.");
        Assert.IsFalse(issued.Any(command => command.Contains("tag") && command.Contains("update")), "The refused run changed a tag.");
        return error;
    }

    private static int NetworkDeployments(SqlDeploymentFake fake) =>
        fake.Commands.Count(command => command.Any(IsNetworkTemplate));

    private static bool IsNetworkTemplate(string argument) =>
        argument.EndsWith("deploy.network.bicep", StringComparison.OrdinalIgnoreCase);

    private static SqlDeploymentFake RecordedStarterPair(params string[] addressSpace)
    {
        var fake = StarterNetworkFake(addressSpace).WithPublicSubnetsRecorded();
        fake.Tags[ResolverSubnetTag] = StarterResolverSubnet;
        fake.Tags[WebAppSubnetTag] = StarterWebAppSubnet;
        return fake;
    }

    // The customer subnets the fake already has, plus the starter network: its deployment sets the
    // address space that a later read of the virtual network answers.
    private static SqlDeploymentFake StarterNetworkFake(params string[] addressSpace)
    {
        const string RangeParameter = "vnetAddressPrefix=";
        var fake = new SqlDeploymentFake();
        fake.Subnets[StarterResolverSubnet] = new FakeSubnet("snet-resolver", "Microsoft.App/environments", new[] { "Microsoft.Sql" }, "westeurope");
        fake.Subnets[StarterWebAppSubnet] = new FakeSubnet("snet-webapp", "Microsoft.Web/serverFarms", new[] { "Microsoft.Sql" }, "westeurope");
        var respond = fake.Cli.Responder;
        fake.Cli.Responder = args =>
        {
            if (args.Any(IsNetworkTemplate))
            {
                addressSpace = [args.Single(a => a.StartsWith(RangeParameter, StringComparison.Ordinal))[RangeParameter.Length..]];
                return $$"""{ "resolverSubnetId": { "value": "{{StarterResolverSubnet}}" }, "webAppSubnetId": { "value": "{{StarterWebAppSubnet}}" } }""";
            }

            return SqlDeploymentFake.ValueOf(args, "--ids") == StarterVnet && SqlDeploymentFake.ValueOf(args, "--query") == "addressSpace.addressPrefixes"
                ? JsonSerializer.Serialize(addressSpace)
                : respond?.Invoke(args);
        };
        return fake;
    }
}
