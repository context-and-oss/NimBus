#pragma warning disable CA1707, CA2007

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Hardening part 1: the --monitor-* telemetry options, and the rule that an existing Application
/// Insights component keeps its workspace and an existing NimBus workspace keeps its retention.
/// </summary>
[TestClass]
public sealed class MonitorTelemetryTests
{
    private const string ResourceGroupId = RecordingAzureCliRunner.ResourceGroupIdPrefix + "rg-nimbus-dev";
    private const string NimBusWorkspaceId = ResourceGroupId + "/providers/Microsoft.OperationalInsights/workspaces/log-nimbus-dev";
    private const string ManagedWorkspaceId =
        "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/ai_ai-nimbus-dev-global-tracelog_1234_managed/providers/Microsoft.OperationalInsights/workspaces/managed-ai-nimbus-dev-global-tracelog-ws";
    private const string CustomerWorkspaceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-observability/providers/Microsoft.OperationalInsights/workspaces/law-shared";

    [TestMethod]
    [DataRow("off", (int)MonitorDiagnosticsLevel.Off)]
    [DataRow("Audit", (int)MonitorDiagnosticsLevel.Audit)]
    [DataRow(" all ", (int)MonitorDiagnosticsLevel.All)]
    public void ParseDiagnostics_AcceptsTheThreeLevels(string value, int expected)
    {
        Assert.AreEqual((MonitorDiagnosticsLevel)expected, MonitorSelection.ParseDiagnostics(value));
    }

    [TestMethod]
    public void Parse_LeavesUnsetOptionsNull()
    {
        Assert.AreEqual(MonitorDeployment.None, MonitorSelection.Parse(null, " ", null));
    }

