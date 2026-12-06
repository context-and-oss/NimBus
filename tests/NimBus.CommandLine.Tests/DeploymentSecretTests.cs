#pragma warning disable CA1707, CA2007
#pragma warning disable CA1861

using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[DoNotParallelize]
[TestClass]
public sealed class DeploymentSecretTests
{
    [TestMethod]
    public void Load_ReadsSecretsFromEnvironmentSource()
    {
        var values = new Dictionary<string, string?>
        {
            [DeploymentSecrets.SqlConnectionStringEnvironmentVariable] = "Server=example;Password=sql-secret",
            [DeploymentSecrets.SqlAdminPasswordEnvironmentVariable] = "admin-secret",
            [DeploymentSecrets.IdentityAdminPasswordEnvironmentVariable] = "identity-secret",
            [DeploymentSecrets.AlertMailSmtpPasswordEnvironmentVariable] = "smtp-secret",
        };

        var secrets = DeploymentSecrets.Load(name => values.GetValueOrDefault(name));

        Assert.AreEqual(values[DeploymentSecrets.SqlConnectionStringEnvironmentVariable], secrets.SqlConnectionString);
        Assert.AreEqual(values[DeploymentSecrets.SqlAdminPasswordEnvironmentVariable], secrets.SqlAdminPassword);
        Assert.AreEqual(values[DeploymentSecrets.IdentityAdminPasswordEnvironmentVariable], secrets.IdentityAdminPassword);
        Assert.AreEqual(values[DeploymentSecrets.AlertMailSmtpPasswordEnvironmentVariable], secrets.AlertMailSmtpPassword);
    }

    [TestMethod]
    public void Load_TreatsWhitespaceValuesAsMissing()
    {
        var secrets = DeploymentSecrets.Load(_ => "   ");

        Assert.IsNull(secrets.SqlConnectionString);
        Assert.IsNull(secrets.SqlAdminPassword);
        Assert.IsNull(secrets.IdentityAdminPassword);
        Assert.IsNull(secrets.AlertMailSmtpPassword);
    }

    [TestMethod]
    public void RemoveFrom_RemovesDeploymentSecretsButPreservesOtherVariables()
    {
        var environment = new Dictionary<string, string?>
        {
            [DeploymentSecrets.SqlConnectionStringEnvironmentVariable] = "sql-connection-secret",
            [DeploymentSecrets.SqlAdminPasswordEnvironmentVariable] = "sql-password-secret",
            [DeploymentSecrets.IdentityAdminPasswordEnvironmentVariable] = "identity-password-secret",
            [DeploymentSecrets.AlertMailSmtpPasswordEnvironmentVariable] = "smtp-password-secret",
            ["PATH"] = "expected-path",
        };

        DeploymentSecrets.RemoveFrom(environment);

        Assert.DoesNotContain(DeploymentSecrets.SqlConnectionStringEnvironmentVariable, environment.Keys);
        Assert.DoesNotContain(DeploymentSecrets.SqlAdminPasswordEnvironmentVariable, environment.Keys);
        Assert.DoesNotContain(DeploymentSecrets.IdentityAdminPasswordEnvironmentVariable, environment.Keys);
        Assert.DoesNotContain(DeploymentSecrets.AlertMailSmtpPasswordEnvironmentVariable, environment.Keys);
        Assert.AreEqual("expected-path", environment["PATH"]);
    }

    [TestMethod]
    public async Task CaptureCommands_RequestSilentStandardOutput()
    {
        var processRunner = new RecordingProcessRunner("captured-secret");
        var azureCli = new AzureCliRunner(processRunner);

        var captured = await azureCli.CaptureValueAsync(
            new[] { "example", "capture" },
            CancellationToken.None,
            "capture failed");
        var attempted = await azureCli.TryRunAsync(
            new[] { "example", "try" },
            CancellationToken.None);

        Assert.AreEqual("captured-secret", captured);
        Assert.IsTrue(attempted.Succeeded);
        Assert.AreSequenceEqual(new[] { false, false }, processRunner.EchoStandardOutputValues);
    }

