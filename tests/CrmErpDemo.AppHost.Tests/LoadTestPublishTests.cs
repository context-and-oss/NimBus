#pragma warning disable CA1707, CA2007
extern alias AppHost;

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using LoadTestProfile = AppHost::CrmErpDemo.AppHost.LoadTestProfile;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// The load-test switch on <c>aspire deploy</c> (samples/CrmErpDemo/docs/load-testing.md, "Load testing on Azure"):
/// a load-test deployment in a resource group of its own. Without the switch the published
/// templates are the demo's; with it, each <c>LoadTest:*</c> deploy parameter reaches its resource.
/// </summary>
[TestClass]
public sealed class LoadTestPublishTests
{
    private const string FunctionsPrefix = "AzureFunctionsJobHost__extensions__serviceBus__";
    private static readonly string[] FunctionsApps = ["resolver", "erp-adapter", "dataplatform-adapter"];
    private static readonly string[] PinnedApps = ["crm-api", "erp-api", "nimbus-ops", "crm-adapter", "hub-nordic", "hub-dach", "hub-unrouted"];

    [TestMethod]
    public async Task Without_the_switch_the_deployment_is_the_demo()
    {
        await using var published = await Published.CreateAsync();

        foreach (var resource in published.Resources.OfType<IResourceWithEnvironment>())
        {
            var environment = await EnvironmentOf(published, resource.Name);
            var offending = environment.Keys.Where(key =>
                key.StartsWith("LoadTest__", StringComparison.Ordinal) ||
                key.StartsWith("Receiver__", StringComparison.Ordinal) ||
                (key.StartsWith("Outbox__", StringComparison.Ordinal)
                    && !(resource.Name is "erp-api" or "order-process" && key == "Outbox__PollingInterval")) ||
                key.StartsWith(FunctionsPrefix, StringComparison.Ordinal) ||
                key == "Environment").ToList();
            Assert.IsEmpty(offending, $"{resource.Name}: {string.Join(", ", offending)}");
        }

        Assert.AreEqual("00:00:10", (await EnvironmentOf(published, "erp-api"))["Outbox__PollingInterval"]);
        Assert.AreEqual("00:00:10", (await EnvironmentOf(published, "order-process"))["Outbox__PollingInterval"]);

        var serviceBus = published.Bicep<AzureServiceBusResource>();
        Assert.Contains("param sku string = 'Standard'", serviceBus);
        Assert.DoesNotContain("capacity", serviceBus);
        Assert.Contains("dailyQuotaGb: json('0.25')", published.Bicep<AzureApplicationInsightsResource>());
        Assert.Contains("dailyQuotaGb: json('0.1')", published.Template("aca"));
        Assert.AreEqual(4, CountOf(published.Bicep<AzureSqlServerResource>(), "name: 'Basic'"));

        // The order process manager runs as one replica, like the other session subscribers.
        Assert.Contains("minReplicas: 1", published.ContainerApp("order-process"));
        Assert.Contains("maxReplicas: 1", published.ContainerApp("order-process"));

        foreach (var app in PinnedApps)
        {
            var bicep = published.ContainerApp(app);
            Assert.Contains("minReplicas: 1", bicep, app);
            Assert.Contains("maxReplicas: 1", bicep, app);
            Assert.DoesNotContain("cpu:", bicep, app);
        }

        // The demo leaves the Functions apps to the platform: one replica at least, no ceiling of its own.
        foreach (var app in FunctionsApps)
        {
            var bicep = published.ContainerApp(app);
            Assert.Contains("kind: 'functionapp'", bicep, app);
            Assert.Contains("minReplicas: 1", bicep, app);
            Assert.DoesNotContain("maxReplicas", bicep, app);
            Assert.DoesNotContain("cpu:", bicep, app);
        }
    }