    [TestMethod]
    [DataRow("verbose", "--monitor-diagnostics")]
    public void ParseDiagnostics_RejectsOtherValues(string value, string option)
    {
        var error = Assert.ThrowsExactly<CommandException>(() => MonitorSelection.ParseDiagnostics(value));

        Assert.Contains(option, error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("30", 30)]
    [DataRow("730", 730)]
    public void ParseRetentionDays_AcceptsThirtyToSevenHundredThirty(string value, int expected)
    {
        Assert.AreEqual(expected, MonitorSelection.ParseRetentionDays(value));
    }

    [TestMethod]
    [DataRow("29")]
    [DataRow("731")]
    [DataRow("a month")]
    public void ParseRetentionDays_RejectsOtherValues(string value)
    {
        Assert.ThrowsExactly<CommandException>(() => MonitorSelection.ParseRetentionDays(value));
    }

    [TestMethod]
    public void ParseWorkspaceId_AcceptsAWorkspaceResourceId()
    {
        Assert.AreEqual(CustomerWorkspaceId, MonitorSelection.ParseWorkspaceId(CustomerWorkspaceId + "/"));
    }

    [TestMethod]
    [DataRow("law-shared")]
    [DataRow("/subscriptions/1/resourceGroups/rg/providers/Microsoft.Insights/components/ai")]
    public void ParseWorkspaceId_RejectsAnythingElse(string value)
    {
        Assert.ThrowsExactly<CommandException>(() => MonitorSelection.ParseWorkspaceId(value));
    }

    [TestMethod]
    public async Task NewDeployment_PassesNoWorkspaceOverridesAndGrantsOnTheNimBusWorkspace()
    {
        var azureCli = new RecordingAzureCliRunner();

        await Deployer(azureCli).ApplyAsync(Options(), CancellationToken.None);

        var core = azureCli.Deployments[0].Arguments;
        Assert.DoesNotContain(a => a.StartsWith("appInsightsExists=", StringComparison.Ordinal), core);
        Assert.DoesNotContain(a => a.StartsWith("monitor", StringComparison.Ordinal), core);
        Assert.Contains($"appInsightsWorkspaceId={NimBusWorkspaceId}", azureCli.Deployments[1].Arguments);
    }

    [TestMethod]
    public async Task Options_ReachBothDeployments()
    {
        var azureCli = new RecordingAzureCliRunner();
        var monitor = new MonitorDeployment(MonitorDiagnosticsLevel.All, 90, CustomerWorkspaceId);

        await Deployer(azureCli).ApplyAsync(Options() with { Monitor = monitor }, CancellationToken.None);

        var core = azureCli.Deployments[0].Arguments;
        Assert.Contains("monitorDiagnostics=all", core);
        Assert.Contains("monitorRetentionDays=90", core);
        Assert.Contains($"monitorWorkspaceId={CustomerWorkspaceId}", core);
        var webApp = azureCli.Deployments[1].Arguments;
        Assert.Contains("monitorDiagnostics=all", webApp);
        Assert.Contains($"monitorWorkspaceId={CustomerWorkspaceId}", webApp);
        Assert.Contains($"appInsightsWorkspaceId={CustomerWorkspaceId}", webApp);
    }

    /// <summary>Telemetry never moves: an existing component keeps the (managed) workspace it has.</summary>
    [TestMethod]
    public async Task ExistingComponent_KeepsItsWorkspace()
    {
        var azureCli = Existing(componentWorkspace: ManagedWorkspaceId);

        await Deployer(azureCli).ApplyAsync(Options() with { Monitor = new MonitorDeployment(WorkspaceId: CustomerWorkspaceId) }, CancellationToken.None);

        var core = azureCli.Deployments[0].Arguments;
        Assert.Contains("appInsightsExists=true", core);
        Assert.Contains($"appInsightsWorkspaceId={ManagedWorkspaceId}", core);
        Assert.Contains($"appInsightsWorkspaceId={ManagedWorkspaceId}", azureCli.Deployments[1].Arguments);
    }

    /// <summary>A classic component is not attached to a workspace: that cannot be undone.</summary>
    [TestMethod]
    public async Task ExistingClassicComponent_StaysClassic()
    {
        var azureCli = Existing(componentWorkspace: string.Empty);

        await Deployer(azureCli).ApplyAsync(Options(), CancellationToken.None);

        Assert.Contains("appInsightsExists=true", azureCli.Deployments[0].Arguments);
        Assert.Contains("appInsightsWorkspaceId=", azureCli.Deployments[0].Arguments);
        Assert.DoesNotContain(a => a.StartsWith("appInsightsWorkspaceId=", StringComparison.Ordinal), azureCli.Deployments[1].Arguments);
    }

    [TestMethod]
    public async Task UnreadableComponent_StopsBeforeDeploying()
    {
        var azureCli = Existing(componentWorkspace: ManagedWorkspaceId);
        azureCli.FailWhen = arguments => arguments.Contains("Microsoft.Insights/components");

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => Deployer(azureCli).ApplyAsync(Options(), CancellationToken.None));

        Assert.Contains("ai-nimbus-dev-global-tracelog", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(azureCli.Deployments);
    }

    /// <summary>The template default (30 days) would delete older data in a workspace kept longer.</summary>
    [TestMethod]
    public async Task ExistingWorkspace_KeepsItsRetentionAndSku()
    {
        var azureCli = Existing(workspace: """{"retentionInDays":180,"sku":{"name":"CapacityReservation","capacityReservationLevel":100}}""");

        await Deployer(azureCli).ApplyAsync(Options(), CancellationToken.None);

        var core = azureCli.Deployments[0].Arguments;
        Assert.Contains("monitorRetentionDays=180", core);
        Assert.Contains("""logAnalyticsSku={"name":"CapacityReservation","capacityReservationLevel":100}""", core);
        Assert.Contains("logAnalyticsLocation=westeurope", core);
    }

    /// <summary>
    /// Regression: az prints JSON over several lines, and the sku went to the deployment as az
    /// printed it. On Windows az runs through cmd.exe, which ends the command at the first line
    /// break, so every run on an existing deployment failed with "Failed to parse string as JSON".
    /// </summary>
    [TestMethod]
    public async Task ExistingWorkspace_SkuPrintedOverSeveralLinesIsPassedOnOne()
    {
        const string asAzPrintsIt = """
            {
              "retentionInDays": 30,
              "sku": {
                "lastSkuUpdate": "2026-12-07T08:06:37.3102979Z",
                "name": "PerGB2018"
              }
            }
            """;
        var azureCli = Existing(workspace: asAzPrintsIt);

        await Deployer(azureCli).ApplyAsync(Options(), CancellationToken.None);

        var core = azureCli.Deployments[0].Arguments;
        Assert.Contains("""logAnalyticsSku={"lastSkuUpdate":"2026-12-07T08:06:37.3102979Z","name":"PerGB2018"}""", core);
        Assert.DoesNotContain(argument => argument.Contains('\n', StringComparison.Ordinal) || argument.Contains('\r', StringComparison.Ordinal), core);
    }

    [TestMethod]
    public async Task ExistingWorkspace_TakesAnExplicitRetention()
    {
        var azureCli = Existing(workspace: """{"retentionInDays":180,"sku":{"name":"PerGB2018"}}""");

        await Deployer(azureCli).ApplyAsync(Options() with { Monitor = new MonitorDeployment(RetentionDays: 60) }, CancellationToken.None);

        var core = azureCli.Deployments[0].Arguments;
        Assert.Contains("monitorRetentionDays=60", core);
        Assert.DoesNotContain("monitorRetentionDays=180", core);
    }

    [TestMethod]
    public async Task UnreadableWorkspace_StopsBeforeDeploying()
    {
        var azureCli = Existing(workspace: """{"retentionInDays":180}""");
        azureCli.FailWhen = arguments => arguments.Contains("Microsoft.OperationalInsights/workspaces");

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => Deployer(azureCli).ApplyAsync(Options(), CancellationToken.None));

        Assert.Contains("retention", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(azureCli.Deployments);
    }

    [TestMethod]
    public void Component_uses_the_GA_API_and_sets_a_workspace_only_when_given_one()
    {
        var component = SiteHardeningTests.Template("templates", "applicationInsights.bicep");

        Assert.Contains("'Microsoft.Insights/components@2020-02-02'", component, StringComparison.Ordinal);
        Assert.Contains("var workspaceProperties = empty(workspaceResourceId) ? {} : {", component, StringComparison.Ordinal);
        Assert.Contains("IngestionMode: 'LogAnalytics'", component, StringComparison.Ordinal);
        Assert.Contains("var componentWorkspaceId = appInsightsExists ? appInsightsWorkspaceId : effectiveWorkspaceId", SiteHardeningTests.Template("deploy.core.bicep"), StringComparison.Ordinal);
    }

    [TestMethod]
    public void Resolver_no_longer_gets_the_unused_GlobalTraceLogInstrKey()
    {
        Assert.DoesNotContain("GlobalTraceLogInstrKey", SiteHardeningTests.Template("deploy.core.bicep"), StringComparison.Ordinal);
    }

    [TestMethod]
    public void WebApp_no_longer_gets_the_instrumentation_key_setting()
    {
        var webApp = SiteHardeningTests.Template("deploy.webapp.bicep");

        Assert.DoesNotContain("APPINSIGHTS_INSTRUMENTATIONKEY", webApp, StringComparison.Ordinal);
        Assert.Contains("@description('Deprecated and ignored. The WebApp does not use the Application Insights instrumentation key.')", webApp, StringComparison.Ordinal);
    }

    [TestMethod]
    public void WebApp_gets_Log_Analytics_Reader_only_on_a_workspace_in_its_resource_group()
    {
        var roles = SiteHardeningTests.Template("templates", "roleAssignments.bicep");
        var webApp = SiteHardeningTests.Template("deploy.webapp.bicep");

        Assert.Contains("var logAnalyticsReaderRoleId = '73c42c96-874c-492b-b04d-ab87d138a893'", roles, StringComparison.Ordinal);
        Assert.Contains("toLower(componentWorkspaceSegments[4]) == toLower(resourceGroup().name)", webApp, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Workspace_supports_optional_fractional_daily_quota_without_overwriting_existing_caps()
    {
        var workspace = SiteHardeningTests.Template("templates", "logAnalyticsWorkspace.bicep");
        var core = SiteHardeningTests.Template("deploy.core.bicep");

        Assert.Contains("param dailyQuotaGb string = ''", workspace, StringComparison.Ordinal);
        Assert.Contains("var workspaceCappingProperties = empty(dailyQuotaGb) ? {} : {", workspace, StringComparison.Ordinal);
        Assert.Contains("dailyQuotaGb: json(dailyQuotaGb)", workspace, StringComparison.Ordinal);
        Assert.Contains("param monitorDailyQuotaGb string = ''", core, StringComparison.Ordinal);
        Assert.Contains("dailyQuotaGb: monitorDailyQuotaGb", core, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Component_supports_optional_ingestion_sampling_percentage()
    {
        var component = SiteHardeningTests.Template("templates", "applicationInsights.bicep");
        var core = SiteHardeningTests.Template("deploy.core.bicep");

        Assert.Contains("param samplingPercentage int = -1", component, StringComparison.Ordinal);
        Assert.Contains("var samplingProperties = samplingPercentage < 0 ? {} : {", component, StringComparison.Ordinal);
        Assert.Contains("SamplingPercentage: samplingPercentage", component, StringComparison.Ordinal);
        Assert.Contains("param monitorSamplingPercentage int = -1", core, StringComparison.Ordinal);
        Assert.Contains("samplingPercentage: monitorSamplingPercentage", core, StringComparison.Ordinal);
    }

    [TestMethod]
    public void WebApp_overrides_appsettings_Debug_log_level_and_quiets_noisy_categories()
    {
        var webApp = SiteHardeningTests.Template("deploy.webapp.bicep");

        Assert.Contains("param defaultLogLevel string = 'Information'", webApp, StringComparison.Ordinal);
        Assert.Contains("name: 'Logging__LogLevel__Default'", webApp, StringComparison.Ordinal);
        Assert.Contains("value: defaultLogLevel", webApp, StringComparison.Ordinal);
        Assert.Contains("name: 'Logging__LogLevel__Azure'", webApp, StringComparison.Ordinal);
        Assert.Contains("name: 'Logging__LogLevel__System.Net.Http.HttpClient'", webApp, StringComparison.Ordinal);
        Assert.Contains("name: 'Logging__LogLevel__Polly'", webApp, StringComparison.Ordinal);
    }

    private static InfrastructureDeployer Deployer(RecordingAzureCliRunner azureCli) =>
        new(new CommandContext(Path.GetTempPath()), azureCli);

    private static InfrastructureOptions Options() =>
        new("nimbus", "dev", "rg-nimbus-dev", ResourceNamePostFix: null, Location: null, WebAppVersion: "test", ResolverPlan: ResolverPlanChoice.FlexConsumption);

    /// <summary>A resource group holding the component and/or the NimBus workspace.</summary>
    private static RecordingAzureCliRunner Existing(string? componentWorkspace = null, string? workspace = null)
    {
        var resources = new List<string>();
        if (componentWorkspace is not null) resources.Add("""{"name":"ai-nimbus-dev-global-tracelog","location":"westeurope"}""");
        if (workspace is not null) resources.Add("""{"name":"log-nimbus-dev","location":"westeurope"}""");

        return new RecordingAzureCliRunner
        {
            Responder = arguments =>
                arguments.Contains("resource") && arguments.Contains("list") ? $"[{string.Join(',', resources)}]"
                : arguments.Contains("Microsoft.Insights/components") ? componentWorkspace
                : arguments.Contains("Microsoft.OperationalInsights/workspaces") ? workspace
                : null,
        };
    }
}
