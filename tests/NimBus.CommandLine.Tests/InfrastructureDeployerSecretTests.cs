#pragma warning disable CA1707, CA2007
#pragma warning disable CA1861

using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public sealed class InfrastructureDeployerSecretTests
{
    [TestMethod]
    public async Task ApplyAsync_KeepsEveryDeploymentSecretOutOfAzureCliArguments()
    {
        const string sqlPassword = "sql-password-marker";
        const string identityPassword = "identity-password-marker";
        var azureCli = new RecordingAzureCliRunner();
        var deployer = new InfrastructureDeployer(new CommandContext(Path.GetTempPath()), azureCli);
        var options = new InfrastructureOptions(
            "nimbus",
            "dev",
            "rg-nimbus-dev",
            ResourceNamePostFix: null,
            Location: null,
            WebAppVersion: "test",
            StorageProviderChoice.SqlServer,
            SqlProvisioningMode.Provision,
            SqlConnectionString: null,
            SqlAdminLogin: "nimbusadmin",
            SqlAdminPassword: sqlPassword,
            SqlServerName: null,
            ResolverPlan: null,
            IdentityAdminEmail: "admin@example.com",
            IdentityAdminPassword: identityPassword);

        await deployer.ApplyAsync(options, CancellationToken.None);

        Assert.AreEqual(2, azureCli.Deployments.Count);
        foreach (var deployment in azureCli.Deployments)
        {
            Assert.DoesNotContain(argument => argument.Contains(sqlPassword, StringComparison.Ordinal), deployment.Arguments);
            Assert.DoesNotContain(argument => argument.Contains(identityPassword, StringComparison.Ordinal), deployment.Arguments);
            Assert.DoesNotContain(argument => argument.Contains(RecordingAzureCliRunner.InstrumentationKey, StringComparison.Ordinal), deployment.Arguments);

        }

        Assert.AreEqual(sqlPassword, azureCli.Deployments[0].SecureParameters["sqlAdminPassword"]);
        // The deprecated, ignored instrumentationKey is no longer read or passed.
        Assert.IsFalse(azureCli.Deployments[1].SecureParameters.ContainsKey("instrumentationKey"));
        Assert.DoesNotContain(c => c.Contains("instrumentationKey", StringComparer.Ordinal), azureCli.Commands);
        Assert.Contains(sqlPassword, azureCli.Deployments[1].SecureParameters["sqlConnectionString"], StringComparison.Ordinal);
        Assert.AreEqual(identityPassword, azureCli.Deployments[1].SecureParameters["identityAdminPassword"]);
    }

    /// <summary>
    /// Issue #391: an external connection string reached only the WebApp, so the Resolver
    /// started with no storage setting. Both deployments now get it, as a secure parameter.
    /// </summary>
    [TestMethod]
    public async Task ApplyAsync_PassesTheExternalSqlConnectionStringToBothDeploymentsAsASecureParameter()
    {
        const string connectionString = "Server=tcp:external.example.net,1433;Initial Catalog=MessageDatabase;Password=external-sql-marker;";
        var azureCli = new RecordingAzureCliRunner();
        var deployer = new InfrastructureDeployer(new CommandContext(Path.GetTempPath()), azureCli);
        var options = new InfrastructureOptions(
            "nimbus",
            "dev",
            "rg-nimbus-dev",
            ResourceNamePostFix: null,
            Location: null,
            WebAppVersion: "test",
            StorageProviderChoice.SqlServer,
            SqlProvisioningMode.External,
            SqlConnectionString: connectionString);

        await deployer.ApplyAsync(options, CancellationToken.None);

        Assert.AreEqual(2, azureCli.Deployments.Count);
        foreach (var deployment in azureCli.Deployments)
        {
            Assert.DoesNotContain(argument => argument.Contains("external-sql-marker", StringComparison.Ordinal), deployment.Arguments);
            Assert.AreEqual(connectionString, deployment.SecureParameters["sqlConnectionString"]);

        }
        Assert.Contains("sqlMode=external", azureCli.Deployments[0].Arguments);
        Assert.IsFalse(azureCli.Deployments[0].SecureParameters.ContainsKey("sqlAdminPassword"));
    }

    /// <summary>
    /// The core template builds a provisioned server's connection string itself, and a Cosmos
    /// deployment has none, so neither passes one to the core deployment.
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ApplyAsync_PassesNoSqlConnectionStringToTheCoreDeploymentOutsideExternalMode(bool provisionedSql)
    {
        var azureCli = new RecordingAzureCliRunner();
        var deployer = new InfrastructureDeployer(new CommandContext(Path.GetTempPath()), azureCli);
        var options = new InfrastructureOptions(
            "nimbus",
            "dev",
            "rg-nimbus-dev",
            ResourceNamePostFix: null,
            Location: null,
            WebAppVersion: "test",
            provisionedSql ? StorageProviderChoice.SqlServer : StorageProviderChoice.Cosmos,
            SqlProvisioningMode.Provision,
            SqlConnectionString: null,
            SqlAdminLogin: "nimbusadmin",
            SqlAdminPassword: "sql-password-marker");

        await deployer.ApplyAsync(options, CancellationToken.None);

        Assert.IsFalse(azureCli.Deployments[0].SecureParameters.ContainsKey("sqlConnectionString"));
        Assert.DoesNotContain(argument => argument.StartsWith("sqlConnectionString=", StringComparison.Ordinal), azureCli.Deployments[0].Arguments);
    }

    [TestMethod]
    public async Task ApplyAsync_LeavesApplicationInsightsApiKeysAlone()
    {
        // The Application Insights query API stopped accepting API keys on 2026-03-31. The
        // WebApp queries with its managed identity, so the CLI neither creates nor deletes keys
        // and no longer passes the deprecated apiKey template parameter.
        var azureCli = new RecordingAzureCliRunner();
        var deployer = new InfrastructureDeployer(new CommandContext(Path.GetTempPath()), azureCli);
        var options = new InfrastructureOptions(
            "nimbus",
            "dev",
            "rg-nimbus-dev",
            ResourceNamePostFix: null,
            Location: null,
            WebAppVersion: "test");

        await deployer.ApplyAsync(options, CancellationToken.None);

        Assert.DoesNotContain(command => command.Contains("api-key", StringComparer.Ordinal), azureCli.Commands);
        var webAppDeployment = azureCli.Deployments[1];
        Assert.IsFalse(webAppDeployment.SecureParameters.ContainsKey("apiKey"));
        Assert.DoesNotContain(argument => argument.StartsWith("apiKey=", StringComparison.Ordinal), webAppDeployment.Arguments);
    }
}
