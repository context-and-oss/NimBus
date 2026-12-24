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
        Assert.AreEqual("prod", azure.Environment);
    }

    /// <summary>.NET reads configuration keys without case, so the WebApp runs on such a setting too.</summary>
    [TestMethod]
    [DataRow("ENVIRONMENT")]
    [DataRow("environment")]
    public async Task The_setting_is_found_whatever_the_case_of_its_name(string settingName)
    {
        var azure = new FakeSite { Exists = true, Environment = "prod", SettingName = settingName };

        await azure.ApplyAsync(Options());

        Assert.IsTrue(azure.Cli.Deployments.All(d => SqlDeploymentFake.Parameter(d, "environmentSetting") == "prod"));
    }

    /// <summary>The other settings hold secrets: only names, and the one value, are asked for.</summary>
    [TestMethod]
    public async Task Only_the_value_of_this_setting_is_read()
    {
        var azure = new FakeSite { Exists = true, Environment = "prod", SettingName = "ENVIRONMENT" };

        await azure.ApplyAsync(Options());

        CollectionAssert.AreEqual(
            new[] { "map(&name, @)", "[?name=='ENVIRONMENT'].{name:name, value:value}" },
            azure.Cli.Commands.Where(IsSettingsRead).Select(QueryOf).ToList());
    }

    [TestMethod]
    [DataRow("site")]
    [DataRow("site-without-location")]
    [DataRow("fails")]
    [DataRow("blank")]
    [DataRow("malformed")]
    [DataRow("object")]
    [DataRow("nameless")]
    [DataRow("duplicate-member")]
    [DataRow("null-record")]
    [DataRow("null-among-others")]
    [DataRow("nested-array")]
    [DataRow("text-record")]
    [DataRow("number-as-name")]
    [DataRow("undecodable-name")]
    [DataRow("invisible-character-in-name")]
    [DataRow("ideographic-stop-in-name")]
    [DataRow("space-after-name")]
    public async Task A_site_the_web_app_list_leaves_out_is_read_by_name(string resourceList)
    {
        var azure = new FakeSite { Exists = true, Environment = "prod", ResourceList = resourceList, Fault = "list-misses-site" };

        await azure.ApplyAsync(Options());

        Assert.AreEqual(1, azure.Cli.Commands.Count(IsSiteRead));
        Assert.AreEqual("prod", azure.Environment);
        Assert.IsTrue(azure.Cli.Deployments.All(d => SqlDeploymentFake.Parameter(d, "environmentSetting") == "prod"));
        Assert.AreEqual("true", SqlDeploymentFake.Parameter(azure.WebAppDeployment, "webAppExists"));
    }

    /// <summary>The resource list is complete here and does not show the site: permissions can shorten it.</summary>
    [TestMethod]
    [DataRow("list-fails")]
    [DataRow("list-malformed")]
    [DataRow("list-object")]
    [DataRow("list-nameless")]
    [DataRow("list-null")]
    [DataRow("list-blank")]
    [DataRow("list-name-with-space")]
    [DataRow("list-name-with-hyphen-first")]
    [DataRow("list-name-with-invisible-character")]
    [DataRow("list-name-with-ideographic-stop")]
    [DataRow("list-duplicate-member")]
    [DataRow("list-undecodable")]
    public async Task A_web_app_list_that_cannot_be_read_is_settled_by_a_read_by_name(string fault)
    {
        foreach (var option in new[] { null, "prod" })
        {
            var azure = new FakeSite { Exists = true, Environment = "prod", Fault = fault };

            await azure.ApplyAsync(Options(option));

            Assert.AreEqual(1, azure.Cli.Commands.Count(IsSiteRead));
            Assert.IsTrue(azure.Cli.Deployments.All(d => SqlDeploymentFake.Parameter(d, "environmentSetting") == "prod"));
            Assert.AreEqual("true", SqlDeploymentFake.Parameter(azure.WebAppDeployment, "webAppExists"));
        }
    }

    [TestMethod]
    [DataRow("list-fails")]
    [DataRow("list-malformed")]
    [DataRow("list-object")]
    [DataRow("list-nameless")]
    [DataRow("list-null")]
    [DataRow("list-blank")]
    [DataRow("list-name-with-space")]
    [DataRow("list-name-with-hyphen-first")]
    [DataRow("list-name-with-invisible-character")]
    [DataRow("list-name-with-ideographic-stop")]
    [DataRow("list-duplicate-member")]
    [DataRow("list-undecodable")]
    public async Task No_list_outvotes_two_failed_reads_of_the_site(string fault)
    {
        var azure = new FakeSite { Exists = true, Environment = "prod", Fault = fault, SiteFault = "site-fails" };

        foreach (var option in new[] { null, "prod" })
        {
            var error = await Assert.ThrowsExactlyAsync<CommandException>(() => azure.ApplyAsync(Options(option)));
            Assert.Contains("whether the WebApp exists", error.Message, StringComparison.Ordinal);
            Assert.IsEmpty(azure.Cli.Deployments);
            Assert.DoesNotContain(command => command.Contains("tag") && command.Contains("update"), azure.Cli.Commands);
        }
    }

    [TestMethod]
    public async Task A_missing_site_is_absent_when_the_web_app_list_fails()
    {
        var azure = new FakeSite { Fault = "list-fails" };

        await azure.ApplyAsync(Options());

        Assert.AreEqual(1, azure.Cli.Commands.Count(IsSiteRead));
        Assert.AreEqual("false", SqlDeploymentFake.Parameter(azure.WebAppDeployment, "webAppExists"));
    }

    [TestMethod]
    [DataRow("site")]
    [DataRow("fails")]
    [DataRow("malformed")]
    public async Task A_site_that_its_own_read_reports_missing_is_absent(string resourceList)
    {
        var azure = new FakeSite { ResourceList = resourceList };

        await azure.ApplyAsync(Options());

        Assert.IsTrue(azure.Cli.Deployments.All(d => SqlDeploymentFake.Parameter(d, "environmentSetting") is null));
        Assert.AreEqual("false", SqlDeploymentFake.Parameter(azure.WebAppDeployment, "webAppExists"));
    }

    [TestMethod]
    [DataRow("site-fails")]
    [DataRow("site-other")]
    [DataRow("site-malformed")]
    [DataRow("site-denied-in-a-misleading-scope")]
    [DataRow("site-child-missing")]
    [DataRow("site-other-missing")]
    [DataRow("site-other-group-missing")]
    [DataRow("site-group-missing")]
    [DataRow("site-missing-in-plain-text")]
    [DataRow("site-missing-after-another-error")]
    public async Task Only_a_not_found_answer_for_this_site_means_it_is_absent(string fault)
    {
        var azure = new FakeSite { Exists = true, Environment = "prod", ResourceList = "site", Fault = fault };

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => azure.ApplyAsync(Options()));
        Assert.Contains("--environment-setting <value>", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(azure.Cli.Deployments);

        await azure.ApplyAsync(Options("prod"));
        Assert.AreEqual("true", SqlDeploymentFake.Parameter(azure.WebAppDeployment, "webAppExists"));
    }

    /// <summary>
    /// The option states the value, not whether the site exists. Deployed as new, an existing
    /// site would lose the settings the template otherwise preserves.
    /// </summary>
    [TestMethod]
    [DataRow("fails", "list-misses-site")]
    [DataRow("malformed", "list-misses-site")]
    [DataRow("fails", "list-fails")]
    public async Task A_run_that_cannot_tell_whether_the_site_exists_stops_even_with_the_option(string resourceList, string fault)
    {
        var azure = new FakeSite { Exists = true, Environment = "prod", ResourceList = resourceList, Fault = fault, SiteFault = "site-fails" };

        foreach (var option in new[] { null, "prod" })
        {
            var error = await Assert.ThrowsExactlyAsync<CommandException>(() => azure.ApplyAsync(Options(option)));
            Assert.Contains("whether the WebApp exists", error.Message, StringComparison.Ordinal);
            Assert.IsEmpty(azure.Cli.Deployments);
        }
    }

    /// <summary>One GET of the site resource; 'az webapp show' would fetch publishing credentials too.</summary>
    [TestMethod]
    public async Task The_site_is_read_with_one_request_for_the_resource_alone()
    {
        var azure = new FakeSite { Exists = true, Environment = "prod", ResourceList = "site", Fault = "list-misses-site" };

        await azure.ApplyAsync(Options());

        var read = azure.Cli.Commands.Single(IsSiteRead);
        CollectionAssert.AreEqual(
            new[]
            {
                "rest", "--method", "get",
                "--url", $"{RecordingAzureCliRunner.ResourceGroupIdPrefix}rg-nimbus-dev/providers/Microsoft.Web/sites/{WebApp}?api-version=2022-03-01",
                "--query", "{id:id}", "--output", "json",
            },
            read.ToArray());
        Assert.DoesNotContain(command => command is ["webapp", "show", ..], azure.Cli.Commands);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("other-resources")]
    public async Task Two_lists_that_agree_need_no_read_by_name(string? resourceList)
    {
        var azure = new FakeSite { ResourceList = resourceList };

        await azure.ApplyAsync(Options());

        Assert.DoesNotContain(command => IsSiteRead(command), azure.Cli.Commands);
    }

    /// <summary>On Windows az runs through cmd.exe, where a bare ampersand would end the command.</summary>
    [TestMethod]
    public void The_projection_that_keeps_nulls_is_quoted_for_cmd()
    {
        Assert.AreEqual("az.cmd --query \"map(&name, @)\"", AzureCliRunner.BuildWindowsCommand(["--query", LiveEnvironment.NamesQuery]));
    }

    /// <summary>What az writes to standard error may quote settings, so none of it is printed.</summary>
    [TestMethod]
    [DataRow("list-fails", "(AuthorizationFailed) no access. AccountKey=made-up-secret", "permission denied")]
    [DataRow("settings-fail", "Please run 'az login'. AccountKey=made-up-secret", "not signed in")]
    [DataRow("value-fail", "(TooManyRequests) AccountKey=made-up-secret", "throttled")]
    [DataRow("site-fails", "AccountKey=made-up-secret", "exit code 1")]
    public async Task The_error_output_of_az_is_not_printed(string fault, string standardError, string category)
    {
        var azure = new FakeSite { Exists = true, Environment = "prod", ResourceList = "site", Fault = fault, SiteFault = "site-fails", StandardError = standardError };

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => azure.ApplyAsync(Options()));
        Assert.Contains(category, error.Message, StringComparison.Ordinal);
        Assert.Contains("exit code 1", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("made-up-secret", error.Message, StringComparison.Ordinal);

        var original = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            await azure.ApplyAsync(Options("prod"));
        }
        finally
        {
            Console.SetOut(original);
        }

        Assert.Contains(category, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("made-up-secret", output.ToString(), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task The_site_name_is_compared_without_case()
    {
        var azure = new FakeSite { Exists = true, Environment = "prod", ListedName = WebApp.ToUpperInvariant() };

        await azure.ApplyAsync(Options());

        Assert.AreEqual("prod", SqlDeploymentFake.Parameter(azure.WebAppDeployment, "environmentSetting"));
    }

    [TestMethod]
    [DataRow("settings-fail")]
    [DataRow("settings-malformed")]
    [DataRow("settings-object")]
    [DataRow("settings-nameless")]
    [DataRow("settings-null")]
    [DataRow("settings-blank")]
    [DataRow("settings-twice")]
    [DataRow("settings-two-cases")]
    [DataRow("value-fail")]
    [DataRow("value-gone")]
    [DataRow("value-null")]
    [DataRow("value-twice")]
    [DataRow("value-of-another")]
    [DataRow("value-nameless")]
    [DataRow("value-duplicate-member")]
    [DataRow("value-undecodable")]
    [DataRow("value-blank")]
    [DataRow("value-reference")]
    public async Task An_unreadable_value_stops_before_anything_is_deployed(string fault)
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
        Assert.AreEqual(1, fake.Commands.Count(c => IsSettingsRead(c) && QueryOf(c) != "map(&name, @)"));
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
            "restarts", "site Owner", "Simulation", "ASPNETCORE_DETAILEDERRORS", "ASPNETCORE_CAPTURESTARTUPERRORS",
            "MCP", "15 Azure Monitor alert rules", "notify nobody", "does not delete",
        })
        {
            Assert.Contains(expected, report, StringComparison.Ordinal);
        }
    }

    /// <summary>Each line follows the rule of the code that reads the value, not one common test.</summary>
    [TestMethod]
    [DataRow("dev", "sbdev", false, true)]
    [DataRow("development", "prod", false, true)]
    [DataRow("dev", "prod", true, true)]
    [DataRow("DEV", "test", true, true)]
    [DataRow("sbdev", "prod", true, false)]
    [DataRow("sbdev", "test", true, false)]
    public void Only_what_a_reader_treats_differently_is_listed(string live, string option, bool demoHidden, bool purgeRestricted)
    {
        var report = Report(option, "dev", LiveEnvironment.Of(live));

        Assert.AreEqual(demoHidden, report.Contains("Alice, Bob and Charlie", StringComparison.Ordinal), report);
        Assert.AreEqual(purgeRestricted, report.Contains("site Owner", StringComparison.Ordinal), report);
        Assert.AreEqual(purgeRestricted, report.Contains("Simulation", StringComparison.Ordinal), report);
        Assert.Contains("restarts", report, StringComparison.Ordinal);
        Assert.Contains("MCP", report, StringComparison.Ordinal);
    }

    [TestMethod]
    public void The_demo_endpoint_rule_is_the_web_apps()
    {
        var source = File.ReadAllText(Path.Combine(SiteHardeningTests.RepositoryRoot(), "src", "NimBus.WebApp", "Services", "EndpointVisibility.cs"));

        Assert.Contains("DemoEnvironments = [\"dev\", \"sbdev\"]", source, StringComparison.Ordinal);
        Assert.IsTrue(EnvironmentSetting.ListsDemoEndpoints("DEV") && EnvironmentSetting.ListsDemoEndpoints("sbdev"));
        Assert.IsFalse(EnvironmentSetting.ListsDemoEndpoints("development") || EnvironmentSetting.ListsDemoEndpoints("prod"));
    }

    [TestMethod]
    public void An_unknown_value_is_listed_as_a_condition()
    {
        var report = Report("prod", "dev", LiveEnvironment.Unreadable("no answer"));

        Assert.Contains("If the current value is dev", report, StringComparison.Ordinal);
        Assert.Contains("15 Azure Monitor alert rules", report, StringComparison.Ordinal);
    }

    [TestMethod]
    public void The_alert_lines_follow_the_alert_options()
    {
        var external = Report("prod", "dev", LiveEnvironment.Of("dev"), new EnvironmentAlertImpact(null, Notifies: true, ExternalSql: true));
        Assert.Contains("13 Azure Monitor alert rules", external, StringComparison.Ordinal);
        Assert.DoesNotContain("notify nobody", external, StringComparison.Ordinal);

        var off = Report("prod", "dev", LiveEnvironment.Of("dev"), new EnvironmentAlertImpact(false, Notifies: false, ExternalSql: false));
        Assert.DoesNotContain("alert rules", off, StringComparison.Ordinal);
        Assert.Contains("restarts", off, StringComparison.Ordinal);

        var on = Report("prod", "dev", LiveEnvironment.Of("dev"), new EnvironmentAlertImpact(true, Notifies: false, ExternalSql: false));
        Assert.Contains("15 Azure Monitor alert rules", on, StringComparison.Ordinal);
        Assert.Contains("notify nobody", on, StringComparison.Ordinal);
        Assert.Contains("restarts", on, StringComparison.Ordinal);
        Assert.DoesNotContain("--monitor-alerts off", on, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("prod", "dev", "prod")]
    [DataRow("dev", "dev", "dev")]
    [DataRow("test", "dev", "prod")]
    [DataRow(null, "dev", "dev")]
    public void No_reader_change_is_listed_when_no_development_value_is_left(string? option, string name, string? live)
    {
        var report = Report(option, name, LiveEnvironment.Of(live));

        foreach (var unexpected in new[] { "site Owner", "Alice, Bob and Charlie", "Simulation", "MCP", "With the new value" })
        {
            Assert.DoesNotContain(unexpected, report, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [DataRow("dev", "dev", "dev")]
    [DataRow(null, "dev", "dev")]
    [DataRow(null, "prod", "prod")]
    [DataRow("test", "prod", "prod")]
    public void Nothing_is_listed_when_nothing_depends_on_the_difference(string? option, string name, string live)
    {
        Assert.DoesNotContain("  - ", Report(option, name, LiveEnvironment.Of(live)), StringComparison.Ordinal);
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
        Assert.Contains("If the last deployment used a development value", report, StringComparison.Ordinal);
        Assert.Contains("ASPNETCORE_DETAILEDERRORS", report, StringComparison.Ordinal);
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
    [DataRow("prod")]
    [DataRow("Pre Prod")]
    [DataRow("prod --monitor-alerts off")]
    public void The_command_the_wizard_prints_gives_the_same_value_when_it_is_run(string value)
    {
        var setup = CliApplicationFactory.Create().Commands.Single(c => c.Name == "setup");
        setup.Options.Single(o => o.LongName == "environment-setting").TryParse(value);
        var plan = new SetupWizardPlan(
            "nimbus", "dev", "rg-nimbus-dev", null, false, StorageProviderChoice.Cosmos, SqlProvisioningMode.Provision, false, null, null, null,
            SetupAuthMode.EntraAuto, null, null, null, null, null, string.Empty, true,
            ExtraArguments: SetupCommand.CollectWizardExtraArguments(setup));

        // A shell keeps a double-quoted part together and drops the quotes.
        var arguments = Regex.Matches(SetupWizard.FormatReproducibleCommand(plan), "\"([^\"]*)\"|(\\S+)")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
            .Skip(1)
            .ToArray();
        var replayed = CliApplicationFactory.Create().Parse(arguments).SelectedCommand;

        Assert.AreEqual(value, replayed.Options.Single(o => o.LongName == "environment-setting").Value());
        Assert.IsFalse(replayed.Options.Single(o => o.LongName == "monitor-alerts").HasValue());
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

    private static bool IsSiteRead(IReadOnlyList<string> command) =>
        command is ["rest", ..] && command.Any(a => Regex.IsMatch(a, @"/providers/Microsoft\.Web/sites/[^/]+$"));

    private static string QueryOf(IReadOnlyList<string> command) => command[command.ToList().IndexOf("--query") + 1];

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
            Cli = new RecordingAzureCliRunner { Responder = Respond, FailWhen = Fails, ErrorFor = ErrorOf, OnCommand = Apply };
        }

        public RecordingAzureCliRunner Cli { get; }

        public bool Exists { get; set; }

        /// <summary>Null: the site has no such app setting.</summary>
        public string? Environment { get; set; }

        /// <summary>The name of the setting as the site has it.</summary>
        public string SettingName { get; set; } = "Environment";

        public string? ListedName { get; set; }

        /// <summary>What 'az resource list' answers; "site" shows the site, whether or not it exists. Null: an empty list.</summary>
        public string? ResourceList { get; set; }

        public string? StandardError { get; set; }

        public string? Fault { get; set; }

        /// <summary>The fault of the read by name, when <see cref="Fault"/> is another one.</summary>
        public string? SiteFault { get; set; }

        public RecordedDeployment WebAppDeployment => Cli.Deployments.Last(d => d.Arguments.Any(a => a.EndsWith("deploy.webapp.bicep", StringComparison.Ordinal)));

        public Task ApplyAsync(InfrastructureOptions options) =>
            new InfrastructureDeployer(new CommandContext(Path.GetTempPath()), Cli).ApplyAsync(options, CancellationToken.None);

        private bool Fails(IReadOnlyList<string> arguments) =>
            (Fault == "list-fails" && arguments is ["webapp", "list", ..])
            || (ResourceList == "fails" && arguments is ["resource", "list", ..])
            || (IsSiteRead(arguments) && SiteError() is not null)
            || (Fault == "settings-fail" && IsSettingsRead(arguments))
            || (Fault == "value-fail" && IsSettingsRead(arguments) && QueryOf(arguments) != "map(&name, @)");

        private string? ErrorOf(IReadOnlyList<string> arguments) => StandardError ?? (IsSiteRead(arguments) ? SiteError() : null);

        /// <summary>As 'az rest' prints them: the reason and the body of the answer.</summary>
        private string? SiteError()
        {
            static string Error(string reason, string code, string message) =>
                $"ERROR: {reason}({JsonSerializer.Serialize(new { error = new { code, message } })})";
            static string Missing(string resource, string group) =>
                Error("Not Found", "ResourceNotFound", $"The Resource '{resource}' under resource group '{group}' was not found. For more details please go to https://aka.ms/ARMResourceNotFoundFix");
            var site = $"Microsoft.Web/sites/{_webApp}";
            var group = $"rg-nimbus-{_name}";

            return (SiteFault ?? Fault) switch
            {
                "site-fails" => "ERROR: simulated failure",
                "site-denied-in-a-misleading-scope" => Error("Forbidden", "AuthorizationFailed", $"No access over scope '/subscriptions/0/resourceGroups/rg-ResourceNotFound': The Resource '{site}' under resource group '{group}' was not found."),
                "site-child-missing" => Missing($"{site}/config/web", group),
                "site-other-missing" => Missing($"{site}2", group),
                "site-other-group-missing" => Missing(site, $"{group}2"),
                "site-group-missing" => Error("Not Found", "ResourceGroupNotFound", $"Resource group '{group}' could not be found."),
                "site-missing-in-plain-text" => $"ERROR: (ResourceNotFound) The Resource '{site}' under resource group '{group}' was not found.",
                "site-missing-after-another-error" => $"ERROR: something else\n{Missing(site, group)}",
                _ => Exists ? null : Missing(site, group),
            };
        }

        private void Apply(IReadOnlyList<string> arguments)
        {
            if (arguments.Any(a => a.EndsWith("deploy.webapp.bicep", StringComparison.Ordinal)))
            {
                Exists = true;
                SettingName = "Environment";
                Environment = arguments.FirstOrDefault(a => a.StartsWith("environmentSetting=", StringComparison.Ordinal))?["environmentSetting=".Length..] ?? _name;
            }
        }

        private string? Respond(IReadOnlyList<string> arguments)
        {
            if (arguments is ["resource", "list", ..] && QueryOf(arguments).Contains("{name:name, location:location, type:type}", StringComparison.Ordinal))
            {
                return ProjectResources(QueryOf(arguments), ResourceList switch
                {
                    "site" => JsonSerializer.Serialize(new[] { new { name = _webApp, location = "westeurope" } }),
                    "site-without-location" => JsonSerializer.Serialize(new[] { new { name = _webApp, location = (string?)null } }),
                    "blank" => " ",
                    "malformed" => "WARNING: not json",
                    "object" => "{}",
                    "nameless" => """[{"name":null,"location":"westeurope"}]""",
                    "duplicate-member" => """[{"name":"a","name":"b","location":"westeurope"}]""",
                    "null-record" => "[null]",
                    "null-among-others" => """[{"name":"other","location":"westeurope"}, null]""",
                    "nested-array" => """[[{"name":"other","location":"westeurope"}]]""",
                    "text-record" => """["other"]""",
                    "number-as-name" => """[{"name":3,"location":"westeurope"}]""",
                    "undecodable-name" => """[{"name":"\ud800","location":"westeurope"}]""",
                    "invisible-character-in-name" => $$"""[{"name":"{{_webApp}}\u200b","location":"westeurope"}]""",
                    "ideographic-stop-in-name" => $$"""[{"name":"{{_webApp}}\u3002","location":"westeurope"}]""",
                    "space-after-name" => $$"""[{"name":"{{_webApp}} ","location":"westeurope"}]""",
                    "other-resources" => """[{"name":"Failure Anomalies - ai (1)","location":"global"},{"name":"sql-x/db_1","location":"westeurope"}]""",
                    _ => "[]",
                });
            }

            if (arguments is ["webapp", "list", ..])
            {
                return Project(QueryOf(arguments), Fault switch
                {
                    "list-malformed" => "WARNING: not json",
                    "list-object" => "{}",
                    "list-nameless" => """[{"id":"x"}]""",
                    "list-null" => "[null]",
                    "list-blank" => """[{"name":" "}]""",
                    "list-name-with-space" => """[{"name":"web app"}]""",
                    "list-name-with-hyphen-first" => """[{"name":"-web"}]""",
                    "list-name-with-invisible-character" => $$"""[{"name":"{{_webApp}}\u200b"}]""",
                    "list-name-with-ideographic-stop" => $$"""[{"name":"{{_webApp}}\u3002"}]""",
                    "list-duplicate-member" => """[{"name":"a","name":"b"}]""",
                    "list-undecodable" => """[{"name":"\ud800"}]""",
                    { } fault when fault == "list-misses-site" || fault.StartsWith("site-", StringComparison.Ordinal) => "[]",
                    _ => Exists ? JsonSerializer.Serialize(new[] { new { name = "webapp-other" }, new { name = ListedName ?? _webApp } }) : "[]",
                });
            }

            if (IsSiteRead(arguments))
            {
                return Fault == "site-malformed"
                    ? "WARNING: not json"
                    : JsonSerializer.Serialize(new { id = $"{RecordingAzureCliRunner.ResourceGroupIdPrefix}rg-nimbus-{_name}/providers/Microsoft.Web/sites/{(Fault == "site-other" ? "webapp-other" : _webApp)}" });
            }

            if (!IsSettingsRead(arguments))
            {
                return null;
            }

            return QueryOf(arguments).StartsWith("[?", StringComparison.Ordinal) ? SettingValue(QueryOf(arguments)) : Project(QueryOf(arguments), Settings());
        }

        // What az reads, before the query is applied to it.
        private string Settings() => Fault switch
        {
            "settings-malformed" => "WARNING: not json",
            "settings-object" => "{}",
            "settings-nameless" => """[{"value":"prod"}]""",
            "settings-null" => """[{"name":"Other"}, null]""",
            "settings-blank" => """[{"name":"Other"}, {"name":""}]""",
            "settings-twice" => """[{"name":"Environment"}, {"name":"Environment"}]""",
            "settings-two-cases" => """[{"name":"Environment"}, {"name":"ENVIRONMENT"}]""",
            _ => JsonSerializer.Serialize((Environment is null ? ["Other"] : new[] { "Other", SettingName }).Select(name => new { name })),
        };

        /// <summary>
        /// Applies a query for the names the way JMESPath does: '[].name' drops every null,
        /// 'map(&amp;name, @)' keeps them. An answer that is no plain list of records passes unchanged.
        /// </summary>
        private static string Project(string query, string answer)
        {
            if (answer is not ['[', ..] || answer.Contains("\\ud800", StringComparison.Ordinal))
            {
                return query == "map(&name, @)" ? answer.Replace("{\"name\":\"\\ud800\"}", "\"\\ud800\"", StringComparison.Ordinal) : answer;
            }

            if (answer.Contains("\"name\":\"a\",\"name\":\"b\"", StringComparison.Ordinal))
            {
                return answer;
            }

            using var document = JsonDocument.Parse(answer);
            var names = document.RootElement.EnumerateArray()
                .Select(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("name", out var name) ? name.GetString() : null)
                .ToList();
            return query switch
            {
                "map(&name, @)" => JsonSerializer.Serialize(names),
                "[].name" => JsonSerializer.Serialize(names.Where(name => name is not null)),
                "[].{name:name}" => JsonSerializer.Serialize(names.Select(name => new { name })),
                _ => throw new InvalidOperationException($"The fake does not know the query '{query}'."),
            };
        }

        /// <summary>
        /// Applies the query for names and locations the way JMESPath does: '[].{..}' flattens nested
        /// lists and drops null records, 'map(&amp;{..}, @)' does neither. Anything without a field
        /// yields null for it.
        /// </summary>
        private static string ProjectResources(string query, string answer)
        {
            if (answer is not ['[', ..] || answer.Contains("\"name\":\"a\",\"name\":\"b\"", StringComparison.Ordinal))
            {
                return answer;
            }

            using var document = JsonDocument.Parse(answer);
            IEnumerable<JsonElement> records = document.RootElement.EnumerateArray();
            if (query.StartsWith("[]", StringComparison.Ordinal))
            {
                records = records
                    .SelectMany(e => e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().AsEnumerable() : [e])
                    .Where(e => e.ValueKind != JsonValueKind.Null);
            }

            static string Field(JsonElement record, string name) =>
                record.ValueKind == JsonValueKind.Object && record.TryGetProperty(name, out var value) ? value.GetRawText() : "null";
            return $"[{string.Join(',', records.Select(e => e.ValueKind == JsonValueKind.Null ? "null" : $$"""{"name":{{Field(e, "name")}},"location":{{Field(e, "location")}},"type":{{Field(e, "type")}}}"""))}]";
        }

        // JMESPath compares names with case, as az does.
        private string SettingValue(string query) => Fault switch
        {
            "settings-malformed" => "WARNING: not json",
            "settings-object" => "{}",
            "value-gone" => "[]",
            "value-null" => """[{"name":"Environment","value":null}]""",
            "value-twice" => """[{"name":"Environment","value":"prod"},{"name":"Environment","value":"dev"}]""",
            "value-of-another" => """[{"name":"Other","value":"dev"}]""",
            "value-nameless" => """[{"value":"prod"}]""",
            "value-duplicate-member" => """[{"name":"Environment","value":"prod","value":"dev"}]""",
            "value-undecodable" => """[{"name":"Environment","value":"\ud800"}]""",
            "value-blank" => """[{"name":"Environment","value":" "}]""",
            "value-reference" => """[{"name":"Environment","value":"@Microsoft.KeyVault(SecretUri=https://example.test/x)"}]""",
            _ => Environment is not null && query.StartsWith($"[?name=='{SettingName}']", StringComparison.Ordinal)
                ? JsonSerializer.Serialize(new[] { new { name = SettingName, value = Environment, slotSetting = false } })
                : "[]",
        };
    }
}