    [TestMethod]
    public async Task The_switch_alone_adds_the_load_test_settings_and_keeps_the_demos_shape()
    {
        await using var published = await Published.CreateAsync("--NIMBUS_LOADTEST=true");

        foreach (var api in new[] { "crm-api", "erp-api" })
        {
            var environment = await EnvironmentOf(published, api);
            Assert.AreEqual("true", environment["LoadTest__Enabled"], api);
            Assert.AreEqual("tuned", environment["LoadTest__Preset"], api);
            Assert.AreEqual("azure", environment["LoadTest__Broker"], api);
            var settings = (string)environment["LoadTest__Settings"];
            Assert.Contains("Resolver: sessions 64, idle 00:00:01, prefetch 0", settings);
            Assert.Contains("Databases: crm and erp Basic, nimbus Basic", settings);
            Assert.Contains("Resolver in Azure: replicas as shipped (scales by itself), size as shipped", settings);
            Assert.Contains("CrmApi in Azure: replicas 1, size as shipped", settings);
            Assert.Contains("Telemetry cap: 5 GB a day", settings);
        }

        // The pipeline path's two endpoints: the provisioner job creates them, nimbus-ops lists them.
        Assert.AreEqual("true", (await EnvironmentOf(published, "provisioner"))["LoadTest__Enabled"]);
        var nimbusOps = await EnvironmentOf(published, "nimbus-ops");
        Assert.AreEqual("CrmErpDemo.Contracts.LoadTest.CrmErpLoadTestPlatformConfiguration", nimbusOps["NimBus__PlatformType"]);
        Assert.AreEqual("loadtest", nimbusOps["Environment"]);

        foreach (var app in FunctionsApps)
            Assert.AreEqual("64", (await EnvironmentOf(published, app))[FunctionsPrefix + "maxConcurrentSessions"], app);
        Assert.AreEqual("64", (await EnvironmentOf(published, "crm-adapter"))["Receiver__MaxConcurrentSessions"]);
        Assert.AreEqual("250", (await EnvironmentOf(published, "erp-api"))["Outbox__BatchSize"]);
        Assert.AreEqual("false", (await EnvironmentOf(published, "partner-portal"))["PARTNER_PUBLISH_LEADS"]);

        Assert.Contains("param sku string = 'Standard'", published.Bicep<AzureServiceBusResource>());
        Assert.AreEqual(4, CountOf(published.Bicep<AzureSqlServerResource>(), "name: 'Basic'"));
        Assert.Contains("dailyQuotaGb: 5", published.Bicep<AzureApplicationInsightsResource>());
        Assert.Contains("maxReplicas: 1", published.ContainerApp("crm-adapter"));
        Assert.DoesNotContain("maxReplicas", published.ContainerApp("resolver"));
    }

    [TestMethod]
    public async Task The_shipped_preset_deploys_the_demos_receiver_settings()
    {
        await using var published = await Published.CreateAsync("--NIMBUS_LOADTEST=true", "--NIMBUS_LOADTEST_PRESET=shipped");

        foreach (var app in FunctionsApps.Concat(PinnedApps))
        {
            var environment = await EnvironmentOf(published, app);
            var tuned = environment.Keys.Where(key =>
                key.StartsWith("Receiver__", StringComparison.Ordinal) ||
                key.StartsWith("Outbox__", StringComparison.Ordinal) ||
                key.StartsWith(FunctionsPrefix, StringComparison.Ordinal)).ToList();
            Assert.IsEmpty(tuned, $"{app}: {string.Join(", ", tuned)}");
        }

        Assert.AreEqual("shipped", (await EnvironmentOf(published, "crm-api"))["LoadTest__Preset"]);
    }

