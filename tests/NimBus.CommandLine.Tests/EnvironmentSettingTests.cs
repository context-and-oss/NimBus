#pragma warning disable CA1707, CA2007

using System.Text.Json;
using System.Text.RegularExpressions;
using McMaster.Extensions.CommandLineUtils;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.CommandLine.Commands;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// The environment setting: what the WebApp's <c>Environment</c> app setting, the alert default
/// and the development diagnostics follow, separate from the name in the resource names.
/// </summary>
[TestClass]
public sealed class EnvironmentSettingTests
{
    private const string WebApp = "webapp-nimbus-dev-management";

    [TestMethod]
    public async Task First_creation_without_the_option_passes_no_new_parameter()
    {
        var azure = new FakeSite();

        await azure.ApplyAsync(Options());

        Assert.HasCount(2, azure.Cli.Deployments);
        foreach (var deployment in azure.Cli.Deployments)
        {
            Assert.IsNull(SqlDeploymentFake.Parameter(deployment, "environmentSetting"));
            Assert.AreEqual("dev", SqlDeploymentFake.Parameter(deployment, "environment"));
        }

        Assert.AreEqual("false", SqlDeploymentFake.Parameter(azure.WebAppDeployment, "webAppExists"));
        Assert.DoesNotContain(command => IsSettingsRead(command), azure.Cli.Commands);
    }

    [TestMethod]
    public async Task The_option_reaches_both_templates_and_leaves_names_and_plan_unchanged()
    {
        var plain = new FakeSite();
        var set = new FakeSite();

        await plain.ApplyAsync(Options());
        await set.ApplyAsync(Options(" prod "));

        for (var i = 0; i < plain.Cli.Deployments.Count; i++)
        {
            // '@' is the secure parameter file, whose name is random.
            CollectionAssert.AreEqual(
                plain.Cli.Deployments[i].Arguments.Where(a => !a.StartsWith('@')).ToList(),
                set.Cli.Deployments[i].Arguments.Where(a => !a.StartsWith('@') && !a.StartsWith("environmentSetting=", StringComparison.Ordinal)).ToList());
            Assert.AreEqual("prod", SqlDeploymentFake.Parameter(set.Cli.Deployments[i], "environmentSetting"));
        }

        Assert.AreEqual("B1", SqlDeploymentFake.Parameter(set.Cli.Deployments[0], "managementPlanSku"));
    }

    [TestMethod]
    public async Task A_later_run_without_the_option_keeps_the_value()
    {
        var azure = new FakeSite { Exists = true, Environment = "dev" };

        await azure.ApplyAsync(Options("prod"));
        Assert.AreEqual("prod", azure.Environment);

        await azure.ApplyAsync(Options());

        Assert.AreEqual("prod", azure.Environment);
        Assert.HasCount(4, azure.Cli.Deployments);
        Assert.IsTrue(azure.Cli.Deployments.All(d => SqlDeploymentFake.Parameter(d, "environmentSetting") == "prod"));
    }

    [TestMethod]
    [DataRow("prod")]
    [DataRow("Production")]
    [DataRow("Pre Prod")]
    [DataRow("sbdev")]
    [DataRow("loadtest")]
    public async Task A_live_value_other_than_development_is_kept(string live)
    {
        var azure = new FakeSite { Exists = true, Environment = live };

        await azure.ApplyAsync(Options());

        Assert.IsTrue(azure.Cli.Deployments.All(d => SqlDeploymentFake.Parameter(d, "environmentSetting") == live));
        Assert.AreEqual(live, azure.Environment);
    }

    [TestMethod]
    [DataRow("dev", "dev")]
    [DataRow("dev", "Development")]
    [DataRow("prod", " DEV ")]
    [DataRow("dev", null)]
    [DataRow("prod", "prod")]
    public async Task The_name_applies_over_a_development_unset_or_equal_live_value(string name, string? live)
    {
        var azure = new FakeSite(name) { Exists = true, Environment = live };

        await azure.ApplyAsync(Options(name: name));

        Assert.IsTrue(azure.Cli.Deployments.All(d => SqlDeploymentFake.Parameter(d, "environmentSetting") is null));
        Assert.AreEqual(name, azure.Environment);
    }

