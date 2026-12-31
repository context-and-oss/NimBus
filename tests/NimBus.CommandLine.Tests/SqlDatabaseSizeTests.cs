#pragma warning disable CA1707, CA2007

using System.Text.RegularExpressions;
using McMaster.Extensions.CommandLineUtils;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spectre.Console;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Existing Azure SQL database size preservation and <c>--sql-sku</c> handling:
/// an existing database stays untouched unless a different SKU is requested, resizes run
/// through <c>az sql db update --service-objective</c> only after all deployments succeed,
/// size changes are announced before they happen, and unreadable database state stops
/// before anything is deployed.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class SqlDatabaseSizeTests
{
    // ---- Table row 1: database none, --sql-sku not given ----

    [TestMethod]
    public async Task New_server_without_sql_sku_creates_database_as_S0_skips_db_list_and_reports_size()
    {
        var fake = new SqlDeploymentFake();

        var output = await CaptureOutputAsync(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        Assert.DoesNotContain(IsDbList, fake.Commands, "az sql db list fails with ParentResourceNotFound when the server does not exist yet.");
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);

        var core = fake.CoreDeployments.Single();
        Assert.AreNotEqual("false", SqlDeploymentFake.Parameter(core, "deploySqlDatabase"));
        Assert.IsTrue(SqlDeploymentFake.Parameter(core, "sqlDatabaseSku") is null or "S0");
        AssertLineContains(output, SqlDeploymentFake.DatabaseName, "S0");
    }

    [TestMethod]
    public async Task Existing_server_without_database_filters_db_list_creates_as_S0_and_reports_size()
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer();

        var output = await CaptureOutputAsync(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        var dbList = Assert.ContainsSingle(IsDbList, fake.Commands);
        Assert.AreEqual(SqlDeploymentFake.ResourceGroup, SqlDeploymentFake.ValueOf(dbList, "--resource-group"));
        Assert.AreEqual(SqlDeploymentFake.ServerName, SqlDeploymentFake.ValueOf(dbList, "--server"));
        Assert.AreEqual(
            "map(&{name:name, currentServiceObjectiveName:currentServiceObjectiveName}, @)",
            SqlDeploymentFake.ValueOf(dbList, "--query"));

        var core = fake.CoreDeployments.Single();
        Assert.AreNotEqual("false", SqlDeploymentFake.Parameter(core, "deploySqlDatabase"));
        Assert.IsTrue(SqlDeploymentFake.Parameter(core, "sqlDatabaseSku") is null or "S0");
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
        AssertLineContains(output, SqlDeploymentFake.DatabaseName, "S0");
    }

    // ---- Table row 2: database none, --sql-sku given ----

    [TestMethod]
    [DataRow(false, "S3", "S3")]
    [DataRow(false, "basic", "Basic")]
    [DataRow(false, "s4", "S4")]
    [DataRow(true, "s2", "S2")]
    public async Task New_database_with_sql_sku_creates_it_in_that_size_and_reports_size(bool serverExists, string requestedSku, string expectedSku)
    {
        var fake = serverExists ? new SqlDeploymentFake().WithEntraOnlyServer() : new SqlDeploymentFake();

        var output = await CaptureOutputAsync(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.Options() with { SqlSku = requestedSku }, CancellationToken.None));

        var core = fake.CoreDeployments.Single();
        Assert.AreNotEqual("false", SqlDeploymentFake.Parameter(core, "deploySqlDatabase"));
        Assert.AreEqual(expectedSku, SqlDeploymentFake.Parameter(core, "sqlDatabaseSku"));
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
        AssertLineContains(output, SqlDeploymentFake.DatabaseName, expectedSku);
    }

    // ---- Table row 3: database exists, --sql-sku not given ----

    [TestMethod]
    [DataRow("S3")]
    [DataRow("P1")]
    [DataRow("GP_S_Gen5_1")]
    [DataRow("ElasticPool")]
    public async Task Existing_database_without_sql_sku_is_left_alone_and_reports_kept_size(string existingObjective)
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer().WithExistingDatabase(existingObjective);

        var output = await CaptureOutputAsync(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        var dbList = Assert.ContainsSingle(IsDbList, fake.Commands);
        Assert.Contains("currentServiceObjectiveName", SqlDeploymentFake.ValueOf(dbList, "--query") ?? string.Empty, StringComparison.Ordinal);

        var core = fake.CoreDeployments.Single();
        Assert.AreEqual("false", SqlDeploymentFake.Parameter(core, "deploySqlDatabase"));
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
        Assert.Contains($"Keeping the size of '{SqlDeploymentFake.DatabaseName}' ({existingObjective}).", output, StringComparison.Ordinal);
        Assert.AreEqual(existingObjective, fake.DatabaseServiceObjective);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public async Task Existing_database_with_missing_size_without_sql_sku_is_left_alone_and_reports_kept(string? reportedSize)
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer().WithExistingDatabase(reportedSize);

        var output = await CaptureOutputAsync(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        var core = fake.CoreDeployments.Single();
        Assert.AreEqual("false", SqlDeploymentFake.Parameter(core, "deploySqlDatabase"));
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
        Assert.Contains($"Keeping the size of '{SqlDeploymentFake.DatabaseName}'.", output, StringComparison.Ordinal);
        Assert.DoesNotContain($"Keeping the size of '{SqlDeploymentFake.DatabaseName}' ()", output, StringComparison.Ordinal);
    }

    // ---- Table row 4: database exists, --sql-sku same size ----

    [TestMethod]
    [DataRow("S3", "S3")]
    [DataRow("S3", "s3")]
    [DataRow("Basic", "basic")]
    public async Task Existing_database_with_same_sql_sku_is_left_alone_and_reports_kept_size(string existingObjective, string requestedSku)
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer().WithExistingDatabase(existingObjective);

        var output = await CaptureOutputAsync(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.Options() with { SqlSku = requestedSku }, CancellationToken.None));

        var core = fake.CoreDeployments.Single();
        Assert.AreEqual("false", SqlDeploymentFake.Parameter(core, "deploySqlDatabase"));
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
        Assert.Contains($"Keeping the size of '{SqlDeploymentFake.DatabaseName}' ({existingObjective}).", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Changing the size", output, StringComparison.Ordinal);
    }

    // ---- Table row 5 + order: database exists, --sql-sku another size ----

    [TestMethod]
    [DataRow("S3", "S1", "S1")]
    [DataRow("S3", "basic", "Basic")]
    [DataRow("GP_S_Gen5_1", "s4", "S4")]
    public async Task Existing_database_with_different_sql_sku_updates_size_after_deployment_and_announces_before_change(
        string existingObjective,
        string requestedSku,
        string expectedSku)
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer().WithExistingDatabase(existingObjective);
        using var writer = new StringWriter();
        string? outputAtUpdateTime = null;
        var previousOnCommand = fake.Cli.OnCommand;
        fake.Cli.OnCommand = arguments =>
        {
            if (IsDbUpdate(arguments))
            {
                outputAtUpdateTime = writer.ToString();
            }

            previousOnCommand?.Invoke(arguments);
        };

        var originalOut = Console.Out;
        Console.SetOut(writer);
        try
        {
            await fake.Deployer().ApplyAsync(SqlDeploymentFake.Options() with { SqlSku = requestedSku }, CancellationToken.None);
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        var core = fake.CoreDeployments.Single();
        Assert.AreEqual("false", SqlDeploymentFake.Parameter(core, "deploySqlDatabase"));

        var update = Assert.ContainsSingle(IsDbUpdate, fake.Commands);
        Assert.AreEqual(SqlDeploymentFake.ResourceGroup, SqlDeploymentFake.ValueOf(update, "--resource-group"));
        Assert.AreEqual(SqlDeploymentFake.ServerName, SqlDeploymentFake.ValueOf(update, "--server"));
        Assert.AreEqual(SqlDeploymentFake.DatabaseName, SqlDeploymentFake.ValueOf(update, "--name"));
        Assert.AreEqual(expectedSku, SqlDeploymentFake.ValueOf(update, "--service-objective"));

        var updateIndex = fake.Commands.IndexOf(update);
        var lastDeploymentIndex = fake.Commands.FindLastIndex(SqlManagedIdentityDeployerTests.IsDeployment);
        Assert.IsTrue(updateIndex > lastDeploymentIndex, $"Expected az sql db update ({updateIndex}) after last deployment ({lastDeploymentIndex}).");

        var expectedAnnouncement = $"Changing the size of '{SqlDeploymentFake.DatabaseName}' from {existingObjective} to {expectedSku}.";
        Assert.IsNotNull(outputAtUpdateTime, "Expected az sql db update to run.");
        Assert.Contains(expectedAnnouncement, outputAtUpdateTime, StringComparison.Ordinal);
        Assert.DoesNotContain("Keeping the size", writer.ToString(), StringComparison.Ordinal);
        Assert.AreEqual(expectedSku, fake.DatabaseServiceObjective);
    }

    // ---- Table row 6: database cannot be read, either with or without --sql-sku ----

    [TestMethod]
    [DataRow("command-fails", null)]
    [DataRow("command-fails", "S1")]
    [DataRow("blank", null)]
    [DataRow("malformed", null)]
    [DataRow("malformed", "S1")]
    [DataRow("object", null)]
    [DataRow("object", "S1")]
    public async Task Unreadable_database_stops_before_deployment_regardless_of_sql_sku(string fault, string? requestedSku)
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer();
        if (fault == "command-fails")
        {
            fake.FailWhen = IsDbList;
        }
        else
        {
            var previousResponder = fake.Cli.Responder!;
            fake.Cli.Responder = arguments => IsDbList(arguments)
                ? fault switch
                {
                    "blank" => "   ",
                    "malformed" => "WARNING: not json",
                    "object" => "{}",
                    _ => throw new ArgumentOutOfRangeException(nameof(fault), fault, null),
                }
                : previousResponder(arguments);
        }

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.Options() with { SqlSku = requestedSku }, CancellationToken.None));

        Assert.Contains("nothing was deployed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsTrue(
            error.Message.Contains(SqlDeploymentFake.DatabaseName, StringComparison.Ordinal)
                || error.Message.Contains("sql db list", StringComparison.OrdinalIgnoreCase),
            $"Error message should name the failed database read: {error.Message}");
        Assert.IsEmpty(fake.Deployments);
        Assert.DoesNotContain(c => c.Contains("tag") && c.Contains("update"), fake.Commands);
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public async Task Existing_database_with_missing_size_stops_before_deployment_when_sql_sku_is_given(string? reportedSize)
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer().WithExistingDatabase(reportedSize);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.Options() with { SqlSku = "S1" }, CancellationToken.None));

        Assert.Contains("nothing was deployed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(SqlDeploymentFake.DatabaseName, error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(fake.Deployments);
        Assert.DoesNotContain(c => c.Contains("tag") && c.Contains("update"), fake.Commands);
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
    }

    // ---- Failure paths: deployment failure and az sql db update failure ----

    [TestMethod]
    [DataRow("core")]
    [DataRow("webapp")]
    public async Task Failed_deployment_leaves_existing_database_out_and_runs_no_sql_db_update(string failingTemplate)
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer().WithExistingDatabase("S3");
        fake.InterruptWhen = failingTemplate == "core"
            ? SqlManagedIdentityDeployerTests.IsCore
            : SqlManagedIdentityDeployerTests.IsWebApp;

        await Assert.ThrowsExactlyAsync<CommandException>(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.Options() with { SqlSku = "S1" }, CancellationToken.None));

        var coreCommand = Assert.ContainsSingle(SqlManagedIdentityDeployerTests.IsCore, fake.Commands);
        Assert.Contains("deploySqlDatabase=false", coreCommand);
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
        Assert.AreEqual("S3", fake.DatabaseServiceObjective);
    }

    [TestMethod]
    public async Task Failed_sql_db_update_fails_command_and_reports_deployment_done_and_size_unconfirmed()
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer().WithExistingDatabase("S3");
        fake.FailWhen = IsDbUpdate;

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.Options() with { SqlSku = "S1" }, CancellationToken.None));

        Assert.ContainsSingle(IsDbUpdate, fake.Commands);
        Assert.Contains("deploy", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unchanged", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("could not be confirmed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("az sql db show", error.Message, StringComparison.Ordinal);
        Assert.Contains(SqlDeploymentFake.ServerName, error.Message, StringComparison.Ordinal);
        Assert.Contains(SqlDeploymentFake.DatabaseName, error.Message, StringComparison.Ordinal);
        Assert.AreEqual("S3", fake.DatabaseServiceObjective);
    }

    // ---- Two-pass managed-identity move ----

    [TestMethod]
    public async Task Two_pass_managed_identity_move_on_existing_database_sends_same_parameters_and_updates_once_after_both_passes()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer().WithExistingDatabase("S3");

        var output = await CaptureOutputAsync(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions() with { SqlSku = "S1" }, CancellationToken.None));

        Assert.ContainsSingle(IsDbList, fake.Commands);

        var cores = fake.CoreDeployments.ToList();
        Assert.HasCount(2, cores);
        foreach (var core in cores)
        {
            Assert.AreEqual("false", SqlDeploymentFake.Parameter(core, "deploySqlDatabase"));
        }

        var update = Assert.ContainsSingle(IsDbUpdate, fake.Commands);
        Assert.AreEqual("S1", SqlDeploymentFake.ValueOf(update, "--service-objective"));
        Assert.IsTrue(
            fake.Commands.IndexOf(update) > fake.Commands.FindLastIndex(SqlManagedIdentityDeployerTests.IsDeployment),
            "az sql db update must run once after both passes of the managed-identity move have succeeded.");

        var announcement = $"Changing the size of '{SqlDeploymentFake.DatabaseName}' from S3 to S1.";
        Assert.AreEqual(1, Regex.Count(output, Regex.Escape(announcement)));
    }

    [TestMethod]
    public async Task Two_pass_managed_identity_move_without_existing_database_sends_same_size_to_both_passes_and_never_updates()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions() with { SqlSku = "S3" }, CancellationToken.None);

        Assert.ContainsSingle(IsDbList, fake.Commands);

        var cores = fake.CoreDeployments.ToList();
        Assert.HasCount(2, cores);
        foreach (var core in cores)
        {
            Assert.AreNotEqual("false", SqlDeploymentFake.Parameter(core, "deploySqlDatabase"));
            Assert.AreEqual("S3", SqlDeploymentFake.Parameter(core, "sqlDatabaseSku"));
        }

        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
    }

    [TestMethod]
    public async Task Failed_second_pass_of_managed_identity_move_runs_no_sql_db_update()
    {
        var fake = new SqlDeploymentFake().WithPasswordServer().WithExistingDatabase("S3");
        var coreCount = 0;
        fake.InterruptWhen = command => SqlManagedIdentityDeployerTests.IsCore(command) && ++coreCount == 2;

        await Assert.ThrowsExactlyAsync<CommandException>(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions() with { SqlSku = "S1" }, CancellationToken.None));

        var coreCommands = fake.Commands.Where(SqlManagedIdentityDeployerTests.IsCore).ToList();
        Assert.HasCount(2, coreCommands);
        Assert.Contains("deploySqlDatabase=false", coreCommands[0]);
        Assert.Contains("deploySqlDatabase=false", coreCommands[1]);
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
    }

    // ---- Private networking ----

    [TestMethod]
    public async Task Private_networking_preserves_and_resizes_existing_database_through_arm()
    {
        var fakeKeep = new SqlDeploymentFake().WithEntraOnlyServer().WithExistingDatabase("S3");
        await fakeKeep.Deployer().ApplyAsync(SqlDeploymentFake.Options(SqlUserStepTests.PrivateNetwork), CancellationToken.None);

        Assert.AreEqual("false", SqlDeploymentFake.Parameter(fakeKeep.CoreDeployments.Single(), "deploySqlDatabase"));
        Assert.DoesNotContain(IsDbUpdate, fakeKeep.Commands);

        var fakeResize = new SqlDeploymentFake().WithEntraOnlyServer().WithExistingDatabase("S3");
        await fakeResize.Deployer().ApplyAsync(
            SqlDeploymentFake.Options(SqlUserStepTests.PrivateNetwork) with { SqlSku = "S4" },
            CancellationToken.None);

        Assert.AreEqual("false", SqlDeploymentFake.Parameter(fakeResize.CoreDeployments.Single(), "deploySqlDatabase"));
        var update = Assert.ContainsSingle(IsDbUpdate, fakeResize.Commands);
        Assert.AreEqual("S4", SqlDeploymentFake.ValueOf(update, "--service-objective"));
    }

    // ---- Option validation and both commands (nb infra apply and nb setup) ----

    [TestMethod]
    [DataRow("S5")]
    [DataRow("P1")]
    [DataRow("GP_S_Gen5_1")]
    [DataRow("Standard")]
    public async Task Invalid_sql_sku_is_refused_before_any_azure_call(string invalidSku)
    {
        var fake = new SqlDeploymentFake();

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.Options() with { SqlSku = invalidSku }, CancellationToken.None));

        Assert.Contains("--sql-sku", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(fake.Commands);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Sql_sku_is_refused_with_cosmos_and_external_sql_before_any_azure_call(bool externalSql)
    {
        var provider = externalSql ? StorageProviderChoice.SqlServer : StorageProviderChoice.Cosmos;
        var sqlMode = externalSql ? SqlProvisioningMode.External : SqlProvisioningMode.Provision;
        var fake = new SqlDeploymentFake();
        var options = SqlDeploymentFake.Options(NetworkOptions.None) with
        {
            StorageProvider = provider,
            SqlMode = sqlMode,
            SqlConnectionString = externalSql ? "Server=tcp:external.example.net;Password=x;" : null,
            SqlSku = "S3",
        };

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(options, CancellationToken.None));

        Assert.Contains("--sql-sku", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(fake.Commands);
    }

    [TestMethod]
    public void Both_infra_apply_and_setup_register_the_sql_sku_option()
    {
        using var app = CliApplicationFactory.Create();
        var apply = app.Commands.Single(c => c.Name == "infra").Commands.Single(c => c.Name == "apply");
        var setup = app.Commands.Single(c => c.Name == "setup");

        var applyOption = apply.Options.SingleOrDefault(o => o.LongName == "sql-sku");
        var setupOption = setup.Options.SingleOrDefault(o => o.LongName == "sql-sku");

        Assert.IsNotNull(applyOption, "Expected --sql-sku option on 'nb infra apply'.");
        Assert.AreEqual(CommandOptionType.SingleValue, applyOption.OptionType);
        Assert.IsNotNull(setupOption, "Expected --sql-sku option on 'nb setup'.");
        Assert.AreEqual(CommandOptionType.SingleValue, setupOption.OptionType);
    }

    [TestMethod]
    [DataRow("infra", "sqlserver", "provision", "P1")]
    [DataRow("infra", "cosmos", "provision", "S3")]
    [DataRow("infra", "sqlserver", "external", "S3")]
    [DataRow("setup", "sqlserver", "provision", "P1")]
    [DataRow("setup", "cosmos", "provision", "S3")]
    [DataRow("setup", "sqlserver", "external", "S3")]
    public async Task Both_commands_reject_invalid_or_incompatible_sql_sku_before_sign_in(
        string commandGroup,
        string storageProvider,
        string sqlMode,
        string sqlSku)
    {
        var previousInteractive = Confirmation.IsInteractive;
        var previousConnection = Environment.GetEnvironmentVariable(DeploymentSecrets.SqlConnectionStringEnvironmentVariable);
        Confirmation.IsInteractive = () => false;
        if (sqlMode == "external")
        {
            Environment.SetEnvironmentVariable(
                DeploymentSecrets.SqlConnectionStringEnvironmentVariable,
                "Server=tcp:external.example.net;Password=x;");
        }

        try
        {
            using var app = CliApplicationFactory.Create();
            app.Out = TextWriter.Null;
            app.Error = TextWriter.Null;

            var args = commandGroup == "infra"
                ? new[]
                {
                    "infra", "apply",
                    "--solution-id", "acme",
                    "--environment", "dev",
                    "--resource-group", "rg-acme-dev",
                    "--storage-provider", storageProvider,
                    "--sql-mode", sqlMode,
                    "--sql-sku", sqlSku,
                }
                : new[]
                {
                    "setup",
                    "--solution-id", "acme",
                    "--environment", "dev",
                    "--resource-group", "rg-acme-dev",
                    "--storage-provider", storageProvider,
                    "--sql-mode", sqlMode,
                    "--sql-sku", sqlSku,
                };

            var error = await Assert.ThrowsExactlyAsync<CommandException>(() => app.ExecuteAsync(args));
            Assert.Contains("--sql-sku", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Confirmation.IsInteractive = previousInteractive;
            Environment.SetEnvironmentVariable(DeploymentSecrets.SqlConnectionStringEnvironmentVariable, previousConnection);
        }
    }

    [TestMethod]
    public async Task Setup_wizard_summary_names_requested_sql_sku_without_guessing_price_and_preserves_it_in_command()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["account", "show", ..] => """{"name":"Sandbox","id":"sub-1","tenantId":"ten-1","user":{"name":"dev@contoso.com","type":"user"}}""",
                ["group", "show", ..] => "westeurope",
                _ => null,
            },
        };

        using var writer = new StringWriter();
        var originalOut = Console.Out;
        var originalConsole = AnsiConsole.Console;
        Console.SetOut(writer);
        var testConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(writer),
        });
        testConsole.Profile.Width = 200;
        AnsiConsole.Console = testConsole;
        SetupWizardPlan plan;
        try
        {
            var wizard = new SetupWizard(az, new AcceptingPrompter());
            plan = await wizard.RunAsync(
                new SetupWizardDefaults(
                    SolutionId: "acme",
                    Environment: "prod",
                    ResourceGroupName: "rg-acme-prod",
                    StorageProvider: StorageProviderChoice.SqlServer,
                    SqlMode: SqlProvisioningMode.Provision,
                    CreateNetwork: true,
                    AuthMode: SetupAuthMode.EntraAuto,
                    PlatformPackage: "Acme.Contracts@1.0.0",
                    AssumeYes: true,
                    SqlSku: "S3"),
                CancellationToken.None);
        }
        finally
        {
            Console.SetOut(originalOut);
            AnsiConsole.Console = originalConsole;
        }

        var summary = writer.ToString();
        Assert.Contains("S3", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("~$15/mo", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("S0", summary, StringComparison.Ordinal);
        Assert.Contains("--sql-sku S3", plan.ReproducibleCommand, StringComparison.Ordinal);
    }

    // ---- Case-insensitive local matching, master/other DBs, entry validation ----

    [TestMethod]
    [DataRow("messagedatabase")]
    [DataRow("MESSAGEDATABASE")]
    [DataRow("MessageDatabase")]
    public async Task Existing_database_with_different_casing_and_other_databases_is_preserved(string reportedName)
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer();
        var previousResponder = fake.Cli.Responder!;
        fake.Cli.Responder = arguments => IsDbList(arguments)
            ? $$"""[{"name":"master","currentServiceObjectiveName":"System0"},{"name":"OtherAppDb","currentServiceObjectiveName":"S2"},{"name":"{{reportedName}}","currentServiceObjectiveName":"S3"}]"""
            : previousResponder(arguments);

        var output = await CaptureOutputAsync(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        var dbList = Assert.ContainsSingle(IsDbList, fake.Commands);
        Assert.AreEqual(
            "map(&{name:name, currentServiceObjectiveName:currentServiceObjectiveName}, @)",
            SqlDeploymentFake.ValueOf(dbList, "--query"));
        var core = fake.CoreDeployments.Single();
        Assert.AreEqual("false", SqlDeploymentFake.Parameter(core, "deploySqlDatabase"));
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
        Assert.Contains($"Keeping the size of '{SqlDeploymentFake.DatabaseName}' (S3).", output, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Database_with_leading_space_in_name_does_not_match_MessageDatabase()
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer();
        var previousResponder = fake.Cli.Responder!;
        fake.Cli.Responder = arguments => IsDbList(arguments)
            ? """[{"name":"master","currentServiceObjectiveName":"System0"},{"name":" MessageDatabase","currentServiceObjectiveName":"S3"}]"""
            : previousResponder(arguments);

        var output = await CaptureOutputAsync(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        var core = fake.CoreDeployments.Single();
        Assert.AreNotEqual("false", SqlDeploymentFake.Parameter(core, "deploySqlDatabase"));
        Assert.IsTrue(SqlDeploymentFake.Parameter(core, "sqlDatabaseSku") is null or "S0");
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
        AssertLineContains(output, SqlDeploymentFake.DatabaseName, "S0");
    }

    [TestMethod]
    public async Task Existing_server_with_master_and_other_databases_only_creates_MessageDatabase()
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer();
        var previousResponder = fake.Cli.Responder!;
        fake.Cli.Responder = arguments => IsDbList(arguments)
            ? """[{"name":"master","currentServiceObjectiveName":"System0"},{"name":"OtherAppDb","currentServiceObjectiveName":"S2"}]"""
            : previousResponder(arguments);

        var output = await CaptureOutputAsync(() => fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        var core = fake.CoreDeployments.Single();
        Assert.AreNotEqual("false", SqlDeploymentFake.Parameter(core, "deploySqlDatabase"));
        Assert.IsTrue(SqlDeploymentFake.Parameter(core, "sqlDatabaseSku") is null or "S0");
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
        AssertLineContains(output, SqlDeploymentFake.DatabaseName, "S0");
    }

    [TestMethod]
    [DataRow("[null]")]
    [DataRow("""[{"name":"master","currentServiceObjectiveName":"System0"},{}]""")]
    [DataRow("""[{"name":"master","currentServiceObjectiveName":"System0"},{"name":"   ","currentServiceObjectiveName":"S3"}]""")]
    [DataRow("""[{"name":"master","currentServiceObjectiveName":"System0"},{"name":123,"currentServiceObjectiveName":"S3"}]""")]
    [DataRow("""[{"name":"master","currentServiceObjectiveName":"System0"},{"name":"MessageDatabase","currentServiceObjectiveName":42}]""")]
    public async Task Database_list_with_malformed_entry_stops_before_deployment(string jsonResponse)
    {
        var fake = new SqlDeploymentFake().WithEntraOnlyServer();
        var previousResponder = fake.Cli.Responder!;
        fake.Cli.Responder = arguments => IsDbList(arguments) ? jsonResponse : previousResponder(arguments);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            fake.Deployer().ApplyAsync(SqlDeploymentFake.Options(), CancellationToken.None));

        Assert.Contains("nothing was deployed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsEmpty(fake.Deployments);
        Assert.DoesNotContain(c => c.Contains("tag") && c.Contains("update"), fake.Commands);
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
    }

    // ---- Empty/blank --sql-sku refused before sign-in ----

    [TestMethod]
    [DataRow("infra", "sqlserver", "provision", "")]
    [DataRow("infra", "sqlserver", "provision", "   ")]
    [DataRow("infra", "cosmos", "provision", "")]
    [DataRow("infra", "cosmos", "provision", "   ")]
    [DataRow("infra", "sqlserver", "external", "")]
    [DataRow("infra", "sqlserver", "external", "   ")]
    [DataRow("setup", "sqlserver", "provision", "")]
    [DataRow("setup", "sqlserver", "provision", "   ")]
    [DataRow("setup", "cosmos", "provision", "")]
    [DataRow("setup", "cosmos", "provision", "   ")]
    [DataRow("setup", "sqlserver", "external", "")]
    [DataRow("setup", "sqlserver", "external", "   ")]
    public async Task Both_commands_reject_empty_or_whitespace_sql_sku_before_sign_in(
        string commandGroup,
        string storageProvider,
        string sqlMode,
        string sqlSku)
    {
        var previousInteractive = Confirmation.IsInteractive;
        var previousConnection = Environment.GetEnvironmentVariable(DeploymentSecrets.SqlConnectionStringEnvironmentVariable);
        Confirmation.IsInteractive = () => false;
        if (sqlMode == "external")
        {
            Environment.SetEnvironmentVariable(
                DeploymentSecrets.SqlConnectionStringEnvironmentVariable,
                "Server=tcp:external.example.net;Password=x;");
        }

        try
        {
            using var app = CliApplicationFactory.Create();
            app.Out = TextWriter.Null;
            app.Error = TextWriter.Null;

            var args = commandGroup == "infra"
                ? new[]
                {
                    "infra", "apply",
                    "--solution-id", "acme",
                    "--environment", "dev",
                    "--resource-group", "rg-acme-dev",
                    "--storage-provider", storageProvider,
                    "--sql-mode", sqlMode,
                    "--sql-sku", sqlSku,
                }
                : new[]
                {
                    "setup",
                    "--solution-id", "acme",
                    "--environment", "dev",
                    "--resource-group", "rg-acme-dev",
                    "--storage-provider", storageProvider,
                    "--sql-mode", sqlMode,
                    "--sql-sku", sqlSku,
                };

            var error = await Assert.ThrowsExactlyAsync<CommandException>(() => app.ExecuteAsync(args));
            Assert.Contains("--sql-sku", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Confirmation.IsInteractive = previousInteractive;
            Environment.SetEnvironmentVariable(DeploymentSecrets.SqlConnectionStringEnvironmentVariable, previousConnection);
        }
    }

    [TestMethod]
    [DataRow("sqlserver", "provision", "")]
    [DataRow("sqlserver", "provision", "   ")]
    [DataRow("cosmos", "provision", "")]
    [DataRow("sqlserver", "external", "   ")]
    public async Task Deployer_rejects_empty_or_whitespace_sql_sku_before_any_azure_call(
        string storageProvider,
        string sqlModeName,
        string sqlSku)
    {
        var provider = storageProvider == "cosmos" ? StorageProviderChoice.Cosmos : StorageProviderChoice.SqlServer;
        var sqlMode = sqlModeName == "external" ? SqlProvisioningMode.External : SqlProvisioningMode.Provision;
        var fake = new SqlDeploymentFake();
        var options = SqlDeploymentFake.Options(NetworkOptions.None) with
        {
            StorageProvider = provider,
            SqlMode = sqlMode,
            SqlConnectionString = sqlMode == SqlProvisioningMode.External ? "Server=tcp:external.example.net;Password=x;" : null,
            SqlSku = sqlSku,
        };

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => fake.Deployer().ApplyAsync(options, CancellationToken.None));

        Assert.Contains("--sql-sku", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(fake.Commands);
    }

    // ---- Wizard summary without --sql-sku and wizard choices with --sql-sku ----

    [TestMethod]
    public async Task Setup_wizard_summary_without_sql_sku_states_existing_size_kept_otherwise_S0_if_new()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["account", "show", ..] => """{"name":"Sandbox","id":"sub-1","tenantId":"ten-1","user":{"name":"dev@contoso.com","type":"user"}}""",
                ["group", "show", ..] => "westeurope",
                _ => null,
            },
        };

        using var writer = new StringWriter();
        var originalOut = Console.Out;
        var originalConsole = AnsiConsole.Console;
        Console.SetOut(writer);
        var testConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(writer),
        });
        testConsole.Profile.Width = 200;
        AnsiConsole.Console = testConsole;
        SetupWizardPlan plan;
        try
        {
            var wizard = new SetupWizard(az, new AcceptingPrompter());
            plan = await wizard.RunAsync(
                new SetupWizardDefaults(
                    SolutionId: "acme",
                    Environment: "prod",
                    ResourceGroupName: "rg-acme-prod",
                    StorageProvider: StorageProviderChoice.SqlServer,
                    SqlMode: SqlProvisioningMode.Provision,
                    CreateNetwork: true,
                    AuthMode: SetupAuthMode.EntraAuto,
                    PlatformPackage: "Acme.Contracts@1.0.0",
                    AssumeYes: true,
                    SqlSku: null),
                CancellationToken.None);
        }
        finally
        {
            Console.SetOut(originalOut);
            AnsiConsole.Console = originalConsole;
        }

        var summary = writer.ToString();
        Assert.Contains("keeps the size of an existing database, otherwise S0", summary, StringComparison.Ordinal);
        Assert.Contains("~$15/mo", summary, StringComparison.Ordinal);
        Assert.Contains("if new", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("--sql-sku", plan.ReproducibleCommand, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Setup_wizard_with_sql_sku_does_not_offer_cosmos_or_external_sql()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["account", "show", ..] => """{"name":"Sandbox","id":"sub-1","tenantId":"ten-1","user":{"name":"dev@contoso.com","type":"user"}}""",
                ["group", "show", ..] => "westeurope",
                _ => null,
            },
        };
        var prompter = new RecordingChoicePrompter();

        using var writer = new StringWriter();
        var originalOut = Console.Out;
        var originalConsole = AnsiConsole.Console;
        Console.SetOut(writer);
        var testConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(writer),
        });
        testConsole.Profile.Width = 200;
        AnsiConsole.Console = testConsole;
        SetupWizardPlan plan;
        try
        {
            var wizard = new SetupWizard(az, prompter);
            plan = await wizard.RunAsync(
                new SetupWizardDefaults(
                    SolutionId: "acme",
                    Environment: "prod",
                    ResourceGroupName: "rg-acme-prod",
                    AuthMode: SetupAuthMode.EntraAuto,
                    PlatformPackage: "Acme.Contracts@1.0.0",
                    AssumeYes: true,
                    SqlSku: "S3"),
                CancellationToken.None);
        }
        finally
        {
            Console.SetOut(originalOut);
            AnsiConsole.Console = originalConsole;
        }

        Assert.AreEqual(StorageProviderChoice.SqlServer, plan.StorageProvider);
        Assert.AreEqual(SqlProvisioningMode.Provision, plan.SqlMode);
        Assert.AreEqual("S3", plan.SqlSku);
        Assert.DoesNotContain(StorageProviderChoice.Cosmos, prompter.OfferedValues);
        Assert.DoesNotContain("external", prompter.OfferedValues);
    }

    [TestMethod]
    [DataRow("cosmos", null)]
    [DataRow("sqlserver", "external")]
    public async Task Setup_wizard_with_sql_sku_rejects_incompatible_defaults_before_sign_in(
        string storageProvider,
        string? sqlModeName)
    {
        var provider = storageProvider == "cosmos" ? StorageProviderChoice.Cosmos : StorageProviderChoice.SqlServer;
        var sqlMode = sqlModeName == "external" ? SqlProvisioningMode.External : (SqlProvisioningMode?)null;
        var az = new RecordingAzureCliRunner();
        var wizard = new SetupWizard(az, new AcceptingPrompter());

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            wizard.RunAsync(
                new SetupWizardDefaults(
                    SolutionId: "acme",
                    Environment: "prod",
                    ResourceGroupName: "rg-acme-prod",
                    StorageProvider: provider,
                    SqlMode: sqlMode,
                    AssumeYes: true,
                    SqlSku: "S3"),
                CancellationToken.None));

        Assert.Contains("--sql-sku", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(az.Commands);
    }

    // ---- Older Bicep template missing new parameters ----

    [TestMethod]
    [DataRow(true, null, "deploySqlDatabase")]
    [DataRow(false, "S3", "sqlDatabaseSku")]
    public async Task Older_core_template_missing_sql_database_parameters_stops_before_recording_tags(
        bool existingDatabase,
        string? requestedSku,
        string expectedMissingParameter)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "nimbus-older-bicep-" + Guid.NewGuid().ToString("N"));
        var bicepDir = Path.Combine(tempRoot, "deploy", "bicep");
        Directory.CreateDirectory(bicepDir);
        File.WriteAllText(
            Path.Combine(bicepDir, "deploy.core.bicep"),
            "param solutionId string\nparam environment string = 'dev'\nparam sqlMode string = 'provision'\n");
        try
        {
            var fake = existingDatabase
                ? new SqlDeploymentFake().WithEntraOnlyServer().WithExistingDatabase("S3")
                : new SqlDeploymentFake();
            var deployer = new InfrastructureDeployer(
                new CommandContext(tempRoot),
                fake.Cli,
                sql: fake.Database);

            var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
                deployer.ApplyAsync(SqlDeploymentFake.Options() with { SqlSku = requestedSku }, CancellationToken.None));

            Assert.Contains(expectedMissingParameter, error.Message, StringComparison.Ordinal);
            Assert.Contains("nothing was deployed", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.IsEmpty(fake.Deployments);
            Assert.DoesNotContain(c => c.Contains("tag") && c.Contains("update"), fake.Commands);
            Assert.DoesNotContain(IsDbUpdate, fake.Commands);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(true, null)]
    [DataRow(false, "S3")]
    public async Task Missing_core_template_file_stops_before_recording_tags_with_path(
        bool existingDatabase,
        string? requestedSku)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "nimbus-missing-bicep-" + Guid.NewGuid().ToString("N"));
        var context = new CommandContext(tempRoot);
        var fake = existingDatabase
            ? new SqlDeploymentFake().WithEntraOnlyServer().WithExistingDatabase("S3")
            : new SqlDeploymentFake();
        var deployer = new InfrastructureDeployer(context, fake.Cli, sql: fake.Database);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            deployer.ApplyAsync(SqlDeploymentFake.Options() with { SqlSku = requestedSku }, CancellationToken.None));

        Assert.Contains(context.CoreBicepPath, error.Message, StringComparison.Ordinal);
        Assert.Contains("nothing was deployed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsEmpty(fake.Deployments);
        Assert.DoesNotContain(c => c.Contains("tag") && c.Contains("update"), fake.Commands);
        Assert.DoesNotContain(IsDbUpdate, fake.Commands);
    }

    private sealed class RecordingChoicePrompter : ISetupPrompter
    {
        public List<object> OfferedValues { get; } = new();

        public bool Confirm(string prompt, bool defaultValue = true) => true;

        public string AskText(string prompt, string? defaultValue = null, Func<string, string?>? validate = null) =>
            defaultValue ?? string.Empty;

        public string AskSecret(string prompt, Func<string, string?>? validate = null) => string.Empty;

        public T Choose<T>(string prompt, IReadOnlyList<(T Value, string Label)> choices)
            where T : notnull
        {
            foreach (var choice in choices)
            {
                OfferedValues.Add(choice.Value);
            }

            return choices[0].Value;
        }
    }

    private static bool IsDbList(IReadOnlyList<string> arguments) =>
        arguments is ["sql", "db", "list", ..];

    private static bool IsDbUpdate(IReadOnlyList<string> arguments) =>
        arguments is ["sql", "db", "update", ..];

    private static async Task<string> CaptureOutputAsync(Func<Task> action)
    {
        using var writer = new StringWriter();
        var originalOut = Console.Out;
        Console.SetOut(writer);
        try
        {
            await action();
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        return writer.ToString();
    }

    private static void AssertLineContains(string output, string first, string second)
    {
        var lines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        Assert.IsTrue(
            lines.Any(line => line.Contains(first, StringComparison.Ordinal) && line.Contains(second, StringComparison.Ordinal)),
            $"Expected an output line containing both '{first}' and '{second}'. Actual output:{Environment.NewLine}{output}");
    }

    private sealed class AcceptingPrompter : ISetupPrompter
    {
        public bool Confirm(string prompt, bool defaultValue = true) => true;

        public string AskText(string prompt, string? defaultValue = null, Func<string, string?>? validate = null) =>
            defaultValue ?? string.Empty;

        public string AskSecret(string prompt, Func<string, string?>? validate = null) => string.Empty;

        public T Choose<T>(string prompt, IReadOnlyList<(T Value, string Label)> choices)
            where T : notnull => choices[0].Value;
    }
}
