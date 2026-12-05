#pragma warning disable CA1707, CA2007
extern alias CrmApi;
extern alias ErpApi;

using System.Net;
using System.Net.Http.Json;
using CrmErpDemo.Contracts.Hosting;
using CrmErpDemo.Contracts.LoadTest;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.SDK.Hosting;
using CrmDbContext = CrmApi::Crm.Api.CrmDbContext;
using CrmLoadTestEndpoints = CrmApi::Crm.Api.Endpoints.LoadTestEndpoints;
using CrmLoadTestReport = CrmApi::Crm.Api.Endpoints.CrmLoadTestReport;
using CrmLoadTestRow = CrmApi::Crm.Api.Endpoints.CrmLoadTestRow;
using ErpDbContext = ErpApi::Erp.Api.ErpDbContext;
using ErpLoadTestEndpoints = ErpApi::Erp.Api.Endpoints.LoadTestEndpoints;
using ErpLoadTestReport = ErpApi::Erp.Api.Endpoints.ErpLoadTestReport;
using ErpLoadTestRow = ErpApi::Erp.Api.Endpoints.ErpLoadTestRow;
using OutboxDepth = ErpApi::Erp.Api.Endpoints.OutboxDepth;
using OutboxDispatchSettings = ErpApi::Erp.Api.OutboxDispatchSettings;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// The load-test routes on crm-api and erp-api, and the configuration reads the switch drives.
/// Without <c>LoadTest:Enabled</c> nothing is mapped and every value is the one hard-coded before.
/// </summary>
[TestClass]
public sealed class LoadTestRouteTests
{
    private const string UnusedSql = "Server=unused.invalid;Database=unused;Connect Timeout=1";

