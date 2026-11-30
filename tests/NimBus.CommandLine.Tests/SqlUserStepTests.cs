#pragma warning disable CA1707, CA2007

using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// The user step (Spec 048 §5.3): contained users by SID for both apps' managed identities,
/// their roles and verification, and the network path the CLI takes to the server.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class SqlUserStepTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void The_sid_is_the_client_id_in_guid_byte_order()
    {
        // uniqueidentifier byte order: the first three groups are little-endian.
        var clientId = Guid.Parse("01020304-0506-0708-090a-0b0c0d0e0f10");

        Assert.AreEqual("0x0403020106050807090A0B0C0D0E0F10", SqlUserStep.SidLiteral(clientId));
    }

    [TestMethod]
    public async Task Creates_both_users_by_sid_with_exactly_the_three_roles()
    {
        var fake = new SqlDeploymentFake();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        Assert.Contains(
            $"CREATE USER [{SqlDeploymentFake.ResolverApp}] WITH SID = {SqlUserStep.SidLiteral(SqlDeploymentFake.ResolverClientId)}, TYPE = E;",
            fake.Database.Statements);
        Assert.Contains(
            $"CREATE USER [{SqlDeploymentFake.WebApp}] WITH SID = {SqlUserStep.SidLiteral(SqlDeploymentFake.WebAppClientId)}, TYPE = E;",
            fake.Database.Statements);
        CollectionAssert.AreEqual(SqlDeploymentFake.ResolverClientId.ToByteArray(), fake.Database.Users[SqlDeploymentFake.ResolverApp]);
        CollectionAssert.AreEquivalent(new[] { "db_datareader", "db_datawriter", "db_ddladmin" }, fake.Database.Roles[SqlDeploymentFake.ResolverApp].ToList());
        CollectionAssert.AreEquivalent(new[] { "db_datareader", "db_datawriter", "db_ddladmin" }, fake.Database.Roles[SqlDeploymentFake.WebApp].ToList());
    }

    [TestMethod]
    public async Task Client_ids_come_from_arm_and_no_graph_command_runs()
    {
        var fake = new SqlDeploymentFake();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        Assert.Contains(c => c.Contains("resource") && c.Any(a => a.EndsWith($"/sites/{SqlDeploymentFake.ResolverApp}/providers/Microsoft.ManagedIdentity/identities/default", StringComparison.Ordinal)), fake.Commands);
        Assert.DoesNotContain(c => c.Count > 0 && c[0] == "ad", fake.Commands);
    }

    [TestMethod]
    public async Task A_second_run_creates_no_user()
    {
        var fake = new SqlDeploymentFake();
        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);
        fake.Database.Statements.Clear();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        Assert.DoesNotContain(s => s.StartsWith("CREATE USER", StringComparison.Ordinal), fake.Database.Statements);
    }

    [TestMethod]
    public async Task A_user_with_another_sid_fails_the_run_naming_the_user()
    {
        var fake = new SqlDeploymentFake();
        fake.Database.Users[SqlDeploymentFake.WebApp] = Guid.NewGuid().ToByteArray();

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        Assert.Contains(SqlDeploymentFake.WebApp, error.Message, StringComparison.Ordinal);
        Assert.Contains("SID", error.Message, StringComparison.Ordinal);
        Assert.IsFalse(fake.Tags.ContainsKey(SqlDeploymentFake.SqlAuthTag));
    }

    [TestMethod]
    public async Task A_user_missing_after_the_step_fails_the_run_naming_the_user()
    {
        var fake = new SqlDeploymentFake();
        fake.Database.IgnoreCreateUser = true;

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        Assert.Contains(SqlDeploymentFake.ResolverApp, error.Message, StringComparison.Ordinal);
        Assert.IsFalse(fake.Tags.ContainsKey(SqlDeploymentFake.SqlAuthTag));
    }

    [TestMethod]
    public async Task A_refused_login_says_the_caller_must_be_the_entra_administrator()
    {
        var fake = new SqlDeploymentFake();
        fake.Database.RefuseAuthentication = true;

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        Assert.Contains("must be the server's Entra administrator or a member of the administrator group", error.Message, StringComparison.Ordinal);
    }

    // ---- CLI network path (criterion 6) ----

    [TestMethod]
    public async Task A_refused_address_gets_a_single_address_rule_that_is_removed_afterwards()
    {
        var fake = new SqlDeploymentFake();
        fake.Database.RefusedClientAddress = "203.0.113.7";

        await fake.Deployer(new FakeTimeProvider(Now)).ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        var create = Assert.ContainsSingle(c => c.Contains("firewall-rule") && c.Contains("create"), fake.Commands);
        Assert.AreEqual("nimbus-nb-20261130120000", SqlDeploymentFake.ValueOf(create, "--name"));
        Assert.AreEqual("203.0.113.7", SqlDeploymentFake.ValueOf(create, "--start-ip-address"));
        Assert.AreEqual("203.0.113.7", SqlDeploymentFake.ValueOf(create, "--end-ip-address"));
        Assert.AreEqual(2, fake.Database.Connections, "first attempt refused, second through the rule");
        Assert.IsFalse(fake.FirewallRules.ContainsKey("nimbus-nb-20261130120000"));
        Assert.HasCount(2, fake.Database.Users);
    }

    [TestMethod]
    public async Task The_temporary_rule_is_removed_when_the_step_fails()
    {
        var fake = new SqlDeploymentFake();
        fake.Database.RefusedClientAddress = "203.0.113.7";
        fake.Database.FailStatement = statement => statement.StartsWith("ALTER ROLE", StringComparison.Ordinal);

        await Assert.ThrowsAsync<Exception>(() => fake.Deployer(new FakeTimeProvider(Now)).ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        Assert.Contains(c => c.Contains("firewall-rule") && c.Contains("create"), fake.Commands);
        Assert.DoesNotContain(name => name.StartsWith("nimbus-nb-", StringComparison.Ordinal), fake.FirewallRules.Keys);
    }

    [TestMethod]
    public async Task No_rule_is_added_when_the_first_connection_succeeds()
    {
        var fake = new SqlDeploymentFake();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        Assert.DoesNotContain(c => c.Contains("firewall-rule") && c.Contains("create"), fake.Commands);
    }

    [TestMethod]
    public async Task Rules_left_by_a_dead_run_more_than_an_hour_ago_are_deleted_at_the_start()
    {
        var fake = new SqlDeploymentFake { ServerExists = true, EntraOnly = true };
        fake.FirewallRules["nimbus-nb-20261130100000"] = "198.51.100.1";
        fake.FirewallRules["nimbus-nb-20261130114500"] = "198.51.100.2";
        fake.FirewallRules["office"] = "192.0.2.10";

        await fake.Deployer(new FakeTimeProvider(Now)).ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        var delete = Assert.ContainsSingle(c => c.Contains("firewall-rule") && c.Contains("delete"), fake.Commands);
        Assert.AreEqual("nimbus-nb-20261130100000", SqlDeploymentFake.ValueOf(delete, "--name"));
        Assert.IsTrue(fake.Commands.IndexOf(delete) < fake.Commands.FindIndex(SqlManagedIdentityDeployerTests.IsDeployment));
        Assert.IsTrue(fake.FirewallRules.ContainsKey("nimbus-nb-20261130114500"));
        Assert.IsTrue(fake.FirewallRules.ContainsKey("office"));
    }

    [TestMethod]
    public async Task The_private_state_adds_no_rule_and_checks_the_sql_endpoint_first()
    {
        var fake = new SqlDeploymentFake();
        fake.Database.RefusedClientAddress = "203.0.113.7";

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(PrivateNetwork), CancellationToken.None));

        Assert.Contains(c => c.Contains("private-endpoint") && c.Contains("pe-sql-nimbus-dev-sqlserver"), fake.Commands);
        Assert.DoesNotContain(c => c.Contains("firewall-rule") && c.Contains("create"), fake.Commands);
        Assert.Contains("private endpoint", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task The_private_state_stops_when_the_sql_endpoint_does_not_resolve()
    {
        var fake = new SqlDeploymentFake();
        var deployer = new InfrastructureDeployer(
            new CommandContext(Path.GetTempPath()),
            fake.Cli,
            new PrivateEndpointDnsCheck(
                fake.Cli,
                (host, _) => Task.FromResult(new[] { System.Net.IPAddress.Parse(host.Contains("database", StringComparison.Ordinal) ? "20.38.116.190" : "10.20.0.6") }),
                (_, _) => Task.CompletedTask),
            fake.Database,
            TimeProvider.System);

        await Assert.ThrowsExactlyAsync<CommandException>(() =>
            deployer.ApplyAsync(SqlDeploymentFake.Options(PrivateNetwork) with { DnsWait = TimeSpan.Zero }, CancellationToken.None));

        Assert.AreEqual(0, fake.Database.Connections);
        Assert.IsFalse(fake.Tags.ContainsKey(SqlDeploymentFake.SqlAuthTag));
    }

    [TestMethod]
    public async Task The_private_state_connects_without_a_rule()
    {
        var fake = new SqlDeploymentFake();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(PrivateNetwork), CancellationToken.None);

        Assert.DoesNotContain(c => c.Contains("firewall-rule") && c.Contains("list"), fake.Commands);
        Assert.HasCount(2, fake.Database.Users);
    }

    internal static NetworkOptions PrivateNetwork { get; } = new(
        Mode: NetworkModeChoice.Private,
        PrivateEndpointSubnetId: SqlDeploymentFake.PeSubnet,
        ResolverSubnetId: SqlDeploymentFake.ResolverSubnet,
        WebAppSubnetId: SqlDeploymentFake.WebAppSubnet,
        DnsMode: PrivateDnsModeChoice.External,
        MonitorPrivateLink: MonitorPrivateLinkChoice.None);
}
