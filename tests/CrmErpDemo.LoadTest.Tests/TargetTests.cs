#pragma warning disable CA1707, CA2007

using System.Net;
using System.Text;
using System.Text.Json;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Injection;
using CrmErpDemo.LoadTest.Observation;
using CrmErpDemo.LoadTest.Pipeline;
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
        Assert.AreEqual(Azure.Messaging.ServiceBus.ServiceBusTransportType.AmqpTcp, profile.ClientOptions().TransportType);
    }

    // A tool that runs outside Azure may sit behind a network that blocks AMQP's port 5671.
    [TestMethod]
    [DataRow("websockets", Azure.Messaging.ServiceBus.ServiceBusTransportType.AmqpWebSockets)]
    [DataRow("WebSockets", Azure.Messaging.ServiceBus.ServiceBusTransportType.AmqpWebSockets)]
    [DataRow("tcp", Azure.Messaging.ServiceBus.ServiceBusTransportType.AmqpTcp)]
    public void A_profile_can_reach_Service_Bus_over_websockets(string value, Azure.Messaging.ServiceBus.ServiceBusTransportType expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LoadTest:Profiles:local:ServiceBusTransport"] = value,
        }).Build();

        Assert.AreEqual(expected, TargetProfile.Resolve("local", configuration).ClientOptions().TransportType);
    }

    [TestMethod]
    public void An_unknown_transport_is_refused()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LoadTest:Profiles:local:ServiceBusTransport"] = "http",
        }).Build();

        var exception = Assert.Throws<LoadTestException>(() => TargetProfile.Resolve("local", configuration));

        StringAssert.Contains(exception.Message, "ServiceBusTransport", StringComparison.Ordinal);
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
    public void An_unknown_scenario_or_path_names_the_ones_there_are()
    {
        var scenario = Assert.Throws<LoadTestException>(() => ScenarioCatalog.Build("stampede", Defaults));
        var path = Assert.Throws<LoadTestException>(() => ScenarioCatalog.Plan("smoke", "direct", Defaults, PipelineOptions.Default));

        StringAssert.Contains(scenario.Message, "hot-session", StringComparison.Ordinal);
        StringAssert.Contains(path.Message, "pipeline", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("payload", "roundtrip", "pipeline")]
    [DataRow("data-volume", "roundtrip", "pipeline")]
    [DataRow("failure-storm", "pipeline", "roundtrip")]
    public void A_scenario_that_runs_on_one_path_says_which(string scenario, string wrongPath, string rightPath)
    {
        var exception = Assert.Throws<LoadTestException>(() => ScenarioCatalog.Plan(scenario, wrongPath, Defaults, PipelineOptions.Default));

        StringAssert.Contains(exception.Message, $"--path {rightPath}", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Hot_session_spreads_a_steady_rate_over_a_few_sessions()
    {
        var pipeline = ScenarioCatalog.Plan("hot-session", "pipeline", Defaults, PipelineOptions.Default);
        var chosen = ScenarioCatalog.Plan("hot-session", "pipeline", Defaults, PipelineOptions.Default with { Sessions = 2 });
        var roundTrip = ScenarioCatalog.Plan("hot-session", "roundtrip", Defaults, PipelineOptions.Default);

        Assert.AreEqual(ScenarioCatalog.DefaultHotSessions, pipeline.Pipeline.Sessions);
        Assert.AreEqual(0, pipeline.HotAccounts, "The pipeline path has no accounts.");
        Assert.AreEqual(2, chosen.Pipeline.Sessions);
        Assert.AreEqual(ScenarioCatalog.DefaultHotSessions, roundTrip.HotAccounts);
        Assert.AreEqual(20 * 180, pipeline.Schedule.TotalRequests);
        // The round trip creates its accounts first and lets them link, then sends updates only.
        var steps = roundTrip.Schedule.Steps;
        Assert.AreEqual(ScenarioCatalog.DefaultHotSessions, steps[0].BurstCount);
        Assert.IsTrue(steps[0].DrainAfter);
        Assert.IsFalse(steps[0].Judged);
        Assert.AreEqual(20 * 180, steps[1].RequestCount);
    }

    [TestMethod]
    public void Slow_consumer_delays_the_sink_on_the_pipeline_and_the_ERP_adapter_on_the_round_trip()
    {
        var pipeline = ScenarioCatalog.Plan("slow-consumer", "pipeline", Defaults, PipelineOptions.Default);
        var roundTrip = ScenarioCatalog.Plan("slow-consumer", "roundtrip", Defaults with { DelayMs = 750 }, PipelineOptions.Default);

        Assert.AreEqual(ScenarioCatalog.DefaultSlowHandlerMs, pipeline.Pipeline.HandlerMs);
        Assert.IsNull(pipeline.ErpDelayMs);
        Assert.AreEqual(750, roundTrip.ErpDelayMs);
        Assert.AreEqual(0, roundTrip.Pipeline.HandlerMs);
    }

    [TestMethod]
    public void Payload_runs_one_step_per_size_at_one_rate()
    {
        var plan = ScenarioCatalog.Plan("payload", "pipeline", Defaults with { Rate = 4, Duration = TimeSpan.FromSeconds(90) }, PipelineOptions.Default);

        CollectionAssert.AreEqual(new int?[] { 1024, 16384, 65536, 204800 }, plan.Schedule.Steps.Select(s => s.PayloadBytes).ToArray());
        CollectionAssert.AreEqual(new[] { "1 KiB", "16 KiB", "64 KiB", "200 KiB" }, plan.Schedule.Steps.Select(s => s.Label).ToArray());
        Assert.IsTrue(plan.Schedule.Steps.All(s => s.Rate == 4 && s.Duration == TimeSpan.FromSeconds(90)));
        Assert.IsFalse(plan.StopsAtFirstFailedStep, "Every size is measured, whatever the one before it did.");
        Assert.Throws<LoadTestException>(() => ScenarioCatalog.Plan("payload", "pipeline", Defaults with { PayloadSizes = [300 * 1024] }, PipelineOptions.Default));
    }

    [TestMethod]
    public void Every_payload_size_is_checked_also_after_a_size_of_zero()
    {
        // A zero used to end the check: it was both "the first bad size" and "no bad size found".
        var zero = Assert.Throws<LoadTestException>(() => ScenarioCatalog.Plan("payload", "pipeline", Defaults with { PayloadSizes = [0, 1024] }, PipelineOptions.Default));
        var tooLarge = Assert.Throws<LoadTestException>(() => ScenarioCatalog.Plan("payload", "pipeline", Defaults with { PayloadSizes = [1024, 201 * 1024] }, PipelineOptions.Default));

        StringAssert.Contains(zero.Message, "Payload size 0", StringComparison.Ordinal);
        StringAssert.Contains(tooLarge.Message, "205824", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_fill_issues_exactly_its_count_when_the_rate_does_not_divide_it()
    {
        // 10 messages at 3/s last 3.33 s, and 3 × 3.33 floors to 9.
        var plan = ScenarioCatalog.Plan(
            "data-volume", "pipeline", Defaults with { Volumes = [10], FillRate = 3, Rate = 1, Duration = TimeSpan.FromSeconds(2), Warmup = TimeSpan.Zero },
            PipelineOptions.Default);

        Assert.AreEqual(10, plan.Schedule.Steps[0].RequestCount);
        Assert.AreEqual(10, plan.Schedule.Steps[0].AcceptedTarget);
        Assert.IsNull(plan.Schedule.Steps[1].AcceptedTarget);
    }

    [TestMethod]
    public void Failure_storm_is_three_equal_parts_with_the_storm_in_the_middle()
    {
        var plan = ScenarioCatalog.Plan(
            "failure-storm", "roundtrip", Defaults with { Duration = TimeSpan.FromMinutes(3), FailureRate = 0.5, FailureReason = "throttled" }, PipelineOptions.Default);

        Assert.HasCount(3, plan.Schedule.Steps);
        Assert.IsTrue(plan.Schedule.Steps.All(s => s.Duration == TimeSpan.FromMinutes(1) && s.Rate == 2));
        Assert.AreEqual(1, plan.StormStep);
        Assert.AreEqual(0.5, plan.FailureRate);
        Assert.AreEqual("throttled", plan.FailureReason);
        Assert.Throws<LoadTestException>(() => ScenarioCatalog.Plan("failure-storm", "roundtrip", Defaults with { FailureRate = 0 }, PipelineOptions.Default));
    }

    [TestMethod]
    public void Data_volume_fills_to_each_volume_and_then_measures()
    {
        var plan = ScenarioCatalog.Plan(
            "data-volume", "pipeline",
            Defaults with { Volumes = [10_000, 50_000], FillRate = 100, Rate = 10, Duration = TimeSpan.FromMinutes(1), Warmup = TimeSpan.FromSeconds(20) },
            PipelineOptions.Default);
        var steps = plan.Schedule.Steps;

        CollectionAssert.AreEqual(new[] { "fill to 10000", "measure at 10000", "fill to 50000", "measure at 50000" }, steps.Select(s => s.Label).ToArray());
        Assert.AreEqual(10_000, steps[0].RequestCount);
        Assert.AreEqual(600, steps[1].RequestCount);
        // The second fill makes up what the first fill and the first measured step did not publish.
        Assert.AreEqual(50_000 - 10_000 - 600, steps[2].RequestCount);
        Assert.IsTrue(steps.All(s => s.DrainAfter), "Each step starts from empty queues.");
        CollectionAssert.AreEqual(new[] { false, true, false, true }, steps.Select(s => s.Judged).ToArray());
    }

    [TestMethod]
    public void Data_volume_needs_volumes_that_rise_by_more_than_a_measured_step()
    {
        var none = Assert.Throws<LoadTestException>(() => ScenarioCatalog.Plan("data-volume", "pipeline", Defaults, PipelineOptions.Default));
        var flat = Assert.Throws<LoadTestException>(() => ScenarioCatalog.Plan(
            "data-volume", "pipeline", Defaults with { Volumes = [1000, 1200], Rate = 10, Duration = TimeSpan.FromMinutes(1) }, PipelineOptions.Default));

        StringAssert.Contains(none.Message, "--volumes", StringComparison.Ordinal);
        StringAssert.Contains(flat.Message, "1200", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Soak_defaults_to_two_hours_at_a_moderate_rate()
    {
        var schedule = ScenarioCatalog.Build("soak", Defaults);

        Assert.AreEqual(5, schedule.Steps[0].Rate);
        Assert.AreEqual(TimeSpan.FromHours(2), schedule.Steps[0].Duration);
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
        using var injector = new RoundTripInjector(http, "r1", ["DK", "DE"], new ManualClock(), log, 8, TimeSpan.FromSeconds(30));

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
        using var injector = new RoundTripInjector(http, "r1", ["DK"], new ManualClock(), log, 8, TimeSpan.FromSeconds(30));

        await injector.Fire(new SendSlot(0, 0, TimeSpan.Zero, TimeSpan.Zero), CancellationToken.None);

        Assert.AreEqual(1, log.Failed);
        StringAssert.Contains(log.Errors.Keys.Single(), "connection refused", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task A_request_that_waits_for_a_free_connection_is_sent_late_and_counts_as_lag()
    {
        // One connection, and crm-api holds the first request for two seconds.
        var handler = new GateHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://crm-api.test/") };
        var clock = new ManualClock();
        var log = new RequestLog();
        using var injector = new RoundTripInjector(http, "r1", ["DK"], clock, log, maxInFlight: 1, TimeSpan.FromSeconds(30));

        var first = injector.Fire(new SendSlot(0, 0, TimeSpan.Zero, TimeSpan.Zero), CancellationToken.None);
        await handler.FirstRequestArrived;
        var second = injector.Fire(new SendSlot(1, 0, TimeSpan.Zero, TimeSpan.Zero), CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(2));
        handler.Open();
        await Task.WhenAll(first, second);

        var waited = log.Records.Single(r => r.Sequence == 1);
        Assert.AreEqual(TimeSpan.FromSeconds(2), waited.Sent, "Sent when the connection came free, not when the scheduler issued it.");
        Assert.AreEqual(TimeSpan.FromSeconds(2), waited.Lag);
        Assert.AreEqual(0, waited.DurationMs, "Its own response was immediate.");
        Assert.AreEqual(2000, log.Records.Single(r => r.Sequence == 0).DurationMs);
        Assert.AreEqual(new RequestStats(2, 2, 2, 0, 1), log.StatsFor(0, lagTolerance: TimeSpan.FromMilliseconds(50)), "The scheduler issued both on time; one still went out late.");
    }

    [TestMethod]
    public async Task A_request_that_gets_no_connection_in_time_is_given_up_without_being_sent()
    {
        var handler = new GateHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://crm-api.test/") };
        var log = new RequestLog();
        using var injector = new RoundTripInjector(http, "r1", ["DK"], new ManualClock(), log, maxInFlight: 1, TimeSpan.FromMilliseconds(50));

        var first = injector.Fire(new SendSlot(0, 0, TimeSpan.Zero, TimeSpan.Zero), CancellationToken.None);
        await handler.FirstRequestArrived;
        await injector.Fire(new SendSlot(1, 0, TimeSpan.Zero, TimeSpan.Zero), CancellationToken.None);
        handler.Open();
        await first;

        Assert.AreEqual(1, handler.Requests, "The second request never reached crm-api.");
        Assert.AreEqual(new RequestStats(2, 2, 1, 1), log.Totals());
        StringAssert.Contains(log.Errors.Keys.Single(), "no free connection to crm-api", StringComparison.Ordinal);
    }

    /// <summary>Holds every request until <see cref="Open"/>, then answers 201.</summary>
    private sealed class GateHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;

        public Task FirstRequestArrived => _arrived.Task;

        public int Requests => Volatile.Read(ref _requests);

        public void Open() => _gate.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            _arrived.TrySetResult();
            await _gate.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Created);
        }
    }
}

[TestClass]
public sealed class RunOptionsTests
{
    private static readonly RunOptions Valid = new(
        "local", "smoke", "roundtrip", new ScenarioOptions(null, null, null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1), 500),
        ["DK"], 64, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(15),
        "loadtest-results", null);

    [TestMethod]
    public void The_default_options_are_valid()
    {
        Valid.Validate();
        (Valid with { RunId = "20261201120000ab12" }).Validate();
    }

    [TestMethod]
    public async Task A_sample_interval_of_zero_is_refused_before_the_run_starts()
    {
        // The sampler steps along a grid of this interval; at zero it would never advance.
        var exception = await Assert.ThrowsAsync<LoadTestException>(
            () => LoadTestRunner.RunAsync(Valid with { SampleInterval = TimeSpan.Zero }, CancellationToken.None, CancellationToken.None));

        StringAssert.Contains(exception.Message, "--sample-interval", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("outbox", DisplayName = "erp-api's /outbox route would answer instead of the run report")]
    [DataRow("Run1", DisplayName = "upper case: a database that ignores case would mix it with run1")]
    [DataRow("run-1")]
    public async Task A_run_id_the_routes_cannot_serve_is_refused_before_the_run_starts(string runId)
    {
        var exception = await Assert.ThrowsAsync<LoadTestException>(
            () => LoadTestRunner.RunAsync(Valid with { RunId = runId }, CancellationToken.None, CancellationToken.None));

        StringAssert.Contains(exception.Message, "--run-id", StringComparison.Ordinal);
    }

    [TestMethod]
    public void The_generated_run_id_is_valid()
    {
        Assert.IsTrue(CrmErpDemo.Contracts.LoadTest.LoadTestSettings.IsValidRunId(LoadTestRunner.NewRunId()));
    }

    [TestMethod]
    public void The_sampler_itself_refuses_an_interval_of_zero()
    {
        using var http = new HttpClient();
        Assert.Throws<ArgumentOutOfRangeException>(() => new Sampler(
            new ManualClock(), TimeSpan.Zero, null!, new TargetApiClient(http, http), new MonitorFeedClient(http), new RequestLog(), null));
    }
}

[TestClass]
public sealed class TargetClientTests
{
    [TestMethod]
    public async Task The_run_reports_carry_each_account_and_customer_link()
    {
        var account = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var crmJson = $$"""{"runId":"r1","created":1,"linked":1,"latencies":[{"sequence":0,"latencyMs":420}],"links":[{"accountId":"{{account}}","erpCustomerId":"{{customer}}"}]}""";
        var erpJson = $$"""{"runId":"r1","customers":1,"crmAccounts":1,"duplicateAccounts":0,"withoutCrmAccount":0,"duplicateAccountSample":[],"outbox":{"pending":0,"parked":2,"oldestPendingAgeMs":null},"links":[{"customerId":"{{customer}}","crmAccountId":"{{account}}"}],"versions":null}""";
        var crmHandler = new StubHandler(_ => Json(crmJson));
        using var crm = new HttpClient(crmHandler) { BaseAddress = new Uri("http://crm-api.test/") };
        using var erp = new HttpClient(new StubHandler(_ => Json(erpJson))) { BaseAddress = new Uri("http://erp-api.test/") };
        var api = new TargetApiClient(crm, erp);

        var crmRun = await api.GetCrmRunAsync("r1", CancellationToken.None);
        var erpRun = await api.GetErpRunAsync("r1", CancellationToken.None);

        Assert.AreEqual("/api/admin/load-test/r1", crmHandler.Requests.Single().Path);
        Assert.AreEqual(new CrmLink(account, customer), crmRun.Links.Single());
        Assert.AreEqual(new ErpLink(customer, account), erpRun.Links.Single());
        Assert.AreEqual(2, erpRun.Outbox.Parked);
    }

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
