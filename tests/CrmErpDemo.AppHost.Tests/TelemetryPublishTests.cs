#pragma warning disable CA1707, CA2007
extern alias AppHost;

using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Azure.AppContainers;
using Aspire.Hosting.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// Telemetry in the Azure deployment: every .NET service exports to one Application Insights
/// resource, nimbus-ops can query it for its event log view, and no service logs the per-poll
/// chatter of the Azure SDK, HttpClient or Polly.
/// </summary>
[TestClass]
public sealed class TelemetryPublishTests
{
    // The services that log through Microsoft.Extensions.Logging (NimBus.ServiceDefaults or the
    // WebApp's own Application Insights registration). partner-portal and the provisioner job
    // write to the console only.
    private static readonly string[] Services =
    [
        "nimbus-ops", "resolver",
        "crm-api", "crm-adapter",
        "erp-api", "erp-adapter",
        "dataplatform-adapter", "agent-zone", "enrichment-agent",
        "hub-nordic", "hub-dach", "hub-unrouted",
    ];

    private static readonly string[] NoisyCategories = ["Azure", "System.Net.Http.HttpClient", "Polly"];

    [TestMethod]
    public async Task Publish_sends_every_service_to_Application_Insights()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish"]);
        var appInsights = builder.Resources.OfType<AzureApplicationInsightsResource>().Single();

        foreach (var service in Services)
        {
            var environment = await EnvironmentOf(builder, service);
            Assert.IsTrue(
                environment.TryGetValue("APPLICATIONINSIGHTS_CONNECTION_STRING", out var connectionString),
                $"{service} has no Application Insights connection string.");
            Assert.AreSame(appInsights, ((ConnectionStringReference)connectionString).Resource, $"{service} points at another resource.");
        }
    }

    [TestMethod]
    public async Task Publish_lets_nimbus_ops_query_Application_Insights()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish"]);
        var appInsights = builder.Resources.OfType<AzureApplicationInsightsResource>().Single();

        var environment = await EnvironmentOf(builder, "nimbus-ops");

        var applicationId = (BicepOutputReference)environment["AppInsights__ApplicationId"];
        Assert.AreSame(appInsights, applicationId.Resource);
        Assert.AreEqual("appId", applicationId.Name);
        Assert.Contains("output appId string = ", appInsights.GetBicepTemplateString());
        // Reader on the component: the query API takes the managed identity's Entra token.
        var nimbusOps = builder.Resources.Single(r => r.Name == "nimbus-ops");
        var roles = nimbusOps.Annotations.OfType<RoleAssignmentAnnotation>().Single(a => a.Target == appInsights);
        Assert.AreEqual("acdd72a7-3385-48ef-bd42-f606fba81ae7", roles.Roles.Single().Id);
    }

    [TestMethod]
    public async Task Publish_leaves_the_Aspire_dashboard_out_of_the_environment()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish"]);

        var environment = builder.Resources.OfType<AzureContainerAppEnvironmentResource>().Single();

        // Application Insights is the deployed telemetry backend; nothing exports OTLP to the dashboard.
        Assert.DoesNotContain("AspireDashboard", environment.GetBicepTemplateString());
    }

    [TestMethod]
    public async Task A_local_run_provisions_no_Application_Insights()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>();

        Assert.IsEmpty(builder.Resources.OfType<AzureApplicationInsightsResource>());
    }

    [TestMethod]
    [DataRow("nimbus-ops")]
    [DataRow("resolver")]
    public async Task The_shared_NimBus_services_skip_the_noisy_categories(string service)
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish"]);

        var environment = await EnvironmentOf(builder, service);

        foreach (var category in NoisyCategories)
        {
            Assert.AreEqual("Warning", environment[$"Logging__LogLevel__{category}"], $"{service}: {category}");
        }
    }

    [TestMethod]
    public async Task Nimbus_ops_logs_at_Information_not_Debug()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish"]);

        var environment = await EnvironmentOf(builder, "nimbus-ops");

        // The WebApp's appsettings.json defaults to Debug: every agent poll then logs its sign-in.
        Assert.AreEqual("Information", environment["Logging__LogLevel__Default"]);
        Assert.AreEqual("Warning", environment["Logging__LogLevel__ModelContextProtocol"]);
    }

    [TestMethod]
    public async Task Publish_sets_OTEL_SERVICE_NAME_on_nimbus_ops()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish"]);

        var environment = await EnvironmentOf(builder, "nimbus-ops");

        Assert.AreEqual("nimbus-ops", environment["OTEL_SERVICE_NAME"]);
    }

    [TestMethod]
    public async Task Publish_slows_erp_api_outbox_polling_in_demo_mode()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish"]);

        var environment = await EnvironmentOf(builder, "erp-api");

        Assert.AreEqual("00:00:10", environment["Outbox__PollingInterval"]);
    }

    [TestMethod]
    [DataRow("resolver")]
    [DataRow("erp-adapter")]
    [DataRow("dataplatform-adapter")]
    public async Task The_Functions_hosts_skip_the_per_invocation_lines(string service)
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish"]);

        var environment = await EnvironmentOf(builder, service);

        Assert.AreEqual("Warning", environment["AzureFunctionsJobHost__logging__logLevel__Function"]);
    }

    [TestMethod]
    [DataRow("Crm.Adapter")]
    [DataRow("Crm.Api")]
    [DataRow("Erp.Api")]
    [DataRow("EnrichmentAgent")]
    [DataRow("CrmErpDemo.AgentZone")]
    [DataRow("RegionalHub")]
    public void The_sample_service_skips_the_noisy_categories(string project)
    {
        var path = Path.Combine(SamplesDirectory(), project, "appsettings.json");
        Assert.IsTrue(File.Exists(path), path);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var levels = document.RootElement.GetProperty("Logging").GetProperty("LogLevel");

        foreach (var category in NoisyCategories)
        {
            Assert.AreEqual("Warning", levels.GetProperty(category).GetString(), $"{project}: {category}");
        }
    }

    private static string SamplesDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var samples = Path.Combine(directory.FullName, "samples", "CrmErpDemo");
            if (Directory.Exists(samples))
                return samples;
        }

        throw new InvalidOperationException("samples/CrmErpDemo not found above " + AppContext.BaseDirectory);
    }

    private static async Task<Dictionary<string, object>> EnvironmentOf(IDistributedApplicationTestingBuilder builder, string resourceName)
    {
        var resource = builder.Resources.OfType<IResourceWithEnvironment>().Single(r => r.Name == resourceName);
        var context = new EnvironmentCallbackContext(builder.ExecutionContext, resource);
        foreach (var annotation in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            try
            {
                await annotation.Callback(context);
            }
            catch (InvalidOperationException)
            {
                // Callbacks that need a running app are irrelevant here.
            }
        }

        return context.EnvironmentVariables;
    }
}
