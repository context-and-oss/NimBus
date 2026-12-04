#pragma warning disable CA1707, CA2007
extern alias AppHost;

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using LoadTestProfile = AppHost::CrmErpDemo.AppHost.LoadTestProfile;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// The AppHost's load-test switch (NIMBUS_LOADTEST, plan Decision 6). Off, no resource gets a
/// load-test setting, which keeps the Playwright e2e suite's demo exactly as it was.
/// </summary>
[TestClass]
public sealed class LoadTestSwitchTests
{
    private const string FunctionsPrefix = "AzureFunctionsJobHost__extensions__serviceBus__";
    private static readonly string[] FunctionsHosts = ["erp-adapter", "dataplatform-adapter", "resolver"];
    private static readonly string[] WorkerHosts = ["crm-adapter", "hub-nordic", "hub-dach", "hub-unrouted"];

    [TestMethod]
    public async Task Switch_off_gives_no_resource_a_load_test_setting()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>();

        foreach (var resource in builder.Resources.OfType<IResourceWithEnvironment>())
        {
            var environment = await EnvironmentOf(builder, resource.Name);
            var offending = environment.Keys.Where(key =>
                key.StartsWith("LoadTest__", StringComparison.Ordinal) ||
                key.StartsWith("Receiver__", StringComparison.Ordinal) ||
                key.StartsWith("Outbox__", StringComparison.Ordinal) ||
                key.StartsWith(FunctionsPrefix, StringComparison.Ordinal) ||
                key == "NIMBUS_SBEMULATOR_MAX_STORED_BYTES").ToList();
            Assert.IsEmpty(offending, $"{resource.Name}: {string.Join(", ", offending)}");
        }