    [TestMethod]
    [DataRow("/api/admin/load-test")]
    [DataRow("/api/admin/load-test/abc123")]
    public async Task Crm_routes_answer_404_without_the_switch(string path)
    {
        await using var app = CreateCrmApp(enabled: false);
        Assert.IsNull(CrmLoadTestEndpoints.MapCrmLoadTestEndpoints(app, app.Configuration));
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(path);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    [DataRow("/api/admin/load-test")]
    [DataRow("/api/admin/load-test/outbox")]
    [DataRow("/api/admin/load-test/abc123")]
    public async Task Erp_routes_answer_404_without_the_switch(string path)
    {
        await using var app = CreateErpApp(enabled: false);
        Assert.IsNull(ErpLoadTestEndpoints.MapErpLoadTestEndpoints(app, app.Configuration));
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(path);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task With_the_switch_the_root_route_reports_what_the_AppHost_applied()
    {
        await using var app = CreateCrmApp(enabled: true);
        Assert.IsNotNull(CrmLoadTestEndpoints.MapCrmLoadTestEndpoints(app, app.Configuration));
        await app.StartAsync();
        using var client = app.GetTestClient();

        var info = await client.GetFromJsonAsync<LoadTestTargetInfo>("/api/admin/load-test");

        Assert.IsNotNull(info);
        Assert.IsTrue(info.Enabled);
        Assert.AreEqual("crm-api", info.Service);
        Assert.AreEqual("tuned", info.Preset);
        Assert.AreEqual("emulator", info.Broker);
    }

    [TestMethod]
    public async Task A_run_id_that_is_not_letters_and_digits_is_rejected()
    {
        await using var app = CreateCrmApp(enabled: true);
        CrmLoadTestEndpoints.MapCrmLoadTestEndpoints(app, app.Configuration);
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/api/admin/load-test/abc%25");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task An_upper_case_run_id_is_rejected_by_both_apis()
    {
        // The databases may match the name prefix without regard to case; "Run1" must not read run1's accounts.
        await using var crm = CreateCrmApp(enabled: true);
        CrmLoadTestEndpoints.MapCrmLoadTestEndpoints(crm, crm.Configuration);
        await crm.StartAsync();
        await using var erp = CreateErpApp(enabled: true);
        ErpLoadTestEndpoints.MapErpLoadTestEndpoints(erp, erp.Configuration);
        await erp.StartAsync();
        using var crmClient = crm.GetTestClient();
        using var erpClient = erp.GetTestClient();

        using var crmResponse = await crmClient.GetAsync("/api/admin/load-test/Run1");
        using var erpResponse = await erpClient.GetAsync("/api/admin/load-test/Run1");

        Assert.AreEqual(HttpStatusCode.BadRequest, crmResponse.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, erpResponse.StatusCode);
        StringAssert.Contains(await erpResponse.Content.ReadAsStringAsync(), "lowercase", StringComparison.Ordinal);
    }

    [TestMethod]
    public void The_run_queries_translate_to_SQL_Server()
    {
        // No database here: ToQueryString translates without connecting, so a query EF Core cannot
        // translate fails this test instead of the first run against SQL Server.
        using var crmScope = CreateCrmApp(enabled: true).Services.CreateScope();
        using var erpScope = CreateErpApp(enabled: true).Services.CreateScope();

        var crmSql = CrmLoadTestEndpoints.RunAccounts(crmScope.ServiceProvider.GetRequiredService<CrmDbContext>(), "run1").ToQueryString();
        var erpSql = ErpLoadTestEndpoints.RunCustomers(erpScope.ServiceProvider.GetRequiredService<ErpDbContext>(), "run1").ToQueryString();

        StringAssert.Contains(crmSql, "[ErpCustomerId]", StringComparison.Ordinal);
        StringAssert.Contains(crmSql, "LIKE", StringComparison.Ordinal);
        StringAssert.Contains(erpSql, "[CrmAccountId]", StringComparison.Ordinal);
        Assert.IsTrue(
            erpSql.Contains("EXISTS", StringComparison.Ordinal) || erpSql.Contains(" IN (", StringComparison.Ordinal),
            "A customer under another name counts when it shares a CRM account with the run: " + erpSql);
    }

    [TestMethod]
    public void The_outbox_depth_is_a_committed_read_of_undispatched_rows_only()
    {
        var sql = ErpLoadTestEndpoints.OutboxDepthSql;

        Assert.IsFalse(sql.Contains("NOLOCK", StringComparison.OrdinalIgnoreCase), "A dirty read can show a row as dispatched before that commits.");
        StringAssert.Contains(sql, "WHERE [DispatchedAtUtc] IS NULL", StringComparison.Ordinal);
        StringAssert.Contains(sql, "[Parked]", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Crm_report_counts_created_and_linked_and_times_each_link()
    {
        var created = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var rows = new[]
        {
            new CrmLoadTestRow(Guid.NewGuid(), "lt-r1-2", created, created.AddMilliseconds(900), Guid.NewGuid()),
            new CrmLoadTestRow(Guid.NewGuid(), "lt-r1-1", created, created.AddMilliseconds(250), Guid.NewGuid()),
            new CrmLoadTestRow(Guid.NewGuid(), "lt-r1-3", created, null, null),
        };

        var report = CrmLoadTestReport.From("r1", rows);

        Assert.AreEqual(3, report.Created);
        Assert.AreEqual(2, report.Linked);
        Assert.HasCount(2, report.Latencies);
        Assert.AreEqual(1, report.Latencies[0].Sequence);
        Assert.AreEqual(250, report.Latencies[0].LatencyMs);
        Assert.AreEqual(900, report.Latencies[1].LatencyMs);
        Assert.HasCount(3, report.Links);
        Assert.AreEqual(rows[0].AccountId, report.Links[0].AccountId);
        Assert.AreEqual(rows[0].ErpCustomerId, report.Links[0].ErpCustomerId);
        Assert.IsNull(report.Links[2].ErpCustomerId, "An unlinked account is listed with no customer.");
    }

    [TestMethod]
    public void Erp_report_finds_accounts_with_more_than_one_customer()
    {
        var single = Guid.NewGuid();
        var doubled = Guid.NewGuid();
        var rows = new[]
        {
            new ErpLoadTestRow(Guid.NewGuid(), single, "lt-r1-1"),
            new ErpLoadTestRow(Guid.NewGuid(), doubled, "lt-r1-2"),
            new ErpLoadTestRow(Guid.NewGuid(), doubled, "lt-r1-2"),
            new ErpLoadTestRow(Guid.NewGuid(), null, "lt-r1-3"),
        };

        var report = ErpLoadTestReport.From("r1", rows, new OutboxDepth(4, 1, 1200), details: true);

        Assert.AreEqual(4, report.Customers);
        Assert.AreEqual(2, report.CrmAccounts);
        Assert.AreEqual(1, report.DuplicateAccounts);
        Assert.AreEqual(1, report.WithoutCrmAccount);
        CollectionAssert.AreEqual(new[] { doubled }, report.DuplicateAccountSample.ToArray());
        Assert.AreEqual(4, report.Outbox.Pending);
        Assert.HasCount(4, report.Links);
        Assert.AreEqual(rows[0].CustomerId, report.Links[0].CustomerId);
        Assert.AreEqual(single, report.Links[0].CrmAccountId);
        Assert.IsNull(report.Links[3].CrmAccountId);
        Assert.IsNotNull(report.Versions);
        Assert.AreEqual("lt-r1-1", report.Versions[single]);
        Assert.IsNull(ErpLoadTestReport.From("r1", rows, new OutboxDepth(0, 0, null), details: false).Versions);
    }

    [TestMethod]
    [DataRow("abc123", true)]
    [DataRow("20261201120000ab12", true)]
    [DataRow("", false)]
    [DataRow("abc-1", false)]
    [DataRow("abc%", false)]
    [DataRow("Abc123", false)]
    [DataRow("outbox", false)]
    [DataRow("outbox1", true)]
    [DataRow("a234567890123456789012345678901234", false)]
    public void Run_ids_are_short_lowercase_letters_and_digits_and_not_the_outbox_route(string runId, bool valid)
    {
        Assert.AreEqual(valid, LoadTestSettings.IsValidRunId(runId));
    }

    [TestMethod]
    [DataRow("lt-r1-42", true, 42L)]
    [DataRow("lt-r1-42-v3", true, 42L)]
    [DataRow("lt-r2-42", false, 0L)]
    [DataRow("lt-r1-", false, 0L)]
    [DataRow("Acme A/S", false, 0L)]
    public void Sequence_numbers_are_read_back_from_account_names(string name, bool parsed, long sequence)
    {
        Assert.AreEqual(parsed, LoadTestSettings.TryParseSequence("r1", name, out var actual));
        Assert.AreEqual(sequence, actual);
        if (parsed) StringAssert.StartsWith(LoadTestSettings.AccountName("r1", sequence), LoadTestSettings.NamePrefix("r1"), StringComparison.Ordinal);
    }

    [TestMethod]
    public void Receiver_settings_without_configuration_keep_the_host_values()
    {
        var options = new NimBusReceiverOptions { MaxConcurrentSessions = 32, SessionIdleTimeout = TimeSpan.FromSeconds(5), PrefetchCount = 0 };

        ReceiverSettings.Apply(options, new ConfigurationBuilder().Build());

        Assert.AreEqual(32, options.MaxConcurrentSessions);
        Assert.AreEqual(TimeSpan.FromSeconds(5), options.SessionIdleTimeout);
        Assert.AreEqual(0, options.PrefetchCount);
    }

    [TestMethod]
    public void Receiver_settings_override_each_value_they_name()
    {
        var options = new NimBusReceiverOptions { MaxConcurrentSessions = 32, SessionIdleTimeout = TimeSpan.FromSeconds(5) };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Receiver:MaxConcurrentSessions"] = "64",
            ["Receiver:PrefetchCount"] = "100",
        }).Build();

        ReceiverSettings.Apply(options, configuration);

        Assert.AreEqual(64, options.MaxConcurrentSessions);
        Assert.AreEqual(TimeSpan.FromSeconds(5), options.SessionIdleTimeout, "Not named, so unchanged.");
        Assert.AreEqual(100, options.PrefetchCount);
    }

    [TestMethod]
    public void Outbox_settings_default_to_the_values_erp_api_always_used()
    {
        var settings = OutboxDispatchSettings.Read(new ConfigurationBuilder().Build());

        Assert.AreEqual(TimeSpan.FromSeconds(1), settings.PollingInterval);
        Assert.AreEqual(100, settings.BatchSize);
    }

    [TestMethod]
    public void Outbox_settings_read_the_Outbox_section()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Outbox:BatchSize"] = "250",
            ["Outbox:PollingInterval"] = "00:00:00.200",
        }).Build();

        var settings = OutboxDispatchSettings.Read(configuration);

        Assert.AreEqual(250, settings.BatchSize);
        Assert.AreEqual(TimeSpan.FromMilliseconds(200), settings.PollingInterval);
    }

    private static WebApplication CreateCrmApp(bool enabled)
    {
        var builder = CreateBuilder(enabled);
        builder.Services.AddDbContext<CrmDbContext>(options => options.UseSqlServer(UnusedSql));
        return builder.Build();
    }

    private static WebApplication CreateErpApp(bool enabled)
    {
        var builder = CreateBuilder(enabled);
        builder.Services.AddDbContext<ErpDbContext>(options => options.UseSqlServer(UnusedSql));
        return builder.Build();
    }

    private static WebApplicationBuilder CreateBuilder(bool enabled)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LoadTest:Enabled"] = enabled.ToString(),
            ["LoadTest:Preset"] = "tuned",
            ["LoadTest:Broker"] = "emulator",
        });
        return builder;
    }
}
