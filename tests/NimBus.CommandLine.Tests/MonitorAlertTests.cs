#pragma warning disable CA1707, CA2007

using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>Hardening part 2: the --monitor-* platform alert options and the template defaults behind them.</summary>
[TestClass]
public sealed class MonitorAlertTests
{
    private const string ActionGroupId = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-ops/providers/Microsoft.Insights/actionGroups/ag-oncall";

    [TestMethod]
    [DataRow("on", true)]
    [DataRow("OFF", false)]
    public void ParseAlerts_AcceptsOnAndOff(string value, bool expected)
    {
        Assert.AreEqual(expected, MonitorSelection.ParseAlerts(value));
    }

    [TestMethod]
    public void ParseAlerts_LeavesTheEnvironmentDefaultWhenUnset()
    {
        Assert.IsNull(MonitorSelection.ParseAlerts(null));
        Assert.ThrowsExactly<CommandException>(() => MonitorSelection.ParseAlerts("yes"));
    }

    [TestMethod]
    public void ParseActionGroupId_AcceptsOnlyAnActionGroupResourceId()
    {
        Assert.AreEqual(ActionGroupId, MonitorSelection.ParseActionGroupId(ActionGroupId));
        Assert.ThrowsExactly<CommandException>(() => MonitorSelection.ParseActionGroupId("ag-oncall"));
    }

    [TestMethod]
    public void ParseAlertEmail_AcceptsOneAddress()
    {
        Assert.AreEqual("ops@example.com", MonitorSelection.ParseAlertEmail(" ops@example.com "));
        Assert.ThrowsExactly<CommandException>(() => MonitorSelection.ParseAlertEmail("ops@example.com, dev@example.com"));
        Assert.ThrowsExactly<CommandException>(() => MonitorSelection.ParseAlertEmail("Ops <ops@example.com>"));
    }

    [TestMethod]
    public void ParseAlertThresholds_CollectsOverrides()
    {
        var thresholds = MonitorSelection.ParseAlertThresholds(["resolverBacklog=5000", " sqlDtuPercent = 70 ", "resolverSilentMinutes=30"]);

        Assert.IsNotNull(thresholds);
        Assert.AreEqual(5000, thresholds["resolverBacklog"]);
        Assert.AreEqual(70, thresholds["sqlDtuPercent"]);
        Assert.AreEqual(30, thresholds["resolverSilentMinutes"]);
        Assert.IsNull(MonitorSelection.ParseAlertThresholds([]));
    }

    [TestMethod]
    [DataRow("backlog=10")]
    [DataRow("resolverBacklog")]
    [DataRow("resolverBacklog=-1")]
    [DataRow("resolverBacklog=lots")]
    [DataRow("resolverSilentMinutes=20")]
    public void ParseAlertThresholds_RejectsUnknownNamesAndBadValues(string value)
    {
        var error = Assert.ThrowsExactly<CommandException>(() => MonitorSelection.ParseAlertThresholds([value]));

        Assert.Contains("--monitor-alert-threshold", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task AlertOptions_ReachBothDeployments()
    {
        var azureCli = new RecordingAzureCliRunner();
        var monitor = new MonitorDeployment(
            Alerts: true,
            ActionGroupId: ActionGroupId,
            AlertEmail: "ops@example.com",
            AlertThresholds: new Dictionary<string, int> { ["resolverBacklog"] = 5000 });

        await new InfrastructureDeployer(new CommandContext(Path.GetTempPath()), azureCli).ApplyAsync(
            new InfrastructureOptions("nimbus", "dev", "rg-nimbus-dev", null, null, "test", ResolverPlan: ResolverPlanChoice.FlexConsumption, Monitor: monitor),
            CancellationToken.None);

        foreach (var deployment in azureCli.Deployments)
        {
            Assert.Contains("monitorAlerts=on", deployment.Arguments);
            Assert.Contains($"monitorActionGroupId={ActionGroupId}", deployment.Arguments);
            Assert.Contains("monitorAlertEmail=ops@example.com", deployment.Arguments);
            Assert.Contains("""monitorAlertThresholds={"resolverBacklog":5000}""", deployment.Arguments);
        }
    }

    [TestMethod]
    public async Task Without_options_the_template_decides()
    {
        var azureCli = new RecordingAzureCliRunner();

        await new InfrastructureDeployer(new CommandContext(Path.GetTempPath()), azureCli).ApplyAsync(
            new InfrastructureOptions("nimbus", "prod", "rg-nimbus-prod", null, null, "test", ResolverPlan: ResolverPlanChoice.FlexConsumption),
            CancellationToken.None);

        foreach (var deployment in azureCli.Deployments)
        {
            Assert.DoesNotContain(a => a.StartsWith("monitorAlert", StringComparison.Ordinal) || a.StartsWith("monitorActionGroup", StringComparison.Ordinal), deployment.Arguments);
        }
    }

    /// <summary>The CLI validates threshold names against its own list; it must match the template's.</summary>
    [TestMethod]
    public void Cli_threshold_defaults_match_the_template_defaults()
    {
        var bicep = SiteHardeningTests.Template("templates", "monitorThresholds.bicep");
        var block = Regex.Match(bicep, @"var defaultMonitorAlertThresholds = \{(?<body>.*?)\n\}", RegexOptions.Singleline);
        Assert.IsTrue(block.Success, "monitorThresholds.bicep has no defaultMonitorAlertThresholds.");

        var template = Regex.Matches(block.Groups["body"].Value, @"^\s+(?<name>\w+):\s*(?<value>\d+)", RegexOptions.Multiline)
            .ToDictionary(m => m.Groups["name"].Value, m => int.Parse(m.Groups["value"].Value, System.Globalization.CultureInfo.InvariantCulture), StringComparer.Ordinal);

        CollectionAssert.AreEquivalent(template.ToList(), MonitorSelection.DefaultAlertThresholds.ToList());
    }

    [TestMethod]
    public void Both_entry_templates_share_the_defaults_and_default_alerts_on_outside_dev()
    {
        foreach (var entry in new[] { SiteHardeningTests.Template("deploy.core.bicep"), SiteHardeningTests.Template("deploy.webapp.bicep") })
        {
            Assert.Contains("import { defaultMonitorAlertThresholds } from 'templates/monitorThresholds.bicep'", entry, StringComparison.Ordinal);
            Assert.Contains("var alertsEnabled = monitorAlerts == 'on' || (empty(monitorAlerts) && !isDevelopmentEnvironment)", entry, StringComparison.Ordinal);
            Assert.Contains("fail('Unknown monitorAlertThresholds key(s)", entry, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public void Resolver_alerts_watch_the_resolver_entity()
    {
        Assert.Contains("resolverEntityName: resolverId", SiteHardeningTests.Template("deploy.core.bicep"), StringComparison.Ordinal);
        Assert.AreEqual("Resolver", NimBus.Core.Messages.Constants.ResolverId);
    }

    [TestMethod]
    public void The_cli_package_carries_the_workbook_the_template_loads()
    {
        var context = new CommandContext(null);
        var workbook = Path.Combine(context.DeployDirectory, "workbooks", "nimbus-overview.workbook.json");

        Assert.IsTrue(File.Exists(workbook), $"{workbook} was not extracted; templates/workbook.bicep loads it at compile time.");
        Assert.Contains("loadTextContent('../../workbooks/nimbus-overview.workbook.json')", SiteHardeningTests.Template("templates", "workbook.bicep"), StringComparison.Ordinal);
    }
}