    [TestMethod]
    public async Task Each_deploy_parameter_reaches_its_resource()
    {
        await using var published = await Published.CreateAsync(
            "--NIMBUS_LOADTEST=true",
            "--LoadTest:Sql:Sku=S3", "--LoadTest:Sql:NimbusSku=s4",
            "--LoadTest:Resolver:Replicas=2-4", "--LoadTest:Resolver:Cpu=2",
            "--LoadTest:ErpAdapter:Replicas=3",
            "--LoadTest:Hubs:Replicas=2",
            "--LoadTest:ErpApi:Cpu=1.5",
            "--LoadTest:Telemetry:DailyCapGb=2.5");

        // No parameter reaches the namespace: it is the demo's, on Standard.
        var serviceBus = published.Bicep<AzureServiceBusResource>();
        Assert.Contains("param sku string = 'Standard'", serviceBus);
        Assert.DoesNotContain("capacity", serviceBus);
        Assert.Contains("disableLocalAuth: true", serviceBus);

        var sql = published.Bicep<AzureSqlServerResource>();
        Assert.AreEqual(2, CountOf(sql, "name: 'S3'"), sql);
        Assert.AreEqual(1, CountOf(sql, "name: 'S4'"), sql);
        Assert.AreEqual(3, CountOf(sql, "tier: 'Standard'"), sql);
        Assert.Contains("name: 'S4'", Resource(sql, "nimbus"));
        // A load test places no orders, so the process manager's database stays on Basic.
        Assert.Contains("name: 'Basic'", Resource(sql, "orders"));

        Assert.Contains("dailyQuotaGb: json('2.5')", published.Bicep<AzureApplicationInsightsResource>());

        var resolver = published.ContainerApp("resolver");
        Assert.Contains("minReplicas: 2", resolver);
        Assert.Contains("maxReplicas: 4", resolver);
        Assert.Contains("cpu: 2", resolver);
        Assert.Contains("memory: '4Gi'", resolver);
        Assert.Contains("kind: 'functionapp'", resolver);

        var erpAdapter = published.ContainerApp("erp-adapter");
        Assert.Contains("minReplicas: 3", erpAdapter);
        Assert.Contains("maxReplicas: 3", erpAdapter);
        Assert.DoesNotContain("cpu:", erpAdapter);

        // A Functions app no parameter names stays as the demo deploys it.
        Assert.DoesNotContain("maxReplicas", published.ContainerApp("dataplatform-adapter"));

        foreach (var hub in new[] { "hub-nordic", "hub-dach", "hub-unrouted" })
        {
            Assert.Contains("minReplicas: 2", published.ContainerApp(hub), hub);
            Assert.Contains("maxReplicas: 2", published.ContainerApp(hub), hub);
        }

        var erpApi = published.ContainerApp("erp-api");
        Assert.Contains("cpu: json('1.5')", erpApi);
        Assert.Contains("memory: '3Gi'", erpApi);
        Assert.Contains("maxReplicas: 1", erpApi);
        Assert.DoesNotContain("cpu:", published.ContainerApp("crm-api"));

        var settings = (string)(await EnvironmentOf(published, "crm-api"))["LoadTest__Settings"];
        Assert.Contains("Databases: crm and erp S3, nimbus S4", settings);
        Assert.Contains("Resolver in Azure: replicas 2 to 4, size 2 vCPU, 4Gi", settings);
        Assert.Contains("Hubs in Azure: replicas 2, size as shipped", settings);
        Assert.Contains("ErpApi in Azure: replicas 1, size 1.5 vCPU, 3Gi", settings);
    }

    [TestMethod]
    public async Task One_size_for_every_app_is_overridden_per_app()
    {
        await using var published = await Published.CreateAsync(
            "--NIMBUS_LOADTEST=true", "--LoadTest:Apps:Cpu=1", "--LoadTest:Resolver:Cpu=2");

        foreach (var app in PinnedApps.Concat(["erp-adapter", "dataplatform-adapter"]))
        {
            Assert.Contains("cpu: 1", published.ContainerApp(app), app);
            Assert.Contains("memory: '2Gi'", published.ContainerApp(app), app);
        }

        Assert.Contains("cpu: 2", published.ContainerApp("resolver"));
        // A size alone does not pin a Functions app's replicas.
        Assert.DoesNotContain("maxReplicas", published.ContainerApp("resolver"));
    }

