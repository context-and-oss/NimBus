#pragma warning disable CA1707, CA2007
extern alias CrmApi;
extern alias ErpApi;

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CrmErpDemo.Contracts.Demo.Traffic;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using CrmTrafficActions = CrmApi::Crm.Api.Traffic.CrmTrafficActions;
using ErpTrafficActions = ErpApi::Erp.Api.Traffic.ErpTrafficActions;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// What a simulated CRM or ERP user does: the API's own routes, over loopback, with the demo
/// service key when the deployment requires sign-in.
/// </summary>
[TestClass]
public sealed class TrafficActionsTests
{
    private static readonly TrafficSettings Settings = new();

    [TestMethod]
    [DataRow(TrafficActionKind.AccountCreate, "POST /api/accounts")]
    [DataRow(TrafficActionKind.AccountUpdate, "PUT /api/accounts/11111111-1111-1111-1111-111111111111")]
    [DataRow(TrafficActionKind.AccountDelete, "DELETE /api/accounts/11111111-1111-1111-1111-111111111111")]
    [DataRow(TrafficActionKind.ContactCreate, "POST /api/contacts")]
    [DataRow(TrafficActionKind.ContactUpdate, "PUT /api/contacts/22222222-2222-2222-2222-222222222222")]
    [DataRow(TrafficActionKind.ContactDelete, "DELETE /api/contacts/22222222-2222-2222-2222-222222222222")]
    public async Task Crm_actions_call_the_crm_routes(TrafficActionKind kind, string expected)
    {
        var api = new FakeApi();
        api.Lists["/api/accounts"] = """[{"id":"11111111-1111-1111-1111-111111111111","legalName":"Contoso A/S","countryCode":"DK"}]""";
        api.Lists["/api/contacts"] = """[{"id":"22222222-2222-2222-2222-222222222222","firstName":"Anna","lastName":"Hansen","accountId":null}]""";
        var actions = new CrmTrafficActions(api.Client(), Loopback, Config()) { Random = new Random(1) };

        var description = await actions.RunAsync(kind, Settings, CancellationToken.None);

        Assert.AreEqual(expected, api.Writes.Single().Route);
        Assert.IsFalse(string.IsNullOrWhiteSpace(description));
    }

    [TestMethod]
    [DataRow(TrafficActionKind.AccountCreate, "POST /api/customers")]
    [DataRow(TrafficActionKind.AccountUpdate, "PUT /api/customers/33333333-3333-3333-3333-333333333333")]
    [DataRow(TrafficActionKind.AccountDelete, "DELETE /api/customers/33333333-3333-3333-3333-333333333333")]
    [DataRow(TrafficActionKind.ContactCreate, "POST /api/contacts")]
    [DataRow(TrafficActionKind.ContactUpdate, "PUT /api/contacts/44444444-4444-4444-4444-444444444444")]
    [DataRow(TrafficActionKind.ContactDelete, "DELETE /api/contacts/44444444-4444-4444-4444-444444444444")]
    public async Task Erp_actions_call_the_erp_routes(TrafficActionKind kind, string expected)
    {
        var api = new FakeApi();
        api.Lists["/api/customers"] = """[{"id":"33333333-3333-3333-3333-333333333333","legalName":"Globex GmbH","countryCode":"DE"}]""";
        api.Lists["/api/contacts"] = """[{"id":"44444444-4444-4444-4444-444444444444","firstName":"Lars","lastName":"Olsen","customerId":null}]""";
        var actions = new ErpTrafficActions(api.Client(), Loopback, Config()) { Random = new Random(1) };

        await actions.RunAsync(kind, Settings, CancellationToken.None);

        Assert.AreEqual(expected, api.Writes.Single().Route);
    }

