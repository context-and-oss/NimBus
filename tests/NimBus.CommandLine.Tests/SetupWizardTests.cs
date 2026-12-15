#pragma warning disable CA1707, CA2007

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public class SetupWizardTests
{
    private sealed class ScriptedPrompter : ISetupPrompter
    {
        private readonly Queue<bool> _confirms = new();
        private readonly Queue<string> _texts = new();
        private readonly Queue<string> _secrets = new();
        private readonly Queue<object> _choices = new();

        public ScriptedPrompter Confirm(bool answer)
        {
            _confirms.Enqueue(answer);
            return this;
        }

        public ScriptedPrompter Text(string answer)
        {
            _texts.Enqueue(answer);
            return this;
        }

        public ScriptedPrompter Secret(string answer)
        {
            _secrets.Enqueue(answer);
            return this;
        }

        public ScriptedPrompter Choice<T>(T answer)
            where T : notnull
        {
            _choices.Enqueue(answer);
            return this;
        }

        bool ISetupPrompter.Confirm(string prompt, bool defaultValue) => _confirms.Dequeue();

        string ISetupPrompter.AskText(string prompt, string? defaultValue, Func<string, string?>? validate)
        {
            var answer = _texts.Dequeue();
            if (validate is not null)
            {
                var error = validate(answer);
                Assert.IsNull(error, $"Validation failed for '{prompt}' with '{answer}': {error}");
            }

            return answer;
        }

        string ISetupPrompter.AskSecret(string prompt, Func<string, string?>? validate)
        {
            var answer = _secrets.Dequeue();
            if (validate is not null)
            {
                var error = validate(answer);
                Assert.IsNull(error, $"Secret validation failed for '{prompt}': {error}");
            }

            return answer;
        }

        T ISetupPrompter.Choose<T>(string prompt, IReadOnlyList<(T Value, string Label)> choices)
        {
            var expected = (T)_choices.Dequeue();
            Assert.IsTrue(choices.Any(c => EqualityComparer<T>.Default.Equals(c.Value, expected)),
                $"Choice '{expected}' was not offered for prompt '{prompt}'.");
            return expected;
        }
    }

    [TestMethod]
    public async Task Wizard_builds_sql_starter_network_and_secretless_entra_plan_for_new_rg()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["account", "show", ..] => """{"name":"Sandbox","id":"sub-1","tenantId":"ten-1","user":{"name":"dev@contoso.com","type":"user"}}""",
                _ => null,
            },
            FailWhen = args => args is ["group", "show", ..],
        };

        var prompter = new ScriptedPrompter()
            .Confirm(true) // confirm subscription
            .Text("acme") // solutionId
            .Text("dev") // environment
            .Text("rg-acme-dev") // rg
            .Text("northeurope") // location for new rg
            .Choice(StorageProviderChoice.SqlServer)
            .Choice("starter") // starter VNet
            .Choice(SetupAuthMode.EntraAuto)
            .Choice("demo") // built-in catalog
            .Confirm(true); // proceed

        var wizard = new SetupWizard(az, prompter);
        var plan = await wizard.RunAsync(new SetupWizardDefaults(), CancellationToken.None);

        Assert.IsTrue(plan.Confirmed);
        Assert.AreEqual("acme", plan.SolutionId);
        Assert.AreEqual("dev", plan.Environment);
        Assert.AreEqual("rg-acme-dev", plan.ResourceGroupName);
        Assert.AreEqual("northeurope", plan.Location);
        Assert.IsTrue(plan.CreateResourceGroup);
        Assert.AreEqual(StorageProviderChoice.SqlServer, plan.StorageProvider);
        Assert.AreEqual(SqlProvisioningMode.Provision, plan.SqlMode);
        Assert.IsTrue(plan.CreateNetwork);
        Assert.AreEqual(SetupAuthMode.EntraAuto, plan.AuthMode);
        Assert.Contains("--create-resource-group", plan.ReproducibleCommand, StringComparison.Ordinal);
        Assert.Contains("--create-network", plan.ReproducibleCommand, StringComparison.Ordinal);
        Assert.Contains("--auth entra-auto", plan.ReproducibleCommand, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Wizard_reproducible_command_never_embeds_plaintext_identity_password()
    {
        const string secretPassword = "SuperSecretPassword123";
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["account", "show", ..] => """{"name":"Sandbox","id":"sub-1","tenantId":"ten-1","user":{"name":"dev@contoso.com","type":"user"}}""",
                ["group", "show", ..] => "westeurope",
                _ => null,
            },
        };

        var prompter = new ScriptedPrompter()
            .Confirm(true) // confirm subscription
            .Text("acme")
            .Text("dev")
            .Text("rg-acme-dev")
            .Choice(StorageProviderChoice.SqlServer)
            .Choice("starter")
            .Choice(SetupAuthMode.Identity)
            .Text("admin@acme.test")
            .Secret(secretPassword)
            .Choice("demo")
            .Confirm(true);

        var wizard = new SetupWizard(az, prompter);
        var plan = await wizard.RunAsync(new SetupWizardDefaults(), CancellationToken.None);

        Assert.IsTrue(plan.Confirmed);
        Assert.AreEqual(secretPassword, plan.IdentityAdminPassword);
        Assert.DoesNotContain(secretPassword, plan.ReproducibleCommand, StringComparison.Ordinal);
        Assert.Contains(DeploymentSecrets.IdentityAdminPasswordEnvironmentVariable, plan.ReproducibleCommand, StringComparison.Ordinal);
        Assert.Contains("--identity-admin-email admin@acme.test", plan.ReproducibleCommand, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ValidateIdentityPassword_enforces_length_and_character_classes()
    {
        Assert.IsNull(SetupWizard.ValidateIdentityPassword("ValidPassword123"));
        Assert.IsNotNull(SetupWizard.ValidateIdentityPassword("Short1A"));
        Assert.IsNotNull(SetupWizard.ValidateIdentityPassword("alllowercase1234"));
        Assert.IsNotNull(SetupWizard.ValidateIdentityPassword("NoDigitsAtAllHere"));
    }

    [TestMethod]
    public void FormatReproducibleCommand_preserves_postfix_plan_admin_oids_and_extra_args()
    {
        var plan = new SetupWizardPlan(
            "acme",
            "prod",
            "rg-acme-prod",
            "westeurope",
            CreateResourceGroup: true,
            StorageProviderChoice.SqlServer,
            SqlProvisioningMode.Provision,
            CreateNetwork: true,
            VnetAddressPrefix: "10.60.0.0/22",
            ResolverSubnetId: null,
            WebAppSubnetId: null,
            SetupAuthMode.EntraAuto,
            IdentityAdminEmail: null,
            IdentityAdminPassword: null,
            SqlConnectionString: null,
            PlatformPackage: "Acme.Contracts@1.2.0",
            PlatformFeed: null,
            ReproducibleCommand: string.Empty,
            Confirmed: true,
            ResourceNamePostfix: "v2",
            ResolverPlan: ResolverPlanChoice.ElasticPremium,
            AdminUserObjectIds: ["user-oid-1"],
            AdminGroupObjectIds: ["group-oid-1"],
            ExtraArguments: ["--management-plan-sku P1v3", "--key-vault none"]);

        var command = SetupWizard.FormatReproducibleCommand(plan);

        Assert.Contains("--resource-name-postfix v2", command, StringComparison.Ordinal);
        Assert.Contains("--resolver-plan ElasticPremium", command, StringComparison.Ordinal);
        Assert.Contains("--admin-user-oid user-oid-1", command, StringComparison.Ordinal);
        Assert.Contains("--admin-group-oid group-oid-1", command, StringComparison.Ordinal);
        Assert.Contains("--management-plan-sku P1v3", command, StringComparison.Ordinal);
        Assert.Contains("--key-vault none", command, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Bootstrap_creates_resource_group_when_missing_and_skips_when_existing()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args is ["group", "exists", ..] ? "false" : null,
        };

        var bootstrap = new AzureBootstrapService(az, delay: (_, _) => Task.CompletedTask);
        var created = await bootstrap.EnsureResourceGroupAsync("rg-new", "northeurope", CancellationToken.None);

        Assert.IsTrue(created);
        Assert.IsTrue(az.Commands.Any(c => c is ["group", "create", "--name", "rg-new", "--location", "northeurope"]));

        az.Responder = args => args is ["group", "exists", ..] ? "true" : null;
        var createdAgain = await bootstrap.EnsureResourceGroupAsync("rg-new", "northeurope", CancellationToken.None);
        Assert.IsFalse(createdAgain);
    }

    [TestMethod]
    public async Task Bootstrap_registers_missing_providers_and_polls_until_registered()
    {
        var listCalls = 0;
        var az = new RecordingAzureCliRunner
        {
            Responder = args =>
            {
                if (args is ["provider", "list", ..])
                {
                    listCalls++;
                    return listCalls == 1
                        ? """[{"ns":"Microsoft.ServiceBus","state":"NotRegistered"},{"ns":"Microsoft.Web","state":"Registered"}]"""
                        : """
                          [
                            {"ns":"Microsoft.ServiceBus","state":"Registered"},
                            {"ns":"Microsoft.Web","state":"Registered"},
                            {"ns":"Microsoft.Storage","state":"Registered"},
                            {"ns":"Microsoft.Insights","state":"Registered"},
                            {"ns":"Microsoft.OperationalInsights","state":"Registered"},
                            {"ns":"Microsoft.KeyVault","state":"Registered"},
                            {"ns":"Microsoft.Sql","state":"Registered"},
                            {"ns":"Microsoft.Network","state":"Registered"},
                            {"ns":"Microsoft.App","state":"Registered"}
                          ]
                          """;
                }

                return null;
            },
        };

        var bootstrap = new AzureBootstrapService(az, delay: (_, _) => Task.CompletedTask);
        await bootstrap.EnsureProvidersRegisteredAsync(StorageProviderChoice.SqlServer, usesStarterNetwork: true, CancellationToken.None);

        Assert.IsTrue(az.Commands.Any(c => c is ["provider", "register", "--namespace", "Microsoft.ServiceBus"]));
        Assert.IsTrue(az.Commands.Any(c => c is ["provider", "register", "--namespace", "Microsoft.Sql"]));
        Assert.IsTrue(az.Commands.Any(c => c is ["provider", "register", "--namespace", "Microsoft.App"]));
        Assert.IsFalse(az.Commands.Any(c => c is ["provider", "register", "--namespace", "Microsoft.Web"]));
    }
}
