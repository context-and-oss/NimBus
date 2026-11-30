#pragma warning disable CA1707, CA2007

using System.Net;
using System.Text;
using System.Text.Json;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Injection;
using CrmErpDemo.LoadTest.Observation;
using CrmErpDemo.LoadTest.Scenarios;
using CrmErpDemo.LoadTest.Targets;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.LoadTest.Tests;

[TestClass]
public sealed class ProductionGuardTests
{
    [TestMethod]
    [DataRow("prod")]
    [DataRow("Production")]
    [DataRow(" PRD ")]
    [DataRow("live")]
    public void Production_names_are_refused(string environment)
    {
        Assert.IsTrue(ProductionGuard.IsProductionName(environment));
        var exception = Assert.Throws<LoadTestException>(() => ProductionGuard.EnsureNotProduction(environment));
        StringAssert.Contains(exception.Message, "production", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("dev")]
    [DataRow("loadtest")]
    [DataRow("preprod")]
    public void Other_environments_are_allowed(string? environment)
    {
        Assert.IsFalse(ProductionGuard.IsProductionName(environment));
        ProductionGuard.EnsureNotProduction(environment);
    }
}

[TestClass]
public sealed class TargetProfileTests
{
    [TestMethod]
    public void The_local_profile_uses_the_AppHost_pinned_ports()
    {
        var profile = TargetProfile.Resolve("local", new ConfigurationBuilder().Build());

        Assert.AreEqual(new Uri("http://localhost:5080"), profile.CrmApi);
        Assert.AreEqual(new Uri("http://localhost:5090"), profile.ErpApi);
        Assert.AreEqual(new Uri("http://localhost:18080"), profile.NimbusOps);
        StringAssert.Contains(profile.ServiceBusConnectionString!, "sb://localhost:17672", StringComparison.Ordinal);
        Assert.IsTrue(profile.IsEmulator);
    }

    [TestMethod]
    public void The_azure_profile_names_every_missing_value()
    {
        var exception = Assert.Throws<LoadTestException>(() => TargetProfile.Resolve("azure", new ConfigurationBuilder().Build()));

        foreach (var key in new[] { "CrmApiUrl", "ErpApiUrl", "NimbusOpsUrl", "ServiceKey", "DashboardToken", "ServiceBusNamespace" })
            StringAssert.Contains(exception.Message, key, StringComparison.Ordinal);
    }

    [TestMethod]
    public void The_azure_profile_reads_its_settings_and_signs_in_to_the_namespace()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LoadTest:Profiles:azure:CrmApiUrl"] = "https://crm.example.test",
            ["LoadTest:Profiles:azure:ErpApiUrl"] = "https://erp.example.test",
            ["LoadTest:Profiles:azure:NimbusOpsUrl"] = "https://ops.example.test",
            ["LoadTest:Profiles:azure:ServiceBusNamespace"] = "demo.servicebus.windows.net",
            ["LoadTest:Profiles:azure:ServiceKey"] = "key",
            ["LoadTest:Profiles:azure:DashboardToken"] = "token",
        }).Build();

        var profile = TargetProfile.Resolve("azure", configuration);

        Assert.AreEqual("demo.servicebus.windows.net", profile.ServiceBusNamespace);
        Assert.IsNull(profile.ServiceBusConnectionString);
        Assert.IsFalse(profile.IsEmulator);
    }

    [TestMethod]
    public void An_unknown_profile_or_a_bad_url_is_refused()
    {
        Assert.Throws<LoadTestException>(() => TargetProfile.Resolve("staging", new ConfigurationBuilder().Build()));
        var bad = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["LoadTest:Profiles:local:CrmApiUrl"] = "localhost:5080" }).Build();
        Assert.Throws<LoadTestException>(() => TargetProfile.Resolve("local", bad));
    }
}

