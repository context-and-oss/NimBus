#pragma warning disable CA1707, CA2007

using System.ComponentModel;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.CommandLine.Commands;

namespace NimBus.CommandLine.Tests;

[DoNotParallelize]
[TestClass]
public class DoctorTests
{
    private sealed class FakeProcessRunner : IProcessRunner
    {
        public Func<string, IReadOnlyList<string>, ProcessResult>? Handler { get; set; }

        public Task<ProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            bool echoStandardOutput,
            bool echoStandardError,
            CancellationToken cancellationToken)
        {
            if (Handler is null)
            {
                return Task.FromResult(new ProcessResult(1, string.Empty, "not configured"));
            }

            return Task.FromResult(Handler(fileName, arguments));
        }
    }

    [TestMethod]
    public async Task Local_checks_all_pass_when_tools_are_healthy()
    {
        var runner = new FakeProcessRunner
        {
            Handler = (file, args) => (file, args.Count > 0 ? args[0] : null) switch
            {
                ("dotnet", "--version") => new ProcessResult(0, "10.0.404\n", string.Empty),
                ("docker", "info") => new ProcessResult(0, "27.3.1\n", string.Empty),
                ("aspire", "--version") => new ProcessResult(0, "17.0.0\n", string.Empty),
                ("dotnet", "dev-certs") => new ProcessResult(0, "A valid certificate was found.", string.Empty),
                ("node", "--version") => new ProcessResult(0, "v22.12.0\n", string.Empty),
                ("func", "--version") => new ProcessResult(0, "4.0.6610\n", string.Empty),
                _ => new ProcessResult(1, string.Empty, "unexpected"),
            },
        };

        var service = new DoctorService(runner, new RecordingAzureCliRunner());
        var report = await service.RunAsync(new DoctorOptions(CheckLocal: true, CheckAzure: false), CancellationToken.None);

        Assert.IsFalse(report.HasFailures);
        Assert.AreEqual(6, report.PassCount);
        Assert.AreEqual(0, report.WarnCount);
        Assert.AreEqual(0, report.FailCount);
        Assert.IsTrue(report.Checks.Any(c => c.Name == "Node.js" && c.Detail.Contains("22.12.0", StringComparison.Ordinal)));
        Assert.IsTrue(report.Checks.Any(c => c.Name == "Azure Functions Core Tools" && c.Detail.Contains("4.0.6610", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Local_checks_warn_without_failing_when_node_and_func_are_missing()
    {
        // An nb init starter needs neither tool; the CRM/ERP sample needs both.
        var runner = new FakeProcessRunner
        {
            Handler = (file, args) => (file, args.Count > 0 ? args[0] : null) switch
            {
                ("dotnet", "--version") => new ProcessResult(0, "10.0.404", string.Empty),
                ("docker", "info") => new ProcessResult(0, "27.3.1", string.Empty),
                ("aspire", "--version") => new ProcessResult(0, "17.0.0", string.Empty),
                ("dotnet", "dev-certs") => new ProcessResult(0, "ok", string.Empty),
                ("node", _) => throw new Win32Exception("not found"),
                ("func", _) => throw new Win32Exception("not found"),
                ("cmd.exe", _) => new ProcessResult(1, string.Empty, "'func' is not recognized as an internal or external command"),
                _ => new ProcessResult(1, string.Empty, "unexpected"),
            },
        };

        var service = new DoctorService(runner, new RecordingAzureCliRunner());
        var report = await service.RunAsync(new DoctorOptions(CheckLocal: true, CheckAzure: false), CancellationToken.None);

        Assert.IsFalse(report.HasFailures);
        Assert.AreEqual(2, report.WarnCount);
        var node = report.Checks.Single(c => c.Name == "Node.js");
        Assert.AreEqual(DoctorCheckStatus.Warn, node.Status);
        StringAssert.Contains(node.Remediation, "nodejs.org", StringComparison.Ordinal);
        var func = report.Checks.Single(c => c.Name == "Azure Functions Core Tools");
        Assert.AreEqual(DoctorCheckStatus.Warn, func.Status);
        StringAssert.Contains(func.Detail, "Azure Functions", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Local_checks_warn_when_node_or_func_is_too_old()
    {
        var runner = new FakeProcessRunner
        {
            Handler = (file, args) => (file, args.Count > 0 ? args[0] : null) switch
            {
                ("dotnet", "--version") => new ProcessResult(0, "10.0.404", string.Empty),
                ("docker", "info") => new ProcessResult(0, "27.3.1", string.Empty),
                ("aspire", "--version") => new ProcessResult(0, "17.0.0", string.Empty),
                ("dotnet", "dev-certs") => new ProcessResult(0, "ok", string.Empty),
                ("node", "--version") => new ProcessResult(0, "v20.11.1", string.Empty),
                ("func", "--version") => new ProcessResult(0, "3.0.3904", string.Empty),
                _ => new ProcessResult(1, string.Empty, "unexpected"),
            },
        };

        var service = new DoctorService(runner, new RecordingAzureCliRunner());
        var report = await service.RunAsync(new DoctorOptions(CheckLocal: true, CheckAzure: false), CancellationToken.None);

        Assert.IsFalse(report.HasFailures);
        var node = report.Checks.Single(c => c.Name == "Node.js");
        Assert.AreEqual(DoctorCheckStatus.Warn, node.Status);
        StringAssert.Contains(node.Detail, "20.11.1", StringComparison.Ordinal);
        var func = report.Checks.Single(c => c.Name == "Azure Functions Core Tools");
        Assert.AreEqual(DoctorCheckStatus.Warn, func.Status);
        StringAssert.Contains(func.Detail, "3.0.3904", StringComparison.Ordinal);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task Local_checks_find_an_npm_installed_func_cmd_on_windows()
    {
        // npm installs func as func.cmd, which Process.Start without a shell does not resolve.
        var runner = new FakeProcessRunner
        {
            Handler = (file, args) => (file, args.Count > 0 ? args[0] : null) switch
            {
                ("dotnet", "--version") => new ProcessResult(0, "10.0.404", string.Empty),
                ("docker", "info") => new ProcessResult(0, "27.3.1", string.Empty),
                ("aspire", "--version") => new ProcessResult(0, "17.0.0", string.Empty),
                ("dotnet", "dev-certs") => new ProcessResult(0, "ok", string.Empty),
                ("node", "--version") => new ProcessResult(0, "v22.12.0", string.Empty),
                ("func", _) => throw new Win32Exception("not found"),
                ("cmd.exe", "/c") when args.Count == 2 && args[1] == "func --version" => new ProcessResult(0, "4.0.6610", string.Empty),
                _ => new ProcessResult(1, string.Empty, "unexpected"),
            },
        };

        var service = new DoctorService(runner, new RecordingAzureCliRunner());
        var report = await service.RunAsync(new DoctorOptions(CheckLocal: true, CheckAzure: false), CancellationToken.None);

        var func = report.Checks.Single(c => c.Name == "Azure Functions Core Tools");
        Assert.AreEqual(DoctorCheckStatus.Pass, func.Status);
        StringAssert.Contains(func.Detail, "4.0.6610", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Local_checks_fail_when_dotnet_is_old_and_docker_missing()
    {
        var runner = new FakeProcessRunner
        {
            Handler = (file, args) => (file, args.Count > 0 ? args[0] : null) switch
            {
                ("dotnet", "--version") => new ProcessResult(0, "8.0.400\n", string.Empty),
                ("docker", _) => throw new Win32Exception("not found"),
                ("podman", _) => throw new Win32Exception("not found"),
                ("aspire", _) => throw new Win32Exception("not found"),
                ("dotnet", "dev-certs") => new ProcessResult(1, string.Empty, "untrusted"),
                _ => new ProcessResult(1, string.Empty, string.Empty),
            },
        };

        var service = new DoctorService(runner, new RecordingAzureCliRunner());
        var report = await service.RunAsync(new DoctorOptions(CheckLocal: true, CheckAzure: false), CancellationToken.None);

        Assert.IsTrue(report.HasFailures);
        Assert.AreEqual(2, report.FailCount);
        Assert.AreEqual(4, report.WarnCount);
        Assert.IsTrue(report.Checks.Any(c => c.Name == ".NET SDK" && c.Status == DoctorCheckStatus.Fail));
        Assert.IsTrue(report.Checks.Any(c => c.Name == "Container runtime" && c.Status == DoctorCheckStatus.Fail));
        Assert.IsTrue(report.Checks.Any(c => c.Name == "Aspire CLI" && c.Status == DoctorCheckStatus.Warn));
        Assert.IsTrue(report.Checks.Any(c => c.Name == "HTTPS dev certificate" && c.Status == DoctorCheckStatus.Warn));
    }

    [TestMethod]
    public async Task Local_checks_accept_podman_when_docker_is_unavailable()
    {
        var runner = new FakeProcessRunner
        {
            Handler = (file, args) => (file, args.Count > 0 ? args[0] : null) switch
            {
                ("dotnet", "--version") => new ProcessResult(0, "10.0.404", string.Empty),
                ("docker", _) => new ProcessResult(1, string.Empty, "cannot connect"),
                ("podman", "info") => new ProcessResult(0, "5.2.0", string.Empty),
                ("aspire", "--version") => new ProcessResult(0, "17.0.0", string.Empty),
                ("dotnet", "dev-certs") => new ProcessResult(0, "ok", string.Empty),
                _ => new ProcessResult(1, string.Empty, string.Empty),
            },
        };

        var service = new DoctorService(runner, new RecordingAzureCliRunner());
        var report = await service.RunAsync(new DoctorOptions(CheckLocal: true, CheckAzure: false), CancellationToken.None);

        Assert.IsFalse(report.HasFailures);
        Assert.IsTrue(report.Checks.Any(c => c.Name == "Container runtime" && c.Status == DoctorCheckStatus.Pass && c.Detail.Contains("Podman", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Azure_checks_pass_with_owner_and_registered_providers()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["version", ..] => """{"azure-cli":"2.70.0"}""",
                ["bicep", "version"] => "Bicep CLI version 0.49.2 (abc1234)",
                ["account", "show", ..] => """{"name":"Dev Sub","id":"sub-123","tenantId":"ten-456","user":{"name":"dev@contoso.com","type":"user"}}""",
                ["provider", "list", ..] => """
                    [
                      {"ns":"Microsoft.ServiceBus","state":"Registered"},
                      {"ns":"Microsoft.Web","state":"Registered"},
                      {"ns":"Microsoft.Storage","state":"Registered"},
                      {"ns":"Microsoft.Insights","state":"Registered"},
                      {"ns":"Microsoft.OperationalInsights","state":"Registered"},
                      {"ns":"Microsoft.KeyVault","state":"Registered"},
                      {"ns":"Microsoft.Sql","state":"Registered"},
                      {"ns":"Microsoft.Network","state":"Registered"},
                      {"ns":"Microsoft.App","state":"Registered"},
                      {"ns":"Microsoft.EventGrid","state":"Registered"}
                    ]
                    """,
                ["group", "show", ..] => """{"id":"/subscriptions/sub-123/resourceGroups/rg-nimbus-dev","location":"northeurope"}""",
                ["ad", "signed-in-user", "show", ..] => "user-oid-1",
                ["role", "assignment", "list", ..] => """[{"roleDefinitionName":"Owner","roleDefinitionId":"/providers/Microsoft.Authorization/roleDefinitions/8e3af657-a8ff-443c-a75c-2fe8c4bcb635"}]""",
                ["keyvault", "list-deleted", ..] => "[]",
                _ => null,
            },
        };

        var service = new DoctorService(new FakeProcessRunner(), az);
        var report = await service.RunAsync(
            new DoctorOptions(
                CheckLocal: false,
                CheckAzure: true,
                ResourceGroupName: "rg-nimbus-dev",
                SolutionId: "nimbus",
                Environment: "dev",
                StorageProvider: StorageProviderChoice.SqlServer),
            CancellationToken.None);

        Assert.IsFalse(report.HasFailures);
        Assert.AreEqual(7, report.PassCount);
        Assert.AreEqual(0, report.FailCount);
    }

    [TestMethod]
    public async Task Azure_checks_fail_when_only_contributor_role_is_assigned()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["version", ..] => """{"azure-cli":"2.70.0"}""",
                ["bicep", "version"] => "Bicep CLI version 0.49.2",
                ["account", "show", ..] => """{"name":"Dev Sub","id":"sub-123","tenantId":"ten-456","user":{"name":"sp-app","type":"servicePrincipal"}}""",
                ["provider", "list", ..] => """
                    [
                      {"ns":"Microsoft.ServiceBus","state":"Registered"},
                      {"ns":"Microsoft.Web","state":"Registered"},
                      {"ns":"Microsoft.Storage","state":"Registered"},
                      {"ns":"Microsoft.Insights","state":"Registered"},
                      {"ns":"Microsoft.OperationalInsights","state":"Registered"},
                      {"ns":"Microsoft.KeyVault","state":"Registered"},
                      {"ns":"Microsoft.DocumentDB","state":"Registered"},
                      {"ns":"Microsoft.EventGrid","state":"Registered"}
                    ]
                    """,
                ["group", "show", ..] => """{"id":"/subscriptions/sub-123/resourceGroups/rg-nimbus-dev","location":"northeurope"}""",
                ["role", "assignment", "list", ..] => """[{"roleDefinitionName":"Contributor","roleDefinitionId":"/providers/Microsoft.Authorization/roleDefinitions/b24988ac-6180-42a0-ab88-20f7382dd24c"}]""",
                _ => null,
            },
        };

        var service = new DoctorService(new FakeProcessRunner(), az);
        var report = await service.RunAsync(
            new DoctorOptions(
                CheckLocal: false,
                CheckAzure: true,
                ResourceGroupName: "rg-nimbus-dev",
                StorageProvider: StorageProviderChoice.Cosmos),
            CancellationToken.None);

        Assert.IsTrue(report.HasFailures);
        var rbac = report.Checks.Single(c => c.Name == "RBAC permissions");
        Assert.AreEqual(DoctorCheckStatus.Fail, rbac.Status);
        Assert.Contains("Role Based Access Control Administrator", rbac.Detail, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Azure_checks_detect_old_az_cli_old_bicep_and_soft_deleted_key_vault()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["version", ..] => """{"azure-cli":"2.65.0"}""",
                ["bicep", "version"] => "Bicep CLI version 0.30.0",
                ["account", "show", ..] => """{"name":"Dev Sub","id":"sub-123","tenantId":"ten-456","user":{"name":"dev@contoso.com","type":"user"}}""",
                ["provider", "list", ..] => "[]",
                ["keyvault", "list-deleted", ..] => """["kv-nimbus-dev"]""",
                _ => null,
            },
        };

        var service = new DoctorService(new FakeProcessRunner(), az);
        var report = await service.RunAsync(
            new DoctorOptions(
                CheckLocal: false,
                CheckAzure: true,
                SolutionId: "nimbus",
                Environment: "dev",
                StorageProvider: StorageProviderChoice.SqlServer),
            CancellationToken.None);

        Assert.IsTrue(report.HasFailures);
        Assert.IsTrue(report.Checks.Any(c => c.Name == "Bicep CLI" && c.Status == DoctorCheckStatus.Fail));
        Assert.IsTrue(report.Checks.Any(c => c.Name == "Resource providers" && c.Status == DoctorCheckStatus.Fail));
        Assert.IsTrue(report.Checks.Any(c => c.Name == "Key Vault name collision" && c.Status == DoctorCheckStatus.Warn));
    }

    [TestMethod]
    public async Task Azure_checks_flag_storage_account_name_exceeding_24_characters()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["version", ..] => """{"azure-cli":"2.70.0"}""",
                ["bicep", "version"] => "Bicep CLI version 0.49.2",
                ["account", "show", ..] => """{"name":"Dev Sub","id":"sub-123","tenantId":"ten-456","user":{"name":"dev@contoso.com","type":"user"}}""",
                ["provider", "list", ..] => "[]",
                _ => null,
            },
        };

        var service = new DoctorService(new FakeProcessRunner(), az);
        var report = await service.RunAsync(
            new DoctorOptions(
                CheckLocal: false,
                CheckAzure: true,
                SolutionId: "veryLongCustomerSolutionName",
                Environment: "production"),
            CancellationToken.None);

        Assert.IsTrue(report.Checks.Any(c => c.Name == "Resource naming" && c.Status == DoctorCheckStatus.Fail));
    }

    [TestMethod]
    public async Task Azure_checks_require_microsoft_app_provider_for_sql_deployments()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["version", ..] => """{"azure-cli":"2.70.0"}""",
                ["bicep", "version"] => "Bicep CLI version 0.49.2",
                ["account", "show", ..] => """{"name":"Dev Sub","id":"sub-123","tenantId":"ten-456","user":{"name":"dev@contoso.com","type":"user"}}""",
                ["provider", "list", ..] => """
                    [
                      {"ns":"Microsoft.ServiceBus","state":"Registered"},
                      {"ns":"Microsoft.Web","state":"Registered"},
                      {"ns":"Microsoft.Storage","state":"Registered"},
                      {"ns":"Microsoft.Insights","state":"Registered"},
                      {"ns":"Microsoft.OperationalInsights","state":"Registered"},
                      {"ns":"Microsoft.KeyVault","state":"Registered"},
                      {"ns":"Microsoft.Sql","state":"Registered"},
                      {"ns":"Microsoft.Network","state":"Registered"},
                      {"ns":"Microsoft.EventGrid","state":"Registered"}
                    ]
                    """,
                _ => null,
            },
        };

        var service = new DoctorService(new FakeProcessRunner(), az);
        var report = await service.RunAsync(
            new DoctorOptions(CheckLocal: false, CheckAzure: true, StorageProvider: StorageProviderChoice.SqlServer),
            CancellationToken.None);

        var providerCheck = report.Checks.Single(c => c.Name == "Resource providers");
        Assert.AreEqual(DoctorCheckStatus.Fail, providerCheck.Status);
        Assert.Contains("Microsoft.App", providerCheck.Detail, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Doctor_command_emits_json_and_exits_0_for_warnings_and_1_for_failures()
    {
        var previousFactory = DoctorCommand.ServiceFactory;
        var originalOut = Console.Out;
        try
        {
            var warningRunner = new FakeProcessRunner
            {
                Handler = (file, args) => (file, args.Count > 0 ? args[0] : null) switch
                {
                    ("dotnet", "--version") => new ProcessResult(0, "10.0.404", string.Empty),
                    ("docker", "info") => new ProcessResult(0, "27.3.1", string.Empty),
                    ("aspire", "--version") => new ProcessResult(1, string.Empty, "missing"),
                    ("dotnet", "dev-certs") => new ProcessResult(0, "ok", string.Empty),
                    ("node", "--version") => new ProcessResult(0, "v22.12.0", string.Empty),
                    ("func", "--version") => new ProcessResult(0, "4.0.6610", string.Empty),
                    _ => new ProcessResult(1, string.Empty, string.Empty),
                },
            };

            DoctorCommand.ServiceFactory = () => new DoctorService(warningRunner, new RecordingAzureCliRunner());
            var writer = new StringWriter();
            Console.SetOut(writer);

            using var app = CliApplicationFactory.Create();
            var warnExit = await app.ExecuteAsync(["doctor", "--local", "--json"]);
            Assert.AreEqual(0, warnExit);

            using var doc = JsonDocument.Parse(writer.ToString());
            Assert.IsFalse(doc.RootElement.GetProperty("hasFailures").GetBoolean());
            Assert.AreEqual(1, doc.RootElement.GetProperty("warnCount").GetInt32());

            var failingRunner = new FakeProcessRunner
            {
                Handler = (_, _) => new ProcessResult(1, string.Empty, "missing"),
            };

            DoctorCommand.ServiceFactory = () => new DoctorService(failingRunner, new RecordingAzureCliRunner());
            writer = new StringWriter();
            Console.SetOut(writer);

            using var failApp = CliApplicationFactory.Create();
            var failExit = await failApp.ExecuteAsync(["doctor", "--local", "--json"]);
            Assert.AreEqual(1, failExit);

            using var failDoc = JsonDocument.Parse(writer.ToString());
            Assert.IsTrue(failDoc.RootElement.GetProperty("hasFailures").GetBoolean());
        }
        finally
        {
            DoctorCommand.ServiceFactory = previousFactory;
            Console.SetOut(originalOut);
        }
    }
}