    [TestMethod]
    public async Task A_site_only_the_strict_read_finds_is_deployed_as_existing()
    {
        // 'az resource list' answers nothing here, which discovery takes for an empty group.
        var azure = new FakeSite { Exists = true, Environment = "prod" };

        await azure.ApplyAsync(Options());

        Assert.AreEqual("true", SqlDeploymentFake.Parameter(azure.WebAppDeployment, "webAppExists"));
    }

    [TestMethod]
    public async Task The_site_name_is_compared_without_case()
    {
        var azure = new FakeSite { Exists = true, Environment = "prod", ListedName = WebApp.ToUpperInvariant() };

        await azure.ApplyAsync(Options());

        Assert.AreEqual("prod", SqlDeploymentFake.Parameter(azure.WebAppDeployment, "environmentSetting"));
    }

    [TestMethod]
    [DataRow("list-fails")]
    [DataRow("list-malformed")]
    [DataRow("list-object")]
    [DataRow("list-nameless")]
    [DataRow("settings-fail")]
    [DataRow("settings-malformed")]
    [DataRow("settings-object")]
    [DataRow("settings-null-value")]
    [DataRow("settings-twice")]
    [DataRow("value-blank")]
    [DataRow("value-reference")]
    public async Task An_unreadable_site_or_value_stops_before_anything_is_deployed(string fault)
    {
        var azure = new FakeSite { Exists = true, Environment = "prod", Fault = fault };

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => azure.ApplyAsync(Options()));

        Assert.Contains("--environment-setting <value>", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(azure.Cli.Deployments);
        Assert.DoesNotContain(command => command.Contains("tag") && command.Contains("update"), azure.Cli.Commands);
    }

    [TestMethod]
    [DataRow("list-fails")]
    [DataRow("settings-fail")]
    [DataRow("value-blank")]
    public async Task The_option_states_the_value_an_unreadable_site_cannot(string fault)
    {
        var azure = new FakeSite { Exists = true, Environment = "prod", Fault = fault };

        await azure.ApplyAsync(Options("prod"));

        Assert.IsTrue(azure.Cli.Deployments.All(d => SqlDeploymentFake.Parameter(d, "environmentSetting") == "prod"));
    }

    [TestMethod]
    [DataRow("prod!")]
    [DataRow("-prod")]
    [DataRow("prod;x")]
    [DataRow("@Microsoft.KeyVault(x)")]
    [DataRow("a\nb")]
    [DataRow("12345678901234567890123456789012345678901234567890123456789012345")]
    public async Task An_invalid_option_fails_before_any_azure_call(string value)
    {
        var azure = new FakeSite();

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => azure.ApplyAsync(Options(value)));

        Assert.Contains("--environment-setting", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(azure.Cli.Commands);
    }

    [TestMethod]
    public void A_blank_option_counts_as_not_given()
    {
        Assert.IsNull(EnvironmentSetting.ParseOption(null));
        Assert.IsNull(EnvironmentSetting.ParseOption("  "));
        Assert.AreEqual("Prod", EnvironmentSetting.ParseOption(" Prod "));
    }

    [TestMethod]
    public async Task Both_sql_passes_get_the_value_that_was_read_once()
    {
        var fake = new SqlDeploymentFake { WebAppEnvironment = "prod" }.WithPasswordServer();

        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions(), CancellationToken.None);