[TestClass]
public sealed class ScenarioTests
{
    private static readonly ScenarioOptions Defaults = new(null, null, null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1), 500);

    [TestMethod]
    public void Smoke_is_one_per_second_for_a_minute()
    {
        var schedule = ScenarioCatalog.Build("smoke", Defaults);

        Assert.AreEqual(60, schedule.TotalRequests);
        Assert.AreEqual(1, schedule.Steps[0].Rate);
    }

    [TestMethod]
    public void Steady_needs_a_rate_and_ramp_defaults_to_the_ladder()
    {
        Assert.Throws<LoadTestException>(() => ScenarioCatalog.Build("steady", Defaults));
        Assert.AreEqual(ScenarioCatalog.DefaultRampRates.Count, ScenarioCatalog.Build("ramp", Defaults).Steps.Count);
        Assert.AreEqual(3, ScenarioCatalog.Build("ramp", Defaults with { Rates = [0.05, 0.1, 0.25] }).Steps.Count);
        Assert.AreEqual(500, ScenarioCatalog.Build("burst", Defaults).TotalRequests);
    }

    [TestMethod]
    public void Later_scenarios_say_they_arrive_with_PR_2()
    {
        var exception = Assert.Throws<LoadTestException>(() => ScenarioCatalog.Build("hot-session", Defaults));

        StringAssert.Contains(exception.Message, "PR 2", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Bad_ramp_rates_are_explained()
    {
        Assert.Throws<LoadTestException>(() => ScenarioCatalog.Build("ramp", Defaults with { Rates = [4, 2] }));
        Assert.Throws<LoadTestException>(() => ScenarioCatalog.ParseRates("1,two"));
        CollectionAssert.AreEqual(new[] { 0.5, 1.0, 2.0 }, ScenarioCatalog.ParseRates(" 0.5, 1 ,2").ToArray());
    }

    [TestMethod]
    [DataRow("90s", 90.0)]
    [DataRow("3m", 180.0)]
    [DataRow("1h", 3600.0)]
    [DataRow("500ms", 0.5)]
    [DataRow("45", 45.0)]
    [DataRow("00:02:30", 150.0)]
    public void Durations_parse(string value, double seconds)
    {
        Assert.AreEqual(TimeSpan.FromSeconds(seconds), DurationParser.Parse(value));
    }

    [TestMethod]
    public void A_bad_duration_is_explained()
    {
        Assert.Throws<LoadTestException>(() => DurationParser.Parse("soon"));
    }
}

[TestClass]
public sealed class RoundTripInjectorTests
{
    [TestMethod]
    public void Countries_rotate_over_the_seven_the_hubs_claim()
    {
        CollectionAssert.AreEquivalent(new[] { "DK", "SE", "NO", "FI", "DE", "AT", "CH" }, RoundTripInjector.RoutedCountries.ToArray());
    }

    [TestMethod]
    public async Task Each_request_creates_a_tagged_account_and_records_its_outcome()
    {
        var calls = 0;
        var handler = new StubHandler(_ => new HttpResponseMessage(Interlocked.Increment(ref calls) == 3 ? HttpStatusCode.InternalServerError : HttpStatusCode.Created));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://crm-api.test/") };
        var log = new RequestLog();
        var injector = new RoundTripInjector(http, "r1", ["DK", "DE"], new ManualClock(), log);

        await Task.WhenAll(Enumerable.Range(0, 3).Select(i => injector.Fire(new SendSlot(i, 0, TimeSpan.Zero, TimeSpan.Zero), CancellationToken.None)));

        Assert.AreEqual(new RequestStats(3, 3, 2, 1), log.Totals());
        Assert.IsTrue(handler.Requests.All(r => r.Method == HttpMethod.Post && r.Path == "/api/accounts"));
        var bodies = handler.Requests.Select(r => JsonDocument.Parse(r.Body!).RootElement)
            .ToDictionary(b => b.GetProperty("legalName").GetString()!, b => b.GetProperty("countryCode").GetString());
        Assert.AreEqual("DK", bodies["lt-r1-0"]);
        Assert.AreEqual("DE", bodies["lt-r1-1"]);
        Assert.AreEqual("DK", bodies["lt-r1-2"]);
    }

    [TestMethod]
    public async Task A_connection_failure_is_a_failed_request_not_a_crash()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("connection refused"));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://crm-api.test/") };
        var log = new RequestLog();
        var injector = new RoundTripInjector(http, "r1", ["DK"], new ManualClock(), log);

        await injector.Fire(new SendSlot(0, 0, TimeSpan.Zero, TimeSpan.Zero), CancellationToken.None);

        Assert.AreEqual(1, log.Failed);
        StringAssert.Contains(log.Errors.Keys.Single(), "connection refused", StringComparison.Ordinal);
    }
}