        Assert.IsNull(EmulatorPort(builder), "The emulator keeps its dynamic port.");
        Assert.IsFalse((await EnvironmentOf(builder, "partner-portal")).ContainsKey("PARTNER_PUBLISH_LEADS"));
    }

    [TestMethod]
    public async Task Tuned_preset_reaches_every_receiver_and_the_outbox()
    {
        await using var builder = await CreateAsync("--NIMBUS_LOADTEST=true");

        foreach (var host in FunctionsHosts)
        {
            var environment = await EnvironmentOf(builder, host);
            Assert.AreEqual("64", environment[FunctionsPrefix + "maxConcurrentSessions"], host);
            Assert.AreEqual("00:00:01", environment[FunctionsPrefix + "sessionIdleTimeout"], host);
            Assert.AreEqual("0", environment[FunctionsPrefix + "prefetchCount"], host);
        }

        foreach (var host in WorkerHosts)
        {
            var environment = await EnvironmentOf(builder, host);
            Assert.AreEqual("64", environment["Receiver__MaxConcurrentSessions"], host);
            Assert.AreEqual("00:00:01", environment["Receiver__SessionIdleTimeout"], host);
            Assert.AreEqual("0", environment["Receiver__PrefetchCount"], host);
        }

        var erpApi = await EnvironmentOf(builder, "erp-api");
        Assert.AreEqual("250", erpApi["Outbox__BatchSize"]);
        Assert.IsFalse(erpApi.ContainsKey("Outbox__PollingInterval"), "The preset keeps the 1 s poll.");
        Assert.AreEqual("tuned", erpApi["LoadTest__Preset"]);
    }

    [TestMethod]
    public async Task Shipped_preset_maps_the_routes_but_changes_no_receiver()
    {
        await using var builder = await CreateAsync("--NIMBUS_LOADTEST=true", "--NIMBUS_LOADTEST_PRESET=shipped");

        foreach (var host in FunctionsHosts.Concat(WorkerHosts).Append("erp-api"))
        {
            var environment = await EnvironmentOf(builder, host);
            Assert.IsFalse(
                environment.Keys.Any(key => key.StartsWith(FunctionsPrefix, StringComparison.Ordinal) ||
                    key.StartsWith("Receiver__", StringComparison.Ordinal) ||
                    key.StartsWith("Outbox__", StringComparison.Ordinal)),
                host);
        }

        foreach (var api in new[] { "crm-api", "erp-api" })
        {
            var environment = await EnvironmentOf(builder, api);
            Assert.AreEqual("true", environment["LoadTest__Enabled"], api);
            Assert.AreEqual("shipped", environment["LoadTest__Preset"], api);
            Assert.AreEqual("emulator", environment["LoadTest__Broker"], api);
            Assert.AreEqual("sqlserver", environment["LoadTest__StoreProvider"], api);
            StringAssert.Contains((string)environment["LoadTest__Settings"], "Resolver: as shipped", StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [DataRow("shipped")]
    [DataRow("tuned")]
    public async Task Either_preset_turns_partner_leads_off_and_pins_the_emulator(string preset)
    {
        await using var builder = await CreateAsync("--NIMBUS_LOADTEST=true", $"--NIMBUS_LOADTEST_PRESET={preset}");

        Assert.AreEqual("false", (await EnvironmentOf(builder, "partner-portal"))["PARTNER_PUBLISH_LEADS"]);
        Assert.AreEqual("false", (await EnvironmentOf(builder, "crm-api"))["PARTNER_PUBLISH_LEADS"]);
        Assert.AreEqual(LoadTestProfile.DefaultEmulatorPort, EmulatorPort(builder));
        Assert.AreEqual(
            LoadTestProfile.EmulatorMaxStoredBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            (await EnvironmentOf(builder, "servicebus-emulator"))["NIMBUS_SBEMULATOR_MAX_STORED_BYTES"]);
    }

    [TestMethod]
    [DataRow("shipped")]
    [DataRow("tuned")]
    public async Task Either_preset_selects_the_load_test_catalog(string preset)
    {
        await using var builder = await CreateAsync("--NIMBUS_LOADTEST=true", $"--NIMBUS_LOADTEST_PRESET={preset}");

        Assert.AreEqual("true", (await EnvironmentOf(builder, "provisioner"))["LoadTest__Enabled"]);
        Assert.AreEqual(
            typeof(global::CrmErpDemo.Contracts.LoadTest.CrmErpLoadTestPlatformConfiguration).FullName,
            (await EnvironmentOf(builder, "nimbus-ops"))["NimBus__PlatformType"]);
    }

    [TestMethod]
    public async Task Switch_off_keeps_the_demo_catalog()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>();

        Assert.AreEqual(
            typeof(global::CrmErpDemo.Contracts.CrmErpPlatformConfiguration).FullName,
            (await EnvironmentOf(builder, "nimbus-ops"))["NimBus__PlatformType"]);
    }

    [TestMethod]
    public async Task Individual_overrides_apply_on_top_of_the_preset()
    {
        await using var builder = await CreateAsync(
            "--NIMBUS_LOADTEST=true",
            "--LoadTest:Receivers:PrefetchCount=20",
            "--LoadTest:Resolver:MaxConcurrentSessions=128",
            "--LoadTest:Hubs:SessionIdleTimeout=00:00:02",
            "--LoadTest:Outbox:PollingInterval=00:00:00.250");

        var resolver = await EnvironmentOf(builder, "resolver");
        Assert.AreEqual("128", resolver[FunctionsPrefix + "maxConcurrentSessions"]);
        Assert.AreEqual("20", resolver[FunctionsPrefix + "prefetchCount"]);

        var erpAdapter = await EnvironmentOf(builder, "erp-adapter");
        Assert.AreEqual("64", erpAdapter[FunctionsPrefix + "maxConcurrentSessions"]);
        Assert.AreEqual("20", erpAdapter[FunctionsPrefix + "prefetchCount"]);

        Assert.AreEqual("00:00:02", (await EnvironmentOf(builder, "hub-dach"))["Receiver__SessionIdleTimeout"]);
        Assert.AreEqual("00:00:01", (await EnvironmentOf(builder, "crm-adapter"))["Receiver__SessionIdleTimeout"]);

        var erpApi = await EnvironmentOf(builder, "erp-api");
        Assert.AreEqual("00:00:00.2500000", erpApi["Outbox__PollingInterval"]);
        Assert.AreEqual("250", erpApi["Outbox__BatchSize"]);
    }

    [TestMethod]
    public async Task Switch_and_the_E2E_profile_together_fail()
    {
        var exception = await CatchAsync(() => CreateAsync(
            "--NIMBUS_LOADTEST=true", "--E2E:Enabled=true", $"--E2E:Key={new string('x', 32)}"));

        StringAssert.Contains(MessageChain(exception), "E2E:Enabled", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Azure_parameters_change_nothing_in_a_local_run()
    {
        await using var builder = await CreateAsync(
            "--NIMBUS_LOADTEST=true", "--LoadTest:Sql:Sku=S3", "--LoadTest:Resolver:Replicas=4", "--LoadTest:Apps:Cpu=1");

        var crmApi = await EnvironmentOf(builder, "crm-api");
        Assert.AreEqual("emulator", crmApi["LoadTest__Broker"]);
        Assert.DoesNotContain("Databases:", (string)crmApi["LoadTest__Settings"]);
        Assert.IsFalse((await EnvironmentOf(builder, "nimbus-ops")).ContainsKey("Environment"));
    }

    [TestMethod]
    public void An_unknown_preset_fails()
    {
        var configuration = Configuration(("NIMBUS_LOADTEST", "true"), ("NIMBUS_LOADTEST_PRESET", "fast"));

        var exception = Assert.Throws<InvalidOperationException>(() => LoadTestProfile.Read(configuration));

        StringAssert.Contains(exception.Message, "fast", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("false")]
    [DataRow("1")]
    public void Anything_but_true_leaves_the_switch_off(string? value)
    {
        Assert.IsNull(LoadTestProfile.Read(Configuration(("NIMBUS_LOADTEST", value))));
    }

    [TestMethod]
    public void Describe_names_every_host_and_the_outbox()
    {
        var profile = LoadTestProfile.Read(Configuration(("NIMBUS_LOADTEST", "true")))!;

        var description = profile.Describe();

        foreach (var host in LoadTestProfile.Hosts)
            StringAssert.Contains(description, $"{host}: sessions 64, idle 00:00:01, prefetch 0", StringComparison.Ordinal);
        StringAssert.Contains(description, "Outbox: batch 250, poll as shipped", StringComparison.Ordinal);
    }

    private static Task<IDistributedApplicationTestingBuilder> CreateAsync(params string[] args) =>
        DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(args);

    private static IConfiguration Configuration(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    private static int? EmulatorPort(IDistributedApplicationTestingBuilder builder) =>
        builder.Resources.OfType<IResourceWithEndpoints>()
            .Single(r => r.Name == "servicebus-emulator")
            .Annotations.OfType<EndpointAnnotation>()
            .Single(e => e.Name == "tcp")
            .Port;

    private static async Task<Exception> CatchAsync(Func<Task<IDistributedApplicationTestingBuilder>> create)
    {
        try
        {
            await using var builder = await create();
        }
        catch (Exception exception)
        {
            return exception;
        }

        Assert.Fail("Expected the AppHost to refuse to start.");
        return null!;
    }

    private static string MessageChain(Exception exception)
    {
        var messages = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
            messages.Add(current.Message);
        return string.Join(" | ", messages);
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