        Assert.AreEqual(4, fake.Deployments.Count);
        Assert.IsTrue(fake.Deployments.All(d => SqlDeploymentFake.Parameter(d, "environmentSetting") == "prod"));
        Assert.AreEqual(1, fake.Commands.Count(IsSettingsRead));
    }

    [TestMethod]
    public async Task The_starter_network_never_gets_the_value_and_follows_the_resolution()
    {
        var fake = new SqlDeploymentFake { WebAppEnvironment = "prod" };
        var options = SqlDeploymentFake.Options(new NetworkOptions()) with { CreateNetwork = true, EnvironmentSetting = "test" };

        // The fake answers no outputs for the network deployment, so the run ends there.
        await Assert.ThrowsAsync<Exception>(() => fake.Deployer().ApplyAsync(options, CancellationToken.None));

        var network = fake.Commands.FindIndex(c => c.Any(a => a.EndsWith("deploy.network.bicep", StringComparison.Ordinal)));
        Assert.IsTrue(network >= 0, "the network deployment ran");
        Assert.DoesNotContain(a => a.StartsWith("environmentSetting=", StringComparison.Ordinal), fake.Commands[network]);
        Assert.IsTrue(fake.Commands.FindIndex(IsSettingsRead) is var read && read >= 0 && read < network, "resolved before the network");
    }

    [TestMethod]
    public async Task Explicit_alert_options_still_travel_unchanged()
    {
        var azure = new FakeSite { Exists = true, Environment = "dev" };

        await azure.ApplyAsync(Options("prod") with { Monitor = new MonitorDeployment(Alerts: false) });

        Assert.IsTrue(azure.Cli.Deployments.All(d => SqlDeploymentFake.Parameter(d, "monitorAlerts") == "off"));
    }

    [TestMethod]
    public void The_report_names_the_value_and_its_source()
    {
        Assert.Contains("'dev' (the deployment name)", Report(null, "dev", LiveEnvironment.Absent), StringComparison.Ordinal);
        Assert.Contains("'prod' (kept from the WebApp", Report(null, "dev", LiveEnvironment.Of("prod")), StringComparison.Ordinal);

        var changed = Report("prod", "dev", LiveEnvironment.Of("test"));
        Assert.Contains("'prod' (--environment-setting)", changed, StringComparison.Ordinal);
        Assert.Contains("'test' -> 'prod'", changed, StringComparison.Ordinal);

        Assert.DoesNotContain("->", Report("prod", "dev", LiveEnvironment.Of("prod")), StringComparison.Ordinal);
        Assert.Contains("could not be read", Report("prod", "dev", LiveEnvironment.Unreadable("no permission")), StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("prod", "dev", "dev")]
    [DataRow("prod", "dev", "Development")]
    [DataRow("prod", "dev", null)]
    [DataRow(null, "prod", "dev")]
    public void Leaving_a_development_value_lists_what_changes(string? option, string name, string? live)
    {
        var report = Report(option, name, LiveEnvironment.Of(live));

        foreach (var expected in new[]
        {
            "restarts", "site Owner", "Alice, Bob and Charlie", "Simulation", "ASPNETCORE_DETAILEDERRORS", "ASPNETCORE_CAPTURESTARTUPERRORS",
            "MCP", "15 Azure Monitor alert rules", "notify nobody", "does not delete",
        })
        {
            Assert.Contains(expected, report, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public void The_alert_lines_follow_the_alert_options()
    {
        var external = Report("prod", "dev", LiveEnvironment.Of("dev"), new EnvironmentAlertImpact(null, Notifies: true, ExternalSql: true));
        Assert.Contains("13 Azure Monitor alert rules", external, StringComparison.Ordinal);
        Assert.DoesNotContain("notify nobody", external, StringComparison.Ordinal);

        foreach (var explicitAlerts in new[] { true, false })
        {
            var report = Report("prod", "dev", LiveEnvironment.Of("dev"), new EnvironmentAlertImpact(explicitAlerts, Notifies: false, ExternalSql: false));
            Assert.DoesNotContain("alert rules", report, StringComparison.Ordinal);
            Assert.Contains("restarts", report, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [DataRow("prod", "dev", "prod")]
    [DataRow("dev", "dev", "dev")]
    [DataRow("test", "dev", "prod")]
    [DataRow(null, "dev", "dev")]
    public void Nothing_is_listed_when_no_development_value_is_left(string? option, string name, string? live)
    {
        Assert.DoesNotContain("restarts", Report(option, name, LiveEnvironment.Of(live)), StringComparison.Ordinal);
    }

    /// <summary>
    /// A value set by hand turned no alerts on, so the first run that keeps it creates the rules.
    /// </summary>
    [TestMethod]
    [DataRow(null)]
    [DataRow("prod")]
    public void Alert_rules_a_development_name_did_not_have_are_announced(string? option)
    {
        var report = Report(option, "dev", LiveEnvironment.Of("prod"));

        Assert.Contains("15 Azure Monitor alert rules", report, StringComparison.Ordinal);
        Assert.Contains("notify nobody", report, StringComparison.Ordinal);
        Assert.DoesNotContain("alert rules", Report(option, "dev", LiveEnvironment.Of("prod"), new EnvironmentAlertImpact(false, Notifies: false, ExternalSql: false)), StringComparison.Ordinal);
        Assert.DoesNotContain("alert rules", Report(option, "prod", LiveEnvironment.Of("prod")), StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_development_value_on_another_name_is_said_to_last_one_run()
    {
        Assert.Contains("on every run", Report("dev", "prod", LiveEnvironment.Of("prod")), StringComparison.Ordinal);
        Assert.DoesNotContain("on every run", Report("dev", "dev", LiveEnvironment.Of("prod")), StringComparison.Ordinal);
    }

    /// <summary>The counts nb prints are the rules the templates create.</summary>
    [TestMethod]
    public void The_alert_rule_counts_match_the_templates()
    {
        var core = SiteHardeningTests.Template("templates", "monitorAlerts.bicep");
        int Rules(string variable)
        {
            var block = Regex.Match(core, $@"^var {variable} = (?:empty\(\w+\) \? \[\] : )?\[\n(?<body>.*?)^\]", RegexOptions.Singleline | RegexOptions.Multiline);
            Assert.IsTrue(block.Success, $"var {variable} not found.");
            return Regex.Count(block.Groups["body"].Value, @"^    name: '", RegexOptions.Multiline);
        }

        var webApp = Regex.Count(SiteHardeningTests.Template("templates", "webAppAlerts.bicep"), @"^    name: 'webapp-", RegexOptions.Multiline);
        var common = Rules("serviceBusRules") + Rules("storageRules") + Rules("logRules") + webApp;

        Assert.AreEqual(EnvironmentSetting.AlertRuleCount(externalSql: false), common + Rules("cosmosRules"));
        Assert.AreEqual(EnvironmentSetting.AlertRuleCount(externalSql: false), common + Rules("sqlRules"));
        Assert.AreEqual(EnvironmentSetting.AlertRuleCount(externalSql: true), common);
    }

    [TestMethod]
    public void The_wizard_forwards_the_option()
    {
        var app = CliApplicationFactory.Create();
        var setup = app.Commands.Single(c => c.Name == "setup");
        setup.Options.Single(o => o.LongName == "environment-setting").TryParse("prod");

        CollectionAssert.Contains(SetupCommand.CollectWizardExtraArguments(setup).ToList(), "--environment-setting prod");
    }

    [TestMethod]
    public void Both_entry_templates_take_the_setting_and_the_network_template_does_not()
    {
        var core = SiteHardeningTests.Template("deploy.core.bicep");
        var webApp = SiteHardeningTests.Template("deploy.webapp.bicep");
        foreach (var entry in new[] { core, webApp })
        {
            Assert.Contains("@maxLength(64)\nparam environmentSetting string = ''", entry, StringComparison.Ordinal);
            Assert.Contains("var effectiveEnvironmentSetting = empty(trim(environmentSetting)) ? environment : trim(environmentSetting)", entry, StringComparison.Ordinal);
            Assert.Contains("var isDevelopmentEnvironment = contains([\n  'dev'\n  'development'\n], toLower(effectiveEnvironmentSetting))", entry, StringComparison.Ordinal);
        }

        Assert.Contains("name: 'Environment'\n    value: effectiveEnvironmentSetting", webApp, StringComparison.Ordinal);
        Assert.Contains("var developmentDiagnosticSettings = isDevelopmentEnvironment ? [", webApp, StringComparison.Ordinal);
        Assert.DoesNotContain("environmentSetting", SiteHardeningTests.Template("deploy.network.bicep"), StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public void The_default_plan_size_follows_the_name()
    {
        var core = SiteHardeningTests.Template("deploy.core.bicep");

        Assert.Contains("var isDevelopmentName = contains([\n  'dev'\n  'development'\n], toLower(environment))", core, StringComparison.Ordinal);
        Assert.Contains("? (isDevelopmentName ? 'B1' : 'S1')", core, StringComparison.Ordinal);
    }

    /// <summary>Every other use of the setting would put it into a name or a tag.</summary>
    [TestMethod]
    [DataRow("deploy.core.bicep", 1)]
    [DataRow("deploy.webapp.bicep", 2)]
    public void The_setting_is_used_nowhere_else(string template, int uses)
    {
        var code = Regex.Replace(SiteHardeningTests.Template(template), @"^\s*//.*$", string.Empty, RegexOptions.Multiline);

        Assert.AreEqual(uses, Regex.Count(code, @"\beffectiveEnvironmentSetting\b") - 1);
        Assert.AreEqual(3, Regex.Count(code, @"\benvironmentSetting\b"), "the parameter and its default only");
    }

    private static bool IsSettingsRead(IReadOnlyList<string> command) =>
        command is ["webapp", "config", "appsettings", "list", ..];

    private static string Report(string? option, string name, LiveEnvironment live, EnvironmentAlertImpact? alerts = null) =>
        string.Join('\n', EnvironmentSetting.Resolve(option, name, live, alerts ?? new EnvironmentAlertImpact(null, Notifies: false, ExternalSql: false)).Report);

    private static InfrastructureOptions Options(string? setting = null, string name = "dev") =>
        new("nimbus", name, $"rg-nimbus-{name}", null, null, "test", ResolverPlan: ResolverPlanChoice.FlexConsumption, EnvironmentSetting: setting);

    /// <summary>The management WebApp as az reports it; a WebApp deployment writes its setting.</summary>
    private sealed class FakeSite
    {
        private readonly string _webApp;
        private readonly string _name;

        public FakeSite(string name = "dev")
        {
            _name = name;
            _webApp = $"webapp-nimbus-{name}-management";
            Cli = new RecordingAzureCliRunner { Responder = Respond, FailWhen = Fails, OnCommand = Apply };
        }

        public RecordingAzureCliRunner Cli { get; }

        public bool Exists { get; set; }

        /// <summary>Null: the site has no such app setting.</summary>
        public string? Environment { get; set; }

        public string? ListedName { get; set; }

        public string? Fault { get; set; }

        public RecordedDeployment WebAppDeployment => Cli.Deployments.Last(d => d.Arguments.Any(a => a.EndsWith("deploy.webapp.bicep", StringComparison.Ordinal)));

        public Task ApplyAsync(InfrastructureOptions options) =>
            new InfrastructureDeployer(new CommandContext(Path.GetTempPath()), Cli).ApplyAsync(options, CancellationToken.None);

        private bool Fails(IReadOnlyList<string> arguments) =>
            (Fault == "list-fails" && arguments is ["webapp", "list", ..]) || (Fault == "settings-fail" && IsSettingsRead(arguments));

        private void Apply(IReadOnlyList<string> arguments)
        {
            if (arguments.Any(a => a.EndsWith("deploy.webapp.bicep", StringComparison.Ordinal)))
            {
                Exists = true;
                Environment = arguments.FirstOrDefault(a => a.StartsWith("environmentSetting=", StringComparison.Ordinal))?["environmentSetting=".Length..] ?? _name;
            }
        }

        private string? Respond(IReadOnlyList<string> arguments)
        {
            if (arguments is ["webapp", "list", ..])
            {
                return Fault switch
                {
                    "list-malformed" => "WARNING: not json",
                    "list-object" => "{}",
                    "list-nameless" => """[{"id":"x"}]""",
                    _ => Exists ? JsonSerializer.Serialize(new[] { new { name = "webapp-other" }, new { name = ListedName ?? _webApp } }) : "[]",
                };
            }

            if (!IsSettingsRead(arguments))
            {
                return null;
            }

            return Fault switch
            {
                "settings-malformed" => "WARNING: not json",
                "settings-object" => "{}",
                "settings-null-value" => """[{"name":"Environment","value":null}]""",
                "settings-twice" => """[{"name":"Environment","value":"prod"},{"name":"Environment","value":"dev"}]""",
                "value-blank" => """[{"name":"Environment","value":" "}]""",
                "value-reference" => """[{"name":"Environment","value":"@Microsoft.KeyVault(SecretUri=https://example.test/x)"}]""",
                _ => Environment is null ? "[]" : JsonSerializer.Serialize(new[] { new { name = "Environment", value = Environment, slotSetting = false } }),
            };
        }
    }
}