[TestClass]
public sealed class TargetClientTests
{
    [TestMethod]
    public async Task A_target_without_the_switch_is_refused()
    {
        using var crm = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))) { BaseAddress = new Uri("http://crm-api.test/") };
        using var erp = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))) { BaseAddress = new Uri("http://erp-api.test/") };

        var exception = await Assert.ThrowsAsync<LoadTestException>(() => new TargetApiClient(crm, erp).EnsureEnabledAsync(CancellationToken.None));

        StringAssert.Contains(exception.Message, "NIMBUS_LOADTEST=true", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task A_web_UI_fallback_page_counts_as_no_load_test_routes()
    {
        // In Azure the API serves its UI, so an unmapped route answers 200 with index.html.
        static HttpResponseMessage Html() =>
            new(HttpStatusCode.OK) { Content = new StringContent("<html></html>", Encoding.UTF8, "text/html") };
        using var crm = new HttpClient(new StubHandler(_ => Html())) { BaseAddress = new Uri("http://crm-api.test/") };
        using var erp = new HttpClient(new StubHandler(_ => Html())) { BaseAddress = new Uri("http://erp-api.test/") };

        var exception = await Assert.ThrowsAsync<LoadTestException>(() => new TargetApiClient(crm, erp).EnsureEnabledAsync(CancellationToken.None));

        StringAssert.Contains(exception.Message, "NIMBUS_LOADTEST=true", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task The_target_info_carries_the_preset_and_settings()
    {
        const string json = """{"enabled":true,"service":"crm-api","preset":"tuned","settings":"CrmAdapter: sessions 64","broker":"emulator","storeProvider":"sqlserver"}""";
        using var crm = new HttpClient(new StubHandler(_ => Json(json))) { BaseAddress = new Uri("http://crm-api.test/") };
        using var erp = new HttpClient(new StubHandler(_ => Json(json.Replace("crm-api", "erp-api", StringComparison.Ordinal)))) { BaseAddress = new Uri("http://erp-api.test/") };

        var info = await new TargetApiClient(crm, erp).EnsureEnabledAsync(CancellationToken.None);

        Assert.AreEqual("tuned", info.Preset);
        Assert.AreEqual("sqlserver", info.StoreProvider);
    }

    [TestMethod]
    public async Task The_Monitor_feed_status_is_read_per_endpoint()
    {
        const string json = """
            {"environment":"dev","stale":false,"endpoints":[
              {"status":{"endpointId":"ErpEndpoint","failedCount":2,"deferredCount":5,"pendingCount":1,"deadletterCount":0},"blockedSessionCount":2},
              {"status":{"endpointId":"CrmEndpoint","failedCount":0,"deferredCount":0,"pendingCount":0,"deadletterCount":0},"blockedSessionCount":null}]}
            """;
        using var http = new HttpClient(new StubHandler(_ => Json(json))) { BaseAddress = new Uri("http://ops.test/") };

        var status = await new MonitorFeedClient(http).GetStatusAsync(CancellationToken.None);

        Assert.AreEqual("dev", status.Environment);
        Assert.AreEqual(new EndpointOutcome("ErpEndpoint", 2, 5, 1, 0, 2), status.Endpoints[0]);
        Assert.IsNull(status.Endpoints[1].BlockedSessions);
    }

    [TestMethod]
    public async Task A_Monitor_feed_that_needs_sign_in_is_explained()
    {
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized))) { BaseAddress = new Uri("http://ops.test/") };

        var exception = await Assert.ThrowsAsync<LoadTestException>(() => new MonitorFeedClient(http).GetStatusAsync(CancellationToken.None));

        StringAssert.Contains(exception.Message, "DashboardToken", StringComparison.Ordinal);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
