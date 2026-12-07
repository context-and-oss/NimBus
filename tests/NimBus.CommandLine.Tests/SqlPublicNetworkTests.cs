#pragma warning disable CA1707, CA2007

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// The apps' network path to a provisioned SQL server in public mode:
/// both apps join customer subnets and the server admits exactly those subnets, so the
/// allow-all-Azure rule can go.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class SqlPublicNetworkTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Public_provisioned_sql_without_subnets_is_refused_before_any_deployment(bool existing)
    {
        var fake = existing ? new SqlDeploymentFake().WithPasswordServer() : new SqlDeploymentFake();

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(NetworkOptions.None), CancellationToken.None));

        Assert.Contains("--resolver-subnet-id", error.Message, StringComparison.Ordinal);
        Assert.Contains("--webapp-subnet-id", error.Message, StringComparison.Ordinal);
        Assert.Contains("--network-mode private", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(c => SqlManagedIdentityDeployerTests.IsDeployment(c), fake.Commands);
        Assert.DoesNotContain(c => c.Contains("tag") && c.Contains("update"), fake.Commands);
    }

    [TestMethod]
    public async Task Only_one_subnet_is_refused_too()
    {
        var fake = new SqlDeploymentFake();

        await Assert.ThrowsExactlyAsync<CommandException>(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(new NetworkOptions(ResolverSubnetId: SqlDeploymentFake.ResolverSubnet)), CancellationToken.None));

        Assert.IsEmpty(fake.Deployments);
    }

    [TestMethod]
    public async Task The_same_subnet_twice_is_refused()
    {
        var fake = new SqlDeploymentFake();
        var network = new NetworkOptions(ResolverSubnetId: SqlDeploymentFake.WebAppSubnet, WebAppSubnetId: SqlDeploymentFake.WebAppSubnet);

        await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(network), CancellationToken.None));

        Assert.IsEmpty(fake.Deployments);
    }

    [TestMethod]
    public async Task A_subnet_with_the_wrong_delegation_is_refused_naming_it()
    {
        var fake = new SqlDeploymentFake();
        fake.Subnets[SqlDeploymentFake.ResolverSubnet] = fake.Subnets[SqlDeploymentFake.ResolverSubnet] with { Delegation = "Microsoft.Web/serverFarms" };

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        Assert.Contains(SqlDeploymentFake.ResolverSubnet, error.Message, StringComparison.Ordinal);
        Assert.Contains("Microsoft.App/environments", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(fake.Deployments);
    }

    [TestMethod]
    public async Task A_subnet_without_the_sql_service_endpoint_is_refused_naming_it()
    {
        var fake = new SqlDeploymentFake();
        fake.Subnets[SqlDeploymentFake.WebAppSubnet] = fake.Subnets[SqlDeploymentFake.WebAppSubnet] with { ServiceEndpoints = new[] { "Microsoft.Storage" } };

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        Assert.Contains(SqlDeploymentFake.WebAppSubnet, error.Message, StringComparison.Ordinal);
        Assert.Contains("Microsoft.Sql service endpoint", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(fake.Deployments);
    }

    [TestMethod]
    public async Task A_subnet_outside_the_sql_servers_region_is_refused_naming_it()
    {
        var fake = new SqlDeploymentFake { ServerLocation = "northeurope" }.WithEntraOnlyServer();

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        Assert.Contains(SqlDeploymentFake.ResolverSubnet, error.Message, StringComparison.Ordinal);
        Assert.Contains("northeurope", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(fake.Deployments);
    }

    [TestMethod]
    public async Task A_free_management_plan_is_refused()
    {
        var fake = new SqlDeploymentFake();

        await Assert.ThrowsExactlyAsync<CommandException>(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.Options() with { ManagementPlanSku = "F1" }, CancellationToken.None));

        Assert.IsEmpty(fake.Deployments);
    }

    [TestMethod]
    public async Task The_subnets_reach_both_deployments_and_are_recorded()
    {
        var fake = new SqlDeploymentFake();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        var core = fake.CoreDeployments.Single();
        Assert.AreEqual(SqlDeploymentFake.ResolverSubnet, SqlDeploymentFake.Parameter(core, "resolverSubnetId"));
        Assert.AreEqual(SqlDeploymentFake.WebAppSubnet, SqlDeploymentFake.Parameter(core, "managementSubnetId"));
        Assert.IsNull(SqlDeploymentFake.Parameter(core, "networkMode"));
        Assert.AreEqual(SqlDeploymentFake.WebAppSubnet, SqlDeploymentFake.Parameter(fake.WebAppDeployments.Single(), "managementSubnetId"));
        Assert.AreEqual(SqlDeploymentFake.ResolverSubnet, fake.Tags["nimbus-network-resolver-subnet"]);
        Assert.AreEqual(SqlDeploymentFake.WebAppSubnet, fake.Tags["nimbus-network-webapp-subnet"]);
        Assert.AreEqual("public", fake.Tags["nimbus-network-mode"]);
    }

    [TestMethod]
    public async Task A_rerun_without_the_options_sends_the_recorded_subnets()
    {
        var fake = new SqlDeploymentFake().WithPublicSubnetsRecorded();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(NetworkOptions.None), CancellationToken.None);

        Assert.AreEqual(SqlDeploymentFake.ResolverSubnet, SqlDeploymentFake.Parameter(fake.CoreDeployments.Single(), "resolverSubnetId"));
        Assert.AreEqual(SqlDeploymentFake.WebAppSubnet, SqlDeploymentFake.Parameter(fake.WebAppDeployments.Single(), "managementSubnetId"));
    }

    [TestMethod]
    public async Task The_allow_all_rule_is_deleted_after_the_last_webapp_deployment_once_the_path_is_ready()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        fake.FirewallRules["office"] = "192.0.2.10";

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None);

        var delete = Assert.ContainsSingle(c => c.Contains("firewall-rule") && c.Contains("delete"), fake.Commands);
        Assert.AreEqual("AllowAllWindowsAzureIps", SqlDeploymentFake.ValueOf(delete, "--name"));
        Assert.IsTrue(fake.Commands.IndexOf(delete) > fake.Commands.FindLastIndex(SqlManagedIdentityDeployerTests.IsWebApp));
        Assert.IsTrue(fake.FirewallRules.ContainsKey("office"));
    }

    /// <summary>
    /// Regression: az answers 'functionapp show' for a Flex Consumption app with the site's fields
    /// under 'properties'. The check read the top level only, took the Resolver for not
    /// integrated, kept the allow-all rule and failed every run.
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task The_allow_all_rule_is_deleted_whichever_way_az_reports_the_resolvers_subnet(bool flexConsumption)
    {
        var fake = new SqlDeploymentFake { ResolverOnFlexConsumption = flexConsumption }.WithPasswordServer();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None);

        Assert.IsFalse(fake.FirewallRules.ContainsKey("AllowAllWindowsAzureIps"));
    }

    [TestMethod]
    public async Task The_allow_all_rule_stays_while_a_virtual_network_rule_is_not_ready()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        fake.NewVnetRuleState = "InProgress";

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None));

        Assert.Contains("AllowAllWindowsAzureIps", error.Message, StringComparison.Ordinal);
        Assert.Contains(SqlDeploymentFake.ResolverSubnet, error.Message, StringComparison.Ordinal);
        Assert.Contains("InProgress", error.Message, StringComparison.Ordinal);
        Assert.IsTrue(fake.FirewallRules.ContainsKey("AllowAllWindowsAzureIps"));
        Assert.DoesNotContain(c => c.Contains("firewall-rule") && c.Contains("delete"), fake.Commands);
    }

    [TestMethod]
    public async Task The_allow_all_rule_stays_while_a_site_is_not_on_its_subnet()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        fake.Cli.OnCommand += _ => fake.SiteSubnets.Remove(SqlDeploymentFake.WebApp);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None));

        Assert.Contains(SqlDeploymentFake.WebApp, error.Message, StringComparison.Ordinal);
        Assert.IsTrue(fake.FirewallRules.ContainsKey("AllowAllWindowsAzureIps"));
    }

    /// <summary>
    /// A lookup that fails for any reason but "not found" (authorization, a transient error)
    /// must not read as "the rule is gone": the run fails with az's error and a rerun retries.
    /// </summary>
    [TestMethod]
    public async Task A_failed_allow_all_rule_lookup_fails_the_run_and_leaves_the_rule()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        fake.FailWhen = arguments => IsAllowAllRuleLookup(arguments);
        fake.Cli.ErrorFor = _ => "ERROR: (AuthorizationFailed) The client does not have authorization to perform action 'Microsoft.Sql/servers/firewallRules/read'.";

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None));

        Assert.Contains("AllowAllWindowsAzureIps", error.Message, StringComparison.Ordinal);
        Assert.Contains("AuthorizationFailed", error.Message, StringComparison.Ordinal);
        Assert.IsTrue(fake.FirewallRules.ContainsKey("AllowAllWindowsAzureIps"));
        Assert.DoesNotContain(c => c.Contains("firewall-rule") && c.Contains("delete"), fake.Commands);
    }

    [TestMethod]
    public async Task A_not_found_allow_all_rule_lookup_counts_as_no_rule()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        fake.FirewallRules.Remove("AllowAllWindowsAzureIps");
        fake.FailWhen = arguments => IsAllowAllRuleLookup(arguments);
        fake.Cli.ErrorFor = _ => "ERROR: (ResourceNotFound) The Resource 'Microsoft.Sql/servers/sql-nimbus-dev/firewallRules/AllowAllWindowsAzureIps' under resource group 'rg-nimbus-dev' was not found.";

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None);

        Assert.DoesNotContain(c => c.Contains("firewall-rule") && c.Contains("delete") && c.Contains("AllowAllWindowsAzureIps"), fake.Commands);
    }

    private static bool IsAllowAllRuleLookup(IReadOnlyList<string> arguments) =>
        arguments.Contains("firewall-rule") && arguments.Contains("show") && arguments.Contains("AllowAllWindowsAzureIps");

    [TestMethod]
    public async Task The_transition_keeps_an_existing_allow_all_rule_and_says_so()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        fake.ExistingServiceBus = """{"tier":"Premium","capacity":1,"publicNetworkAccess":"Enabled"}""";
        var output = new StringWriter();
        var originalOut = Console.Out;
        Console.SetOut(output);
        try
        {
            await fake.Deployer().ApplyAsync(
                SqlDeploymentFake.PasswordOptions(SqlUserStepTests.PrivateNetwork with { AllowPublicAccess = true }),
                CancellationToken.None);
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        Assert.IsTrue(fake.FirewallRules.ContainsKey("AllowAllWindowsAzureIps"));
        Assert.Contains("AllowAllWindowsAzureIps", output.ToString(), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Leaving_private_mode_keeps_the_apps_vnet_integration()
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer();
        fake.Tags[SqlDeploymentFake.SqlAuthTag] = "managed-identity";
        fake.Tags["nimbus-network-mode"] = "private";
        fake.Tags["nimbus-network-pe-subnet"] = SqlDeploymentFake.PeSubnet;
        fake.Tags["nimbus-network-resolver-subnet"] = SqlDeploymentFake.ResolverSubnet;
        fake.Tags["nimbus-network-webapp-subnet"] = SqlDeploymentFake.WebAppSubnet;
        fake.Tags["nimbus-network-dns"] = "external";
        fake.Tags["nimbus-network-monitor"] = "none";
        fake.ExistingServiceBus = """{"tier":"Premium","capacity":1,"publicNetworkAccess":"Disabled"}""";

        await fake.Deployer().ApplyAsync(
            SqlDeploymentFake.Options(new NetworkOptions(Mode: NetworkModeChoice.Public)),
            CancellationToken.None);

        Assert.DoesNotContain(c => c.Contains("vnet-integration") && c.Contains("remove"), fake.Commands);
        Assert.Contains(c => c.Contains("private-endpoint") && c.Contains("list"), fake.Commands);
        Assert.AreEqual(SqlDeploymentFake.ResolverSubnet, SqlDeploymentFake.Parameter(fake.CoreDeployments.Single(), "resolverSubnetId"));
        Assert.AreEqual(SqlDeploymentFake.WebAppSubnet, SqlDeploymentFake.Parameter(fake.WebAppDeployments.Single(), "managementSubnetId"));
    }
}
