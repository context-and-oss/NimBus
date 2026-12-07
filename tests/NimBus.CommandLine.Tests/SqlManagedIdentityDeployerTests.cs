#pragma warning disable CA1707, CA2007

using System.Data.Common;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Provisioned SQL moves to managed identity: the Entra
/// administrator, the credentials each server state needs, the connection strings, the stage
/// order per state and how an interrupted run resumes.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class SqlManagedIdentityDeployerTests
{
    private const string ManagedIdentityString =
        "Server=tcp:sql-nimbus-dev.database.windows.net,1433;Initial Catalog=MessageDatabase;Authentication=Active Directory Managed Identity;Encrypt=true;";

    private const string MasterCredentialError =
        "--sql-admin-login and environment variable 'NIMBUS_SQL_ADMIN_PASSWORD' are required when --sql-mode is 'provision'.";

    // ---- Administrator and credentials (criterion 2) ----

    [TestMethod]
    public async Task NewServer_needs_no_credentials_and_is_created_entra_only_with_managed_identity()
    {
        var fake = new SqlDeploymentFake();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        var core = fake.CoreDeployments.Single();
        Assert.AreEqual(SqlDeploymentFake.CallerObjectId.ToString(), SqlDeploymentFake.Parameter(core, "sqlEntraAdminObjectId"));
        Assert.AreEqual("true", SqlDeploymentFake.Parameter(core, "sqlEntraOnly"));
        Assert.AreEqual("managed-identity", SqlDeploymentFake.Parameter(core, "sqlAppAuth"));
        Assert.IsNull(SqlDeploymentFake.Parameter(core, "sqlAdminLogin"));
        Assert.IsFalse(core.SecureParameters.ContainsKey("sqlAdminPassword"));
    }

    [TestMethod]
    public async Task The_entra_admin_option_wins()
    {
        var fake = new SqlDeploymentFake();
        var group = Guid.Parse("0f0f0f0f-0f0f-0f0f-0f0f-0f0f0f0f0f0f");

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options() with { SqlEntraAdmin = group.ToString() }, CancellationToken.None);

        Assert.AreEqual(group.ToString(), SqlDeploymentFake.Parameter(fake.CoreDeployments.Single(), "sqlEntraAdminObjectId"));
    }

    [TestMethod]
    public async Task An_existing_entra_admin_is_kept_when_the_option_is_absent()
    {
        var fake = new SqlDeploymentFake { ServerExists = true, EntraOnly = true };
        fake.Administrators.Add(("99999999-9999-9999-9999-999999999999", "sql-admins"));

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        var core = fake.CoreDeployments.Single();
        Assert.AreEqual("99999999-9999-9999-9999-999999999999", SqlDeploymentFake.Parameter(core, "sqlEntraAdminObjectId"));
        Assert.AreEqual("sql-admins", SqlDeploymentFake.Parameter(core, "sqlEntraAdminLogin"));
    }

    /// <summary>A service principal's object id is the token's oid, not its application id.</summary>
    [TestMethod]
    public async Task A_service_principal_admin_is_the_tokens_oid_not_its_app_id()
    {
        var objectId = Guid.Parse("abababab-abab-abab-abab-abababababab");
        var appId = Guid.Parse("cdcdcdcd-cdcd-cdcd-cdcd-cdcdcdcdcdcd");
        var fake = new SqlDeploymentFake { AccessToken = SqlDeploymentFake.ServicePrincipalToken(objectId, appId) };

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        var core = fake.CoreDeployments.Single();
        Assert.AreEqual(objectId.ToString(), SqlDeploymentFake.Parameter(core, "sqlEntraAdminObjectId"));
        Assert.AreEqual("Application", SqlDeploymentFake.Parameter(core, "sqlEntraAdminPrincipalType"));
        Assert.DoesNotContain(argument => argument.Contains(appId.ToString(), StringComparison.Ordinal), core.Arguments);
    }

    [TestMethod]
    public async Task A_user_admin_is_the_tokens_oid()
    {
        var fake = new SqlDeploymentFake();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        var core = fake.CoreDeployments.Single();
        Assert.AreEqual(SqlDeploymentFake.CallerObjectId.ToString(), SqlDeploymentFake.Parameter(core, "sqlEntraAdminObjectId"));
        Assert.AreEqual("User", SqlDeploymentFake.Parameter(core, "sqlEntraAdminPrincipalType"));
        Assert.AreEqual("operator@contoso.example", SqlDeploymentFake.Parameter(core, "sqlEntraAdminLogin"));
        Assert.AreEqual(SqlDeploymentFake.TenantId.ToString(), SqlDeploymentFake.Parameter(core, "sqlEntraAdminTenantId"));
    }

    [TestMethod]
    public async Task The_access_token_never_reaches_the_output_or_a_command_line()
    {
        var fake = new SqlDeploymentFake();
        var output = new StringWriter();
        var originalOut = Console.Out;
        var originalError = Console.Error;
        Console.SetOut(output);
        Console.SetError(output);
        try
        {
            await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }

        var payload = fake.AccessToken.Split('.')[1];
        Assert.DoesNotContain(payload, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(command => command.Any(argument => argument.Contains(payload, StringComparison.Ordinal)), fake.Commands);
        Assert.Contains(fake.AccessToken, fake.Database.TokensUsed);
    }

    [TestMethod]
    public async Task A_server_with_sql_authentication_off_needs_no_credentials()
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        Assert.IsFalse(fake.CoreDeployments.Single().SecureParameters.ContainsKey("sqlAdminPassword"));
        Assert.AreEqual("true", SqlDeploymentFake.Parameter(fake.CoreDeployments.Single(), "sqlEntraOnly"));
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task A_server_with_sql_authentication_on_still_needs_both_credentials(bool login, bool password)
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        var options = SqlDeploymentFake.Options() with
        {
            SqlAdminLogin = login ? "nimbusadmin" : null,
            SqlAdminPassword = password ? "sql-password-marker" : null,
        };

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(options, CancellationToken.None));

        Assert.AreEqual(MasterCredentialError, error.Message);
        Assert.IsEmpty(fake.Deployments);
    }

    // ---- Connection strings (criterion 3) ----

    [TestMethod]
    public async Task Managed_identity_strings_carry_no_user_or_password()
    {
        var fake = new SqlDeploymentFake();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        var webApp = fake.WebAppDeployments.Single();
        Assert.AreEqual(ManagedIdentityString, webApp.SecureParameters["sqlConnectionString"]);
        Assert.AreEqual("managed-identity", SqlDeploymentFake.Parameter(webApp, "sqlAppAuth"));
    }

    [TestMethod]
    public async Task The_password_pass_keeps_the_string_used_on_master()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None);

        var master = new DbConnectionStringBuilder
        {
            ["Server"] = "tcp:sql-nimbus-dev.database.windows.net,1433",
            ["Initial Catalog"] = "MessageDatabase",
            ["User ID"] = "nimbusadmin",
            ["Password"] = "sql-password-marker",
            ["Encrypt"] = true,
        }.ConnectionString;
        var webApps = fake.WebAppDeployments.ToList();
        Assert.AreEqual(master, webApps[0].SecureParameters["sqlConnectionString"]);
        Assert.AreEqual("password", SqlDeploymentFake.Parameter(webApps[0], "sqlAppAuth"));
        Assert.AreEqual("sql-password-marker", fake.CoreDeployments.First().SecureParameters["sqlAdminPassword"]);
        Assert.AreEqual(ManagedIdentityString, webApps[1].SecureParameters["sqlConnectionString"]);
    }

    // ---- Stages and state (criterion 4) ----

    [TestMethod]
    public async Task NewServer_runs_core_webapp_user_step_then_tag()
    {
        var fake = new SqlDeploymentFake();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        Assert.AreEqual(1, fake.CoreDeployments.Count());
        Assert.AreEqual(1, fake.WebAppDeployments.Count());
        var core = IndexOf(fake, IsCore);
        var webApp = IndexOf(fake, IsWebApp);
        var userStep = fake.Database.CommandCountAtFirstConnect;
        var tag = IndexOf(fake, IsSqlAuthTag);
        Assert.IsTrue(core < webApp && webApp < userStep && userStep <= tag, $"core {core}, webapp {webApp}, user step {userStep}, tag {tag}");
        Assert.AreEqual("managed-identity", fake.Tags[SqlDeploymentFake.SqlAuthTag]);
    }

    [TestMethod]
    public async Task ExistingPasswordServer_moves_in_two_passes_around_the_user_step()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None);

        var auth = fake.Deployments.Select(d => SqlDeploymentFake.Parameter(d, "sqlAppAuth")).ToList();
        CollectionAssert.AreEqual(new[] { "password", "password", "managed-identity", "managed-identity" }, auth);
        Assert.AreEqual("false", SqlDeploymentFake.Parameter(fake.CoreDeployments.First(), "sqlEntraOnly"));
        Assert.AreEqual(SqlDeploymentFake.CallerObjectId.ToString(), SqlDeploymentFake.Parameter(fake.CoreDeployments.First(), "sqlEntraAdminObjectId"));

        var firstManagedIdentity = fake.Commands.FindIndex(c => IsDeployment(c) && c.Contains("sqlAppAuth=managed-identity"));
        Assert.IsTrue(fake.Database.CommandCountAtFirstConnect <= firstManagedIdentity, "no managed-identity deployment before the users are verified");
        Assert.IsTrue(IndexOf(fake, IsSqlAuthTag) > fake.Commands.FindLastIndex(IsDeployment));
        Assert.AreEqual("managed-identity", fake.Tags[SqlDeploymentFake.SqlAuthTag]);
        Assert.IsFalse(fake.EntraOnly, "SQL authentication stays on without --sql-entra-only");
    }

    /// <summary>
    /// Interrupted after each stage of the move (first core, first WebApp, user step, second
    /// core, second WebApp, tag), a rerun completes: the tag is written and the managed-identity
    /// strings are deployed.
    /// </summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    public async Task An_interrupted_move_completes_on_the_rerun(int stage)
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        var deployments = 0;
        if (stage == 2)
        {
            fake.Database.FailStatement = _ => true;
        }
        else
        {
            var deploymentStage = stage < 2 ? stage : stage - 1;
            fake.InterruptWhen = command => stage == 5
                ? IsSqlAuthTag(command)
                : IsDeployment(command) && deployments++ == deploymentStage;
        }

        await Assert.ThrowsAsync<Exception>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None));
        Assert.IsFalse(fake.Tags.ContainsKey(SqlDeploymentFake.SqlAuthTag), "the tag is written only after the user step verified both users");

        fake.InterruptWhen = null;
        fake.Database.FailStatement = null;
        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None);

        Assert.AreEqual("managed-identity", fake.Tags[SqlDeploymentFake.SqlAuthTag]);
        Assert.AreEqual(ManagedIdentityString, fake.WebAppDeployments.Last().SecureParameters["sqlConnectionString"]);
        Assert.AreEqual("managed-identity", SqlDeploymentFake.Parameter(fake.CoreDeployments.Last(), "sqlAppAuth"));
        Assert.HasCount(2, fake.Database.Users);
    }

    [TestMethod]
    public async Task An_interrupted_new_deployment_resumes_as_a_server_with_sql_authentication_off()
    {
        var fake = new SqlDeploymentFake { InterruptWhen = IsWebApp };
        await Assert.ThrowsAsync<Exception>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));
        Assert.IsTrue(fake.ServerExists && fake.EntraOnly);

        fake.InterruptWhen = null;
        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        Assert.AreEqual(2, fake.CoreDeployments.Count(), "one managed-identity pass on the rerun");
        Assert.AreEqual("managed-identity", fake.Tags[SqlDeploymentFake.SqlAuthTag]);
    }

    [TestMethod]
    public async Task A_tagged_password_server_makes_one_managed_identity_pass()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        fake.Tags[SqlDeploymentFake.SqlAuthTag] = "managed-identity";

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "managed-identity", "managed-identity" }, fake.Deployments.Select(d => SqlDeploymentFake.Parameter(d, "sqlAppAuth")).ToList());
        Assert.AreEqual("false", SqlDeploymentFake.Parameter(fake.CoreDeployments.Single(), "sqlEntraOnly"));
        Assert.AreEqual(1, fake.Database.Connections);
    }

    [TestMethod]
    public async Task A_server_with_sql_authentication_off_writes_a_missing_tag()
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        Assert.AreEqual(1, fake.CoreDeployments.Count());
        Assert.AreEqual("managed-identity", fake.Tags[SqlDeploymentFake.SqlAuthTag]);
    }

    [TestMethod]
    public async Task A_present_tag_is_not_written_again()
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer();
        fake.Tags[SqlDeploymentFake.SqlAuthTag] = "managed-identity";

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None);

        Assert.AreEqual(-1, IndexOf(fake, IsSqlAuthTag));
    }

    [TestMethod]
    public async Task A_failed_user_step_writes_no_tag()
    {
        var fake = new SqlDeploymentFake();
        fake.Database.RefuseAuthentication = true;

        await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        Assert.AreEqual(-1, IndexOf(fake, IsSqlAuthTag));
    }

    [TestMethod]
    [DataRow("list")]
    [DataRow("ad-admin")]
    public async Task A_failed_state_read_stops_before_any_deployment(string failing)
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        fake.FailWhen = command => command.Contains("sql") && command.Contains(failing);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None));

        Assert.Contains("simulated az failure", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(command => command.Contains("deployment"), fake.Commands);
        Assert.DoesNotContain(command => command.Contains("tag") && command.Contains("update"), fake.Commands);
    }

    /// <summary>
    /// Regression: a server deployed with the admin login and password has no Entra administrator,
    /// and 'az sql server ad-only-auth get' fails on it with ResourceNotFound. The state read asked
    /// that command, so no such server could start the move to managed identity.
    /// </summary>
    [TestMethod]
    public async Task A_server_that_never_had_an_entra_administrator_is_read_as_accepting_sql_logins()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();

        var state = await SqlServerState.ReadAsync(fake.Cli, SqlDeploymentFake.ResourceGroup, SqlDeploymentFake.ServerName, fake.Tags, CancellationToken.None);

        Assert.IsTrue(state.Exists);
        Assert.IsTrue(state.AcceptsSqlLogins);
        Assert.IsTrue(state.NeedsPasswordPass);
        Assert.IsNull(state.ExistingAdmin);
        Assert.DoesNotContain(command => command.Contains("ad-only-auth"), fake.Commands);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_server_with_an_entra_administrator_is_read_from_its_administrators_block(bool entraOnly)
    {
        var fake = new SqlDeploymentFake { ServerExists = true, EntraOnly = entraOnly };
        fake.Administrators.Add(("99999999-9999-9999-9999-999999999999", "sql-admins"));

        var state = await SqlServerState.ReadAsync(fake.Cli, SqlDeploymentFake.ResourceGroup, SqlDeploymentFake.ServerName, fake.Tags, CancellationToken.None);

        Assert.AreEqual(!entraOnly, state.AcceptsSqlLogins);
        Assert.AreEqual("99999999-9999-9999-9999-999999999999", state.ExistingAdmin?.ObjectId);
        Assert.DoesNotContain(command => command.Contains("ad-only-auth"), fake.Commands);

        // The fake answers the query without evaluating it, so the property name az uses is pinned here.
        var list = fake.Commands.Single(IsServerList).ToList();
        Assert.Contains("entraOnly:administrators.azureAdOnlyAuthentication", list[list.IndexOf("--query") + 1], StringComparison.Ordinal);
    }

    /// <summary>
    /// Regression: a rerun keeps the server's administrator but did not read its principal type,
    /// so the deployment named none and Azure stored "Group" for a user.
    /// </summary>
    [TestMethod]
    public async Task A_rerun_keeps_the_principal_type_of_the_existing_administrator()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();

        // The move: the administrator is the signed-in user.
        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None);
        Assert.AreEqual("User", fake.AdministratorPrincipalType);

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None);

        Assert.AreEqual("User", fake.AdministratorPrincipalType);
        Assert.IsTrue(fake.CoreDeployments.All(deployment => SqlDeploymentFake.Parameter(deployment, "sqlEntraAdminPrincipalType") == "User"));
    }

    [TestMethod]
    [DataRow("User", "User")]
    [DataRow("Group", "Group")]
    [DataRow("Application", "Application")]
    [DataRow("SomethingNew", null)]
    public async Task The_existing_administrators_principal_type_is_read_when_the_template_accepts_it(string reported, string? expected)
    {
        var fake = new SqlDeploymentFake { ServerExists = true, AdministratorPrincipalType = reported };
        fake.Administrators.Add(("99999999-9999-9999-9999-999999999999", "sql-admins"));

        var state = await SqlServerState.ReadAsync(fake.Cli, SqlDeploymentFake.ResourceGroup, SqlDeploymentFake.ServerName, fake.Tags, CancellationToken.None);

        Assert.AreEqual(expected, state.ExistingAdmin?.PrincipalType);
    }

    [TestMethod]
    public async Task An_unreadable_entra_only_value_stops_before_any_deployment()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        var respond = fake.Cli.Responder!;
        fake.Cli.Responder = command => IsServerList(command)
            ? """[{"name":"sql-nimbus-dev","location":"westeurope","entraOnly":"unknown"}]"""
            : respond(command);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None));

        Assert.Contains("'az sql server list' returned an unexpected answer", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(command => command.Contains("deployment"), fake.Commands);
    }

    private static bool IsServerList(IReadOnlyList<string> command) =>
        command.Count > 2 && command[0] == "sql" && command[1] == "server" && command[2] == "list";

    [TestMethod]
    public async Task A_failed_tag_read_stops_before_any_deployment()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        fake.FailWhen = command => command.Contains("group") && command.Contains("show");

        await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None));

        Assert.DoesNotContain(command => command.Contains("deployment"), fake.Commands);
    }

    [TestMethod]
    public async Task Entra_only_turns_sql_authentication_off_once_the_tag_said_managed_identity()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        fake.Tags[SqlDeploymentFake.SqlAuthTag] = "managed-identity";

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions() with { SqlEntraOnly = true }, CancellationToken.None);

        var enable = Assert.ContainsSingle(c => c.Contains("ad-only-auth") && c.Contains("enable"), fake.Commands);
        Assert.Contains(SqlDeploymentFake.ServerName, enable);
        Assert.IsTrue(fake.EntraOnly);
        Assert.IsTrue(fake.Commands.IndexOf(enable) > fake.Commands.FindLastIndex(IsDeployment));
    }

    [TestMethod]
    public async Task Entra_only_is_refused_on_an_untagged_server_before_any_change()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions() with { SqlEntraOnly = true }, CancellationToken.None));

        Assert.Contains("run once without --sql-entra-only", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(fake.Deployments);
        Assert.DoesNotContain(c => c.Contains("tag") && c.Contains("update"), fake.Commands);
        Assert.DoesNotContain(c => c.Contains("ad-only-auth") && c.Contains("enable"), fake.Commands);
    }

    [TestMethod]
    public async Task Entra_only_changes_nothing_on_a_new_server()
    {
        var fake = new SqlDeploymentFake();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options() with { SqlEntraOnly = true }, CancellationToken.None);

        Assert.DoesNotContain(c => c.Contains("ad-only-auth") && c.Contains("enable"), fake.Commands);
    }

    [TestMethod]
    public async Task Without_the_flag_sql_authentication_stays_on_and_the_run_names_the_flag()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();
        var output = new StringWriter();
        var originalOut = Console.Out;
        Console.SetOut(output);
        try
        {
            await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None);
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        Assert.DoesNotContain(c => c.Contains("ad-only-auth") && c.Contains("enable"), fake.Commands);
        Assert.Contains("--sql-entra-only", output.ToString(), StringComparison.Ordinal);
    }

    // ---- Unchanged paths (criterion 7) ----

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Cosmos_and_external_sql_run_no_sql_step(bool externalSql)
    {
        var (provider, mode) = Provider(externalSql);
        var fake = new SqlDeploymentFake();
        var options = SqlDeploymentFake.Options(NetworkOptions.None) with
        {
            StorageProvider = provider,
            SqlMode = mode,
            SqlConnectionString = mode == SqlProvisioningMode.External ? "Server=tcp:external.example.net;Password=x;" : null,
        };

        await fake.Deployer().ApplyAsync(options, CancellationToken.None);

        Assert.DoesNotContain(c => c.Count > 0 && c[0] == "sql", fake.Commands);
        Assert.DoesNotContain(c => c.Contains("get-access-token"), fake.Commands);
        Assert.AreEqual(0, fake.Database.Connections);
        Assert.IsFalse(fake.Tags.ContainsKey(SqlDeploymentFake.SqlAuthTag));
        Assert.DoesNotContain(d => SqlDeploymentFake.Parameter(d, "sqlAppAuth") is not null, fake.Deployments);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Cosmos_and_external_sql_still_refuse_the_subnet_options_in_public_mode(bool externalSql)
    {
        var (provider, mode) = Provider(externalSql);
        var fake = new SqlDeploymentFake();
        var options = SqlDeploymentFake.Options() with
        {
            StorageProvider = provider,
            SqlMode = mode,
            SqlConnectionString = "Server=tcp:external.example.net;Password=x;",
        };

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(options, CancellationToken.None));

        Assert.AreEqual("--resolver-subnet-id, --webapp-subnet-id apply only with --network-mode private.", error.Message);
    }

    [TestMethod]
    public async Task The_entra_options_apply_only_to_provisioned_sql()
    {
        var fake = new SqlDeploymentFake();
        var options = SqlDeploymentFake.Options(NetworkOptions.None) with { StorageProvider = StorageProviderChoice.Cosmos, SqlEntraOnly = true };

        await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(options, CancellationToken.None));

        Assert.IsEmpty(fake.Commands);
    }

    private static (StorageProviderChoice Provider, SqlProvisioningMode Mode) Provider(bool externalSql) =>
        externalSql
            ? (StorageProviderChoice.SqlServer, SqlProvisioningMode.External)
            : (StorageProviderChoice.Cosmos, SqlProvisioningMode.Provision);

    internal static bool IsDeployment(IReadOnlyList<string> command) =>
        command.Contains("deployment") && command.Contains("create");

    internal static bool IsCore(IReadOnlyList<string> command) =>
        IsDeployment(command) && command.Any(a => a.EndsWith("deploy.core.bicep", StringComparison.Ordinal));

    internal static bool IsWebApp(IReadOnlyList<string> command) =>
        IsDeployment(command) && command.Any(a => a.EndsWith("deploy.webapp.bicep", StringComparison.Ordinal));

    internal static bool IsSqlAuthTag(IReadOnlyList<string> command) =>
        command.Contains("tag") && command.Contains("Merge") && command.Contains("nimbus-sql-auth=managed-identity");

    internal static int IndexOf(SqlDeploymentFake fake, Func<IReadOnlyList<string>, bool> predicate) =>
        fake.Commands.FindIndex(c => predicate(c));

    internal static FakeTimeProvider Clock(DateTimeOffset now) => new(now);
}