    [TestMethod]
    public async Task A_CRM_user_orders_a_product_for_an_account_ERP_knows()
    {
        var api = new FakeApi();
        api.Lists["/api/accounts"] = """
            [{"id":"11111111-1111-1111-1111-111111111111","legalName":"Contoso A/S","erpCustomerId":null},
             {"id":"55555555-5555-5555-5555-555555555555","legalName":"Fabrikam ApS","erpCustomerId":"33333333-3333-3333-3333-333333333333"}]
            """;
        var actions = new CrmTrafficActions(api.Client(), Loopback, Config()) { Random = new Random(1) };

        var description = await actions.RunAsync(TrafficActionKind.OrderActivity, Settings, CancellationToken.None);

        var write = api.Writes.Single();
        Assert.AreEqual("POST /api/orders", write.Route);
        // ERP invoices its own customers only, so an order for an account it has never seen
        // would be cancelled every time.
        Assert.AreEqual("55555555-5555-5555-5555-555555555555", write.Body!["accountId"]!.GetValue<string>());
        Assert.IsNotNull(CrmErpDemo.Contracts.Demo.ProductCatalog.Find(write.Body["sku"]!.GetValue<string>()));
        Assert.IsTrue(write.Body["quantity"]!.GetValue<int>() is >= 1 and <= CrmTrafficActions.MaxOrderQuantity);
        StringAssert.Contains(description, "Fabrikam ApS", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task An_order_with_no_account_ERP_knows_creates_an_account_instead()
    {
        var api = new FakeApi();
        api.Lists["/api/accounts"] = """[{"id":"11111111-1111-1111-1111-111111111111","legalName":"Contoso A/S","erpCustomerId":null}]""";
        var actions = new CrmTrafficActions(api.Client(), Loopback, Config()) { Random = new Random(1) };

        await actions.RunAsync(TrafficActionKind.OrderActivity, Settings, CancellationToken.None);

        Assert.AreEqual("POST /api/accounts", api.Writes.Single().Route);
    }

    [TestMethod]
    public async Task An_ERP_user_restocks_the_item_that_is_lowest()
    {
        var api = new FakeApi();
        api.Lists["/api/items"] = """
            [{"sku":"CHAIR-01","name":"Office chair","onHand":40},
             {"sku":"DESK-02","name":"Height-adjustable desk","onHand":3},
             {"sku":"LAMP-03","name":"Desk lamp","onHand":120}]
            """;
        var actions = new ErpTrafficActions(api.Client(), Loopback, Config()) { Random = new Random(1) };

        var description = await actions.RunAsync(TrafficActionKind.OrderActivity, Settings, CancellationToken.None);

        var write = api.Writes.Single();
        Assert.AreEqual("POST /api/items/DESK-02/restock", write.Route);
        Assert.AreEqual(ErpTrafficActions.RestockQuantity, write.Body!["quantity"]!.GetValue<int>());
        StringAssert.Contains(description, "Height-adjustable desk", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task An_action_kind_an_API_does_not_know_is_an_error_not_another_action()
    {
        var api = new FakeApi();
        var unknown = (TrafficActionKind)999;

        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            new CrmTrafficActions(api.Client(), Loopback, Config()).RunAsync(unknown, Settings, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            new ErpTrafficActions(api.Client(), Loopback, Config()).RunAsync(unknown, Settings, CancellationToken.None));

        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    public void Everyday_traffic_includes_orders_and_an_import_does_not()
    {
        var everyday = Enumerable.Range(0, 1000).Select(i => TrafficMix.Pick(TrafficPattern.BusinessDay, i / 1000.0)).ToList();
        var import = Enumerable.Range(0, 1000).Select(i => TrafficMix.Pick(TrafficPattern.BatchImport, i / 1000.0)).ToList();

        // Orders are a small share: the entity sync stays what the traffic mostly shows.
        var orders = everyday.Count(k => k == TrafficActionKind.OrderActivity);
        Assert.IsTrue(orders is > 0 and <= 100, $"{orders} of 1000 everyday actions are orders");
        Assert.DoesNotContain(TrafficActionKind.OrderActivity, import);
        CollectionAssert.AreEquivalent(Enum.GetValues<TrafficActionKind>(), everyday.Distinct().ToArray());
    }

    [TestMethod]
    public async Task An_update_with_nothing_to_update_creates_instead()
    {
        var api = new FakeApi();
        var actions = new CrmTrafficActions(api.Client(), Loopback, Config()) { Random = new Random(1) };

        await actions.RunAsync(TrafficActionKind.AccountUpdate, Settings, CancellationToken.None);

        Assert.AreEqual("POST /api/accounts", api.Writes.Single().Route);
    }

    [TestMethod]
    public async Task Lists_are_read_one_page_of_live_rows_at_a_time()
    {
        var api = new FakeApi();
        var actions = new ErpTrafficActions(api.Client(), Loopback, Config()) { Random = new Random(1) };

        await actions.RunAsync(TrafficActionKind.AccountDelete, Settings, CancellationToken.None);

        Assert.AreEqual("/api/customers?deleted=false&page=1&pageSize=100", api.Reads.Single());
    }

    [TestMethod]
    public async Task Sloppy_data_entry_mistypes_the_country_on_about_one_in_five_crm_accounts()
    {
        var api = new FakeApi();
        var actions = new CrmTrafficActions(api.Client(), Loopback, Config()) { Random = new Random(7) };

        for (var i = 0; i < 300; i++)
        {
            await actions.RunAsync(TrafficActionKind.AccountCreate, Settings with { Sloppy = true }, CancellationToken.None);
        }

        var share = api.Writes.Count(w => w.Body!["countryCode"]!.GetValue<string>() == "UK") / 300.0;
        Assert.IsTrue(share is > 0.12 and < 0.28, $"{share:P0} of the accounts got UK.");
    }

    [TestMethod]
    public async Task Careful_data_entry_never_mistypes_the_country()
    {
        var api = new FakeApi();
        var actions = new CrmTrafficActions(api.Client(), Loopback, Config()) { Random = new Random(7) };

        for (var i = 0; i < 50; i++)
        {
            await actions.RunAsync(TrafficActionKind.AccountCreate, Settings, CancellationToken.None);
        }

        Assert.IsTrue(api.Writes.All(w => w.Body!["countryCode"]!.GetValue<string>() != "UK"));
    }

    [TestMethod]
    [DataRow("secret-key", "secret-key")]
    [DataRow(null, null)]
    public async Task The_service_key_is_sent_only_when_configured(string? key, string? expected)
    {
        var api = new FakeApi();
        var actions = new ErpTrafficActions(api.Client(), Loopback, Config(key)) { Random = new Random(1) };

        await actions.RunAsync(TrafficActionKind.AccountCreate, Settings, CancellationToken.None);

        Assert.AreEqual(expected, api.Writes.Single().ServiceKey);
    }

    [TestMethod]
    public async Task A_rejected_action_throws_with_the_status()
    {
        var api = new FakeApi { WriteStatus = HttpStatusCode.ServiceUnavailable };
        var actions = new ErpTrafficActions(api.Client(), Loopback, Config()) { Random = new Random(1) };

        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(
            () => actions.RunAsync(TrafficActionKind.AccountCreate, Settings, CancellationToken.None));

        StringAssert.Contains(error.Message, "503", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(new[] { "https://localhost:7001", "http://[::]:8080" }, "http://localhost:8080/")]
    [DataRow(new[] { "http://+:5080" }, "http://localhost:5080/")]
    [DataRow(new[] { "http://0.0.0.0:80" }, "http://localhost/")]
    [DataRow(new[] { "http://*:5090" }, "http://localhost:5090/")]
    [DataRow(new[] { "https://localhost:7001" }, "https://localhost:7001/")]
    public void The_loopback_address_is_the_first_http_listener_on_localhost(string[] addresses, string expected)
    {
        Assert.AreEqual(new Uri(expected), LoopbackAddress.Pick(addresses));
    }

    [TestMethod]
    public async Task The_admin_endpoint_reads_and_changes_the_traffic()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new TrafficState(TimeProvider.System));
        await using var app = builder.Build();
        app.MapGroup("/api/admin").MapTrafficEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();

        var initial = JsonNode.Parse(await client.GetStringAsync(new Uri("/api/admin/traffic", UriKind.Relative)))!;
        using var put = await client.PutAsync(
            new Uri("/api/admin/traffic", UriKind.Relative),
            new StringContent("""{"running":true,"settings":{"pattern":"BatchImport","peakPerMinute":120,"batchSize":20}}""", Encoding.UTF8, "application/json"));
        var changed = JsonNode.Parse(await put.Content.ReadAsStringAsync())!;
        using var invalid = await client.PutAsync(
            new Uri("/api/admin/traffic", UriKind.Relative),
            new StringContent("""{"running":true,"settings":{"pattern":"Nope"}}""", Encoding.UTF8, "application/json"));

        Assert.IsFalse(initial["running"]!.GetValue<bool>());
        Assert.AreEqual("BusinessDay", initial["settings"]!["pattern"]!.GetValue<string>());
        Assert.HasCount(48, initial["preview"]!.AsArray());
        Assert.AreEqual(HttpStatusCode.OK, put.StatusCode);
        Assert.IsTrue(changed["running"]!.GetValue<bool>());
        Assert.AreEqual("BatchImport", changed["settings"]!["pattern"]!.GetValue<string>());
        Assert.AreEqual(20, changed["settings"]!["batchSize"]!.GetValue<int>());
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [TestMethod]
    public async Task The_registration_resolves_the_generator_and_its_actions()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDemoTraffic<CrmTrafficActions>();
        await using var app = builder.Build();

        Assert.IsInstanceOfType<CrmTrafficActions>(app.Services.GetRequiredService<ITrafficActions>());
        Assert.ContainsSingle(app.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<TrafficGenerator>());
        Assert.IsFalse(app.Services.GetRequiredService<TrafficState>().Snapshot().Running, "Traffic starts stopped.");
    }

    private static readonly LoopbackAddress Loopback = new(() => new Uri("http://localhost:5080/"));

    private static IConfiguration Config(string? serviceKey = null) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Demo:ServiceKey"] = serviceKey })
            .Build();

    private sealed record Write(string Route, JsonNode? Body, string? ServiceKey);

    /// <summary>Answers list reads from <see cref="Lists"/> and records every write.</summary>
    private sealed class FakeApi : HttpMessageHandler
    {
        public Dictionary<string, string> Lists { get; } = [];

        public List<string> Reads { get; } = [];

        public List<Write> Writes { get; } = [];

        public HttpStatusCode WriteStatus { get; init; } = HttpStatusCode.OK;

        public HttpClient Client() => new(this);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                Reads.Add(request.RequestUri.PathAndQuery);
                return Json(HttpStatusCode.OK, Lists.GetValueOrDefault(path, "[]"));
            }

            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            var key = request.Headers.TryGetValues("X-Demo-Service-Key", out var values) ? values.Single() : null;
            Writes.Add(new Write($"{request.Method} {path}", body, key));
            var echo = body is JsonObject obj ? obj.DeepClone() : new JsonObject();
            echo["id"] ??= Guid.NewGuid().ToString();
            return Json(WriteStatus, echo.ToJsonString(JsonSerializerOptions.Web));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