    /// <summary>
    /// TryRunAsync backs existence probes such as "servicebus namespace show" on a fresh
    /// deployment, whose expected failure used to print "ERROR: (ResourceNotFound)". Its
    /// callers handle the failure; the stderr stays on the result.
    /// </summary>
    [TestMethod]
    public async Task TryRun_DoesNotEchoStandardError_WhileOtherCommandsDo()
    {
        var processRunner = new RecordingProcessRunner("output");
        var azureCli = new AzureCliRunner(processRunner);

        await azureCli.CaptureValueAsync(new[] { "example", "capture" }, CancellationToken.None, "capture failed");
        await azureCli.TryRunAsync(new[] { "example", "try" }, CancellationToken.None);

        Assert.AreSequenceEqual(new[] { true, false }, processRunner.EchoStandardErrorValues);
    }

    [TestMethod]
    public async Task ProcessRunner_CapturesWithoutEchoingStandardOutput()
    {
        var originalOut = Console.Out;
        using var consoleOutput = new StringWriter();
        try
        {
            Console.SetOut(consoleOutput);
            var result = await new ProcessRunner().RunAsync(
                "dotnet",
                new[] { "--version" },
                workingDirectory: null,
                echoStandardOutput: false,
                CancellationToken.None);

            Assert.IsTrue(result.Succeeded);
            Assert.IsFalse(string.IsNullOrWhiteSpace(result.StandardOutput));
            Assert.DoesNotContain(result.StandardOutput, consoleOutput.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ProcessRunner_EchoesStandardErrorOnlyWhenAsked(bool echoStandardError)
    {
        var originalError = Console.Error;
        using var consoleError = new StringWriter();
        try
        {
            Console.SetError(consoleError);
            var result = await new ProcessRunner().RunAsync(
                "dotnet",
                new[] { "nimbus-no-such-command" },
                workingDirectory: null,
                echoStandardOutput: false,
                echoStandardError,
                CancellationToken.None);

            Assert.IsFalse(result.Succeeded);
            Assert.IsFalse(string.IsNullOrWhiteSpace(result.StandardError));
            Assert.AreEqual(echoStandardError, consoleError.ToString().Contains(result.StandardError.Trim(), StringComparison.Ordinal));
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [TestMethod]
    public void BuildArguments_KeepsSecureParametersOutOfProcessArguments()
    {
        const string secret = "not-visible-in-process-arguments";
        string parameterFilePath;
        string parameterDirectory;

        using (var command = new AzureDeploymentCommand(
                   new[] { "deployment", "group", "create", "--parameters", "environment=dev" }))
        {
            command.AddSecureParameter("apiKey", secret);

            var arguments = command.BuildArguments();

            Assert.DoesNotContain(argument => argument.Contains(secret, StringComparison.Ordinal), arguments);
            var parameterFileReference = Assert.ContainsSingle(argument => argument.StartsWith('@'), arguments);
            parameterFilePath = parameterFileReference[1..];
            parameterDirectory = Path.GetDirectoryName(parameterFilePath)!;

            Assert.IsTrue(File.Exists(parameterFilePath));
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode groupOrOtherPermissions =
                    UnixFileMode.GroupRead |
                    UnixFileMode.GroupWrite |
                    UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead |
                    UnixFileMode.OtherWrite |
                    UnixFileMode.OtherExecute;
                Assert.AreEqual((UnixFileMode)0, File.GetUnixFileMode(parameterFilePath) & groupOrOtherPermissions);
            }

            using var document = JsonDocument.Parse(File.ReadAllText(parameterFilePath));
            Assert.AreEqual(
                secret,
                document.RootElement
                    .GetProperty("parameters")
                    .GetProperty("apiKey")
                    .GetProperty("value")
                    .GetString());
        }

        Assert.IsFalse(File.Exists(parameterFilePath));
        Assert.IsFalse(Directory.Exists(parameterDirectory));
    }

    [TestMethod]
    public void BuildArguments_DoesNotCreateParameterFileWithoutSecrets()
    {
        using var command = new AzureDeploymentCommand(new[] { "deployment", "group", "create" });

        var arguments = command.BuildArguments();

        Assert.DoesNotContain(argument => argument.StartsWith('@'), arguments);
    }

    [TestMethod]
    public void WebAppBicep_MarksDeploymentSecretsAsSecure()
    {
        var repositoryRoot = FindRepositoryRoot();
        var bicep = File.ReadAllText(Path.Combine(repositoryRoot, "deploy", "bicep", "deploy.webapp.bicep"))
            .ReplaceLineEndings("\n");

        // The deprecated apiKey and instrumentationKey keep their deprecation note and lint
        // suppression between the decorator and the declaration. They stay secure for callers
        // that still pass a key.
        Assert.MatchesRegex(@"@secure\(\)\n(?:[@#].*\n)*param apiKey string", bicep);
        Assert.MatchesRegex(@"@secure\(\)\n(?:[@#].*\n)*param instrumentationKey string = ''", bicep);
        Assert.Contains("@secure()\nparam sqlConnectionString string", bicep, StringComparison.Ordinal);
        Assert.Contains("@secure()\nparam identityAdminPassword string", bicep, StringComparison.Ordinal);
    }

    [TestMethod]
    public void BicepModules_KeepSecretsSecureAcrossNestedDeploymentBoundaries()
    {
        var repositoryRoot = FindRepositoryRoot();
        var bicepRoot = Path.Combine(repositoryRoot, "deploy", "bicep");
        var webAppDeployment = ReadNormalized(Path.Combine(bicepRoot, "deploy.webapp.bicep"));
        var coreDeployment = ReadNormalized(Path.Combine(bicepRoot, "deploy.core.bicep"));
        var webApp = ReadNormalized(Path.Combine(bicepRoot, "templates", "webApp.bicep"));
        var functionApp = ReadNormalized(Path.Combine(bicepRoot, "templates", "functionApp.bicep"));
        var flexFunctionApp = ReadNormalized(Path.Combine(bicepRoot, "templates", "flexConsumptionFunctionApp.bicep"));
        var appInsights = ReadNormalized(Path.Combine(bicepRoot, "templates", "applicationInsights.bicep"));
        var storageAccount = ReadNormalized(Path.Combine(bicepRoot, "templates", "storageaccount.bicep"));
        var cosmos = ReadNormalized(Path.Combine(bicepRoot, "templates", "cosmosDB.bicep"));

        Assert.Contains("@secure()\nparam secretSettings object", webApp, StringComparison.Ordinal);
        Assert.Contains("secretSettings: webAppSecretSettings", webAppDeployment, StringComparison.Ordinal);
        Assert.Contains("@secure()\nparam secretSettings object", functionApp, StringComparison.Ordinal);
        Assert.Contains("@secure()\nparam secretSettings object", flexFunctionApp, StringComparison.Ordinal);
        Assert.Contains("secretSettings: resolverSecretSettings", coreDeployment, StringComparison.Ordinal);
        Assert.Contains("@secure()\nparam storageConnectionString string", functionApp, StringComparison.Ordinal);
        Assert.Contains("@secure()\nparam appInsightsInstrumentationKey string", functionApp, StringComparison.Ordinal);
        Assert.Contains("@secure()\noutput instrumentationKey string", appInsights, StringComparison.Ordinal);
        Assert.Contains("@secure()\noutput connectionString string", appInsights, StringComparison.Ordinal);
        Assert.Contains("@secure()\noutput connectionString string", storageAccount, StringComparison.Ordinal);
        // The Cosmos module no longer produces a connection string at all: the
        // apps use Entra RBAC, and nothing may read the account keys into outputs.
        Assert.DoesNotContain("listConnectionStrings", cosmos, StringComparison.Ordinal);
        Assert.DoesNotContain("output connectionString", cosmos, StringComparison.Ordinal);
    }

    [TestMethod]
    public void CoreBicep_KeepsTheAlertMailPasswordSecure()
    {
        var coreDeployment = ReadNormalized(Path.Combine(FindRepositoryRoot(), "deploy", "bicep", "deploy.core.bicep"));

        Assert.Contains("@secure()\nparam alertMailSmtpPassword string", coreDeployment, StringComparison.Ordinal);
        // It reaches the Resolver only through the secrets module: the plain settings array is
        // kept in the nested deployment's history.
        Assert.Contains("{ 'resolver-alert-mail-smtp-password': alertMailSmtpPassword }", coreDeployment, StringComparison.Ordinal);
        Assert.Contains("{ NimBus__Alerts__Mail__Smtp__Password: 'resolver-alert-mail-smtp-password' }", coreDeployment, StringComparison.Ordinal);
        Assert.DoesNotContain("value: alertMailSmtpPassword", coreDeployment, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #391: the Resolver got <c>SqlConnection</c> only for a provisioned server, so an
    /// external-SQL Resolver started with no storage setting and fell back to Cosmos.
    /// </summary>
    [TestMethod]
    public void CoreBicep_GivesTheResolverSqlConnectionInBothSqlModes()
    {
        var coreDeployment = ReadNormalized(Path.Combine(FindRepositoryRoot(), "deploy", "bicep", "deploy.core.bicep"));

        Assert.Contains("@secure()\nparam sqlConnectionString string = ''", coreDeployment, StringComparison.Ordinal);

        var match = System.Text.RegularExpressions.Regex.Match(
            coreDeployment,
            @"^var sqlResolverConnectionString = (?<body>.*?)\n\n",
            System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.IsTrue(match.Success, "deploy.core.bicep declares no sqlResolverConnectionString.");
        var connection = match.Groups["body"].Value;

        Assert.Contains("storageProvider != 'sqlserver'", connection, StringComparison.Ordinal);
        Assert.Contains("sqlMode == 'provision'", connection, StringComparison.Ordinal);
        Assert.Contains("? sqlAppAuth == 'managed-identity'", connection, StringComparison.Ordinal);
        Assert.Contains("'Server=tcp:${azureSql!.outputs.serverFqdn},1433;Initial Catalog=${sqlDbName};Authentication=Active Directory Managed Identity;", connection, StringComparison.Ordinal);
        Assert.Contains("'Server=tcp:${azureSql!.outputs.serverFqdn},1433;Initial Catalog=${sqlDbName};User ID=", connection, StringComparison.Ordinal);
        Assert.Contains(": sqlConnectionString", connection, StringComparison.Ordinal);

        // Both modes set SqlConnection, through the secrets module only: the plain settings
        // array is kept in the nested deployment's history.
        Assert.Contains("storageProvider == 'sqlserver' ? { 'resolver-sql-connection': sqlResolverConnectionString } : {}", coreDeployment, StringComparison.Ordinal);
        Assert.Contains("storageProvider == 'sqlserver' ? { SqlConnection: 'resolver-sql-connection' } : {}", coreDeployment, StringComparison.Ordinal);
        Assert.DoesNotContain("value: sqlConnectionString", coreDeployment, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "deploy", "bicep", "deploy.webapp.bicep")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not find the repository root from the test output directory.");
    }

    private static string ReadNormalized(string path) => File.ReadAllText(path).ReplaceLineEndings("\n");

    private sealed class RecordingProcessRunner : IProcessRunner
    {
        private readonly string _standardOutput;

        public RecordingProcessRunner(string standardOutput)
        {
            _standardOutput = standardOutput;
        }

        public List<bool> EchoStandardOutputValues { get; } = new();

        public List<bool> EchoStandardErrorValues { get; } = new();

        public Task<ProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            bool echoStandardOutput,
            bool echoStandardError,
            CancellationToken cancellationToken)
        {
            EchoStandardOutputValues.Add(echoStandardOutput);
            EchoStandardErrorValues.Add(echoStandardError);
            return Task.FromResult(new ProcessResult(0, _standardOutput, string.Empty));
        }
    }
}