    [TestMethod]
    [DataRow("LoadTest:Sql:Sku", "S5")]
    [DataRow("LoadTest:Sql:Sku", "GP_S_Gen5_2")]
    [DataRow("LoadTest:Sql:NimbusSku", "huge")]
    [DataRow("LoadTest:CrmApi:Replicas", "2")]
    [DataRow("LoadTest:ErpApi:Replicas", "1")]
    [DataRow("LoadTest:NimbusOps:Replicas", "2")]
    [DataRow("LoadTest:Resolver:Replicas", "0")]
    [DataRow("LoadTest:Resolver:Replicas", "4-2")]
    [DataRow("LoadTest:Resolver:Replicas", "1-2-3")]
    [DataRow("LoadTest:Resolver:Replicas", "31")]
    [DataRow("LoadTest:Hubs:Replicas", "many")]
    [DataRow("LoadTest:Resolver:Cpu", "0.3")]
    [DataRow("LoadTest:Resolver:Cpu", "8")]
    [DataRow("LoadTest:Apps:Cpu", "0")]
    [DataRow("LoadTest:Apps:Cpu", "one")]
    [DataRow("LoadTest:Telemetry:DailyCapGb", "0")]
    [DataRow("LoadTest:Telemetry:DailyCapGb", "lots")]
    public void A_parameter_that_is_not_usable_fails_and_names_itself(string parameter, string value)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => Read((parameter, value)));

        StringAssert.Contains(exception.Message, parameter, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("Basic", "Basic")]
    [DataRow("S0", "Standard")]
    [DataRow("S12", "Standard")]
    [DataRow("P1", "Premium")]
    public void A_service_objective_maps_to_its_edition(string objective, string edition)
    {
        Assert.AreEqual(edition, LoadTestProfile.AzureSettings.SqlTier(objective));
    }

    private static LoadTestProfile.AzureSettings Read(params (string Key, string Value)[] values) =>
        LoadTestProfile.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(values.Append(("NIMBUS_LOADTEST", "true")).Select(v => new KeyValuePair<string, string?>(v.Item1, v.Item2)))
            .Build())!.Azure;

    private static int CountOf(string text, string value) => text.Split(value).Length - 1;

    // The declaration of one resource in a template, up to the next one.
    private static string Resource(string bicep, string identifier)
    {
        var start = bicep.IndexOf($"resource {identifier} ", StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start, $"No resource '{identifier}' in the template.");
        var end = bicep.IndexOf("\nresource ", start + 1, StringComparison.Ordinal);
        return end < 0 ? bicep[start..] : bicep[start..end];
    }

    private static async Task<Dictionary<string, object>> EnvironmentOf(Published published, string resourceName)
    {
        var resource = published.Resources.OfType<IResourceWithEnvironment>().Single(r => r.Name == resourceName);
        var context = new EnvironmentCallbackContext(published.ExecutionContext, resource);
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

    /// <summary>
    /// The AppHost published as <c>aspire publish</c> does it: the publish pipeline runs and writes
    /// every template to a directory. Nothing in it reaches Azure, Docker or the network.
    /// </summary>
    private sealed class Published : IAsyncDisposable
    {
        private readonly IDistributedApplicationTestingBuilder _builder;
        private readonly DistributedApplication _app;
        private readonly string _directory;

        private Published(IDistributedApplicationTestingBuilder builder, DistributedApplication app, string directory)
        {
            _builder = builder;
            _app = app;
            _directory = directory;
        }

        public IResourceCollection Resources => _builder.Resources;

        public DistributedApplicationExecutionContext ExecutionContext => _builder.ExecutionContext;

        public static async Task<Published> CreateAsync(params string[] args)
        {
            var directory = Directory.CreateTempSubdirectory("crmerp-publish-").FullName;
            var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            [
                "--operation", "publish", "--step", "publish", "--output-path", directory,
                "--Parameters:ops-admin-email=admin@example.com", "--Parameters:ops-admin-password=Placeholder!Pass123",
                .. args,
            ]);
            var app = await builder.BuildAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await app.RunAsync(timeout.Token);
            Assert.IsTrue(File.Exists(Path.Combine(directory, "main.bicep")), "The publish pipeline wrote no main.bicep.");
            return new Published(builder, app, directory);
        }

        /// <summary>The template of an Azure resource by its Aspire name, such as <c>sql</c>.</summary>
        public string Template(string name) => File.ReadAllText(Path.Combine(_directory, name, name + ".bicep"));

        public string Bicep<T>() where T : AzureBicepResource => Template(Resources.OfType<T>().Single().Name);

        /// <summary>The Container Apps template of an app or job.</summary>
        public string ContainerApp(string name) => Template(name);

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            await _builder.DisposeAsync();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
