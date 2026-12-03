#pragma warning disable CA1707, CA2007

using System.Net;
using System.Text;
using CrmErpDemo.LoadTest.Observation;
using CrmErpDemo.LoadTest.Reporting;
using CrmErpDemo.LoadTest.Scenarios;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.LoadTest.Tests;

/// <summary>
/// Whole runs against stand-ins for crm-api, erp-api, nimbus-ops and the broker. They run on the real
/// clock, with steps of a second or two.
/// </summary>
[TestClass]
public sealed class RunnerTests
{
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_ramp_does_not_advance_past_a_step_whose_requests_fail_after_it_ended()
    {
        // crm-api holds every request of the first step until well after the step has ended, then
        // refuses it. Judged at the step's end, all of them would still be in flight and none failed.
        using var target = new FakeTarget(crm: async request =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1800));
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var options = target.Options("ramp", new ScenarioOptions(null, null, [20, 40], TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(200), 0));

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        Assert.HasCount(1, summary.Steps, "The second step never started.");
        Assert.AreEqual(20, target.CrmRequests, "Only the first step's 20 requests were sent.");
        var verdict = summary.Steps[0].Verdict!;
        Assert.IsFalse(verdict.Sustained);
        Assert.IsFalse(verdict.Inconclusive, "The requests were waited for, so the step has a verdict.");
        Assert.AreEqual(100, verdict.FailedPercent);
        Assert.IsNull(summary.LastSustainedRate);
        Assert.AreEqual(20, summary.StoppedAtRate);
        Assert.IsFalse(summary.StoppedWithoutVerdict);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_run_in_which_crm_api_refuses_every_request_does_not_exit_with_success()
    {
        using var target = new FakeTarget(crm: _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var options = target.Options("steady", new ScenarioOptions(20, TimeSpan.FromSeconds(1), null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1), 0));

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        Assert.AreEqual(0, summary.Accepted);
        Assert.AreEqual(20, summary.FailedRequests);
        Assert.IsFalse(summary.Checks.Single(c => c.Name == "crm-api accepted requests").Passed);
        Assert.IsTrue(summary.Checks.Single(c => c.Name == "created = linked").Passed, "Nothing was created, so the counts agree; that alone would have passed the run.");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_run_whose_Monitor_feed_is_stale_at_the_end_does_not_pass_the_outcome_checks()
    {
        // The feed answers fresh for the preflight, then only stale.
        var calls = 0;
        using var target = new FakeTarget(monitorStale: () => Interlocked.Increment(ref calls) > 1);
        var options = target.Options("steady", new ScenarioOptions(20, TimeSpan.FromSeconds(1), null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1), 0));

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        Assert.IsFalse(summary.Checks.Single(c => c.Name == "no Failed messages").Passed);
        Assert.IsFalse(summary.Checks.Single(c => c.Name == "no dead-lettered messages").Passed);
        Assert.IsTrue(summary.Notes.Any(n => n.Contains("stale", StringComparison.Ordinal)));
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_clean_run_passes_and_exits_with_success()
    {
        using var target = new FakeTarget();
        var options = target.Options("steady", new ScenarioOptions(10, TimeSpan.FromSeconds(2), null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1), 0));

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(0, exit, string.Join("; ", summary.Checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}")));
        Assert.AreEqual(20, summary.Accepted);
        Assert.IsTrue(summary.Valid);
        Assert.IsTrue(summary.Steps[0].Verdict!.Sustained, string.Join("; ", summary.Steps[0].Verdict!.Reasons));
    }

    /// <summary>
    /// Stand-ins for the three services and the broker. crm-api's <c>POST /api/accounts</c> answers as
    /// the test says; everything accepted is reported back as created, linked and held once by ERP.
    /// </summary>
    private sealed class FakeTarget : IDisposable
    {
        private const string RunId = "run1";
        private readonly string _output = Path.Combine(Path.GetTempPath(), "crmerp-loadtest-tests", Guid.NewGuid().ToString("N"));
        private readonly List<HttpClient> _clients = [];
        private readonly List<(Guid Account, Guid Customer)> _accepted = [];
        private int _crmRequests;

        public FakeTarget(Func<HttpRequestMessage, Task<HttpResponseMessage>>? crm = null, Func<bool>? monitorStale = null)
        {
            crm ??= _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
            var crmLoad = Client(async request =>
            {
                Interlocked.Increment(ref _crmRequests);
                var response = await crm(request);
                if (response.StatusCode == HttpStatusCode.Created)
                {
                    lock (_accepted) _accepted.Add((Guid.NewGuid(), Guid.NewGuid()));
                }

                return response;
            });
            var crmProbe = Client(request => Task.FromResult(Json(request.RequestUri!.AbsolutePath.EndsWith("/load-test", StringComparison.Ordinal)
                ? """{"enabled":true,"service":"crm-api","preset":"tuned","settings":"test","broker":"emulator","storeProvider":"sqlserver"}"""
                : CrmReport())));
            var erpProbe = Client(request => Task.FromResult(Json(request.RequestUri!.AbsolutePath switch
            {
                var path when path.EndsWith("/load-test", StringComparison.Ordinal) =>
                    """{"enabled":true,"service":"erp-api","preset":"tuned","settings":"test","broker":"emulator","storeProvider":"sqlserver"}""",
                var path when path.EndsWith("/outbox", StringComparison.Ordinal) => """{"pending":0,"parked":0,"oldestPendingAgeMs":null}""",
                _ => ErpReport(),
            })));
            var ops = Client(request => Task.FromResult(Json(request.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal)
                ? $$"""{"environment":"dev","stale":{{(monitorStale?.Invoke() == true ? "true" : "false")}},"endpoints":[{"status":{"endpointId":"ErpEndpoint","failedCount":0,"deferredCount":0,"pendingCount":0,"deadletterCount":0},"blockedSessionCount":0}]}"""
                : """{"generatedAtUtc":"2999-01-01T00:00:00Z","lastHour":[]}""")));
            Target = new RunTarget("test", crmLoad, new TargetApiClient(crmProbe, erpProbe), new MonitorFeedClient(ops), new EmptyBroker())
            {
                MonitorRetryDelay = TimeSpan.FromMilliseconds(20),
            };
        }

        public RunTarget Target { get; }

        public int CrmRequests => Volatile.Read(ref _crmRequests);

        public string RunDirectory => Path.Combine(_output, RunId);

        // A lag tolerance no build machine exceeds: these tests are not about the tool's own timing.
        public RunOptions Options(string scenario, ScenarioOptions shape) => new(
            "test", scenario, "roundtrip", shape, ["DK"], 64, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(30), _output, RunId);

        public void Dispose()
        {
            foreach (var client in _clients) client.Dispose();
            if (Directory.Exists(_output)) Directory.Delete(_output, recursive: true);
        }

        private string CrmReport()
        {
            lock (_accepted)
            {
                var links = string.Join(",", _accepted.Select(a => $$"""{"accountId":"{{a.Account}}","erpCustomerId":"{{a.Customer}}"}"""));
                return $$"""{"runId":"{{RunId}}","created":{{_accepted.Count}},"linked":{{_accepted.Count}},"latencies":[],"links":[{{links}}]}""";
            }
        }

        private string ErpReport()
        {
            lock (_accepted)
            {
                var links = string.Join(",", _accepted.Select(a => $$"""{"customerId":"{{a.Customer}}","crmAccountId":"{{a.Account}}"}"""));
                return $$"""{"runId":"{{RunId}}","customers":{{_accepted.Count}},"crmAccounts":{{_accepted.Count}},"duplicateAccounts":0,"withoutCrmAccount":0,"duplicateAccountSample":[],"outbox":{"pending":0,"parked":0,"oldestPendingAgeMs":null},"links":[{{links}}],"versions":null}""";
            }
        }

        private HttpClient Client(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
        {
            var client = new HttpClient(new AsyncHandler(respond)) { BaseAddress = new Uri("http://target.test/") };
            _clients.Add(client);
            return client;
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    /// <summary>A broker with one subscription that never holds a message.</summary>
    private sealed class EmptyBroker : IBrokerObserver
    {
        public Task<BrokerSnapshot> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(new BrokerSnapshot(
            [new QueueDepth("ErpEndpoint", "ErpEndpoint", 0, 0)], new Dictionary<string, long> { ["ErpEndpoint"] = 0 }));

        public Task<string> DescribeAsync(CancellationToken cancellationToken) => Task.FromResult("emulator");
    }
}
