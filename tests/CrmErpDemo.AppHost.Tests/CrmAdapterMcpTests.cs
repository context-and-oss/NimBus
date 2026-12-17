#pragma warning disable CA1707, CA2007
extern alias CrmAdapter;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CrmErpDemo.Contracts.Events;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NimBus.Adapter.Mcp;
using NimBus.Core.Messages.PII;
using AccountUpsertPayload = CrmAdapter::Crm.Adapter.Clients.AccountUpsertPayload;
using ContactPayload = CrmAdapter::Crm.Adapter.Clients.ContactPayload;
using CrmAccountRecord = CrmAdapter::Crm.Adapter.Clients.CrmAccountRecord;
using CrmAdapterMcp = CrmAdapter::Crm.Adapter.AdapterMcp.CrmAdapterMcp;
using CrmAdapterSystem = CrmAdapter::Crm.Adapter.AdapterMcp.CrmAdapterSystem;
using CrmApiClient = CrmAdapter::Crm.Adapter.Clients.CrmApiClient;
using CrmContactRecord = CrmAdapter::Crm.Adapter.Clients.CrmContactRecord;
using CrmOrderRecord = CrmAdapter::Crm.Adapter.Clients.CrmOrderRecord;
using CrmModeProbe = CrmAdapter::Crm.Adapter.Clients.CrmModeProbe;
using ErrorModeClient = CrmAdapter::Crm.Adapter.Clients.ErrorModeClient;
using ICrmApiClient = CrmAdapter::Crm.Adapter.Clients.ICrmApiClient;
using IErrorModeClient = CrmAdapter::Crm.Adapter.Clients.IErrorModeClient;
using Tokens = CrmErpDemo.AppHost.Tests.ErpAdapterMcpTests.Tokens;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// The CRM adapter's MCP server: its view of CRM (accounts by ERP customer id,
/// contacts by id, the mapping of the events it handles, CRM's health), the call log on its CRM
/// client, and the endpoint that serves it, driven by the official MCP client.
/// </summary>
[TestClass]
public sealed class CrmAdapterMcpTests
{
    private const string ErpCustomerId = "e2a7c9d1-5b3f-4a6e-8d2c-7f1e0b9a6c02";
    private const string ContactId = "c1d2e3f4-a5b6-4c7d-8e9f-0a1b2c3d4e05";

    private static readonly string AccountJson = $$"""
        {"id":"6f1c0a5e-4b2d-4e8a-9c3f-1a2b3c4d5e01","legalName":"Contoso Nordics ApS","taxId":"DK12345678",
         "countryCode":"DK","erpCustomerId":"{{ErpCustomerId}}","erpCustomerNumber":"C-100245",
         "createdAt":"2026-11-25T09:00:00+00:00","updatedAt":null,"origin":"Crm","isDeleted":false}
        """;

    private static readonly string ContactJson = $$"""
        {"id":"{{ContactId}}","accountId":"6f1c0a5e-4b2d-4e8a-9c3f-1a2b3c4d5e01","firstName":"Mikkel","lastName":"Sørensen",
         "email":"mikkel.sorensen@contoso.example","phone":"+45 40 98 76 54",
         "createdAt":"2026-11-25T09:00:00+00:00","updatedAt":null,"origin":"Erp","isDeleted":false}
        """;

    private const string OrderId = "0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61";

    private static readonly string OrderJson = $$"""
        {"id":"{{OrderId}}","accountId":"6f1c0a5e-4b2d-4e8a-9c3f-1a2b3c4d5e01","sku":"CHAIR-01","quantity":4,"unitPrice":1295.00,
         "status":"Invoiced","statusReason":null,"invoiceNumber":"INV-200031",
         "createdAt":"2026-11-25T09:00:00+00:00","updatedAt":"2026-11-25T09:00:04+00:00"}
        """;

    // --- The system -------------------------------------------------------------------------

    [TestMethod]
    public async Task An_order_is_read_by_its_id()
    {
        var crm = new StubCrm();
        var system = new CrmAdapterSystem(Client(crm), new StubModes());

        var record = (CrmOrderRecord?)await system.GetRecordAsync("order", OrderId, CancellationToken.None);

        Assert.AreEqual($"/api/orders/{OrderId}", crm.Requests.Single().RequestUri!.AbsolutePath);
        Assert.IsNotNull(record);
        Assert.AreEqual("Invoiced", record.Status);
        Assert.AreEqual("INV-200031", record.InvoiceNumber);
        Assert.AreEqual(1295.00m, record.UnitPrice);
    }

    [TestMethod]
    public void The_server_offers_accounts_contacts_and_orders()
    {
        CollectionAssert.AreEqual(
            new[] { "account", "contact", "order" },
            new CrmAdapterSystem(Client(new StubCrm()), new StubModes()).Entities.ToArray());
    }

    [TestMethod]
    public async Task An_account_is_read_by_its_ERP_customer_id()
    {
        var crm = new StubCrm();
        var system = new CrmAdapterSystem(Client(crm), new StubModes());

        var record = (CrmAccountRecord?)await system.GetRecordAsync("account", ErpCustomerId, CancellationToken.None);

        Assert.AreEqual($"/api/accounts/external/{ErpCustomerId}", crm.Requests.Single().RequestUri!.AbsolutePath);
        Assert.IsNotNull(record);
        Assert.AreEqual("Contoso Nordics ApS", record.LegalName);
        Assert.AreEqual("DK12345678", record.TaxId);
        Assert.AreEqual("C-100245", record.ErpCustomerNumber);
        Assert.AreEqual(Guid.Parse(ErpCustomerId), record.ErpCustomerId);
    }

    [TestMethod]
    public async Task A_contact_is_read_by_its_id()
    {
        var crm = new StubCrm();
        var system = new CrmAdapterSystem(Client(crm), new StubModes());

        var record = (CrmContactRecord?)await system.GetRecordAsync("contact", ContactId, CancellationToken.None);

        Assert.AreEqual($"/api/contacts/{ContactId}", crm.Requests.Single().RequestUri!.AbsolutePath);
        Assert.IsNotNull(record);
        Assert.AreEqual("Mikkel", record.FirstName);
        Assert.AreEqual(Guid.Parse("6f1c0a5e-4b2d-4e8a-9c3f-1a2b3c4d5e01"), record.AccountId);
    }

    [TestMethod]
    [DataRow("account")]
    [DataRow("contact")]
    [DataRow("order")]
    public async Task A_record_CRM_does_not_have_is_no_record(string entity)
    {
        var system = new CrmAdapterSystem(Client(new StubCrm { Status = HttpStatusCode.NotFound }), new StubModes());

        Assert.IsNull(await system.GetRecordAsync(entity, ContactId, CancellationToken.None));
    }

    [TestMethod]
    [DataRow("account")]
    [DataRow("contact")]
    [DataRow("order")]
    public async Task A_key_that_is_not_a_guid_is_no_record_and_reaches_nothing(string entity)
    {
        var crm = new StubCrm();
        var system = new CrmAdapterSystem(Client(crm), new StubModes());

        Assert.IsNull(await system.GetRecordAsync(entity, "C-100245", CancellationToken.None));
        Assert.IsEmpty(crm.Requests);
    }

    [TestMethod]
    public async Task A_CRM_error_reaches_the_server_as_an_exception()
    {
        var system = new CrmAdapterSystem(Client(new StubCrm { Status = HttpStatusCode.InternalServerError }), new StubModes());

        await Assert.ThrowsAsync<Exception>(() => system.GetRecordAsync("account", ErpCustomerId, CancellationToken.None));
    }

    [TestMethod]
    [DataRow(typeof(CrmAccountRecord), nameof(CrmAccountRecord.TaxId), typeof(ErpCustomerCreated), nameof(ErpCustomerCreated.TaxId))]
    [DataRow(typeof(CrmContactRecord), nameof(CrmContactRecord.Email), typeof(ErpContactCreated), nameof(ErpContactCreated.Email))]
    [DataRow(typeof(CrmContactRecord), nameof(CrmContactRecord.Phone), typeof(ErpContactCreated), nameof(ErpContactCreated.Phone))]
    public void A_record_is_masked_as_the_events_that_fill_it(Type record, string property, Type @event, string eventProperty)
    {
        var onRecord = Sensitive(record, property);
        var onEvent = Sensitive(@event, eventProperty) ?? Sensitive(typeof(CrmAccountCreated), eventProperty);

        Assert.IsNotNull(onRecord, $"{record.Name}.{property} is not marked");
        Assert.IsNotNull(onEvent);
        Assert.AreEqual(onEvent.Mode, onRecord.Mode);
        Assert.AreEqual(onEvent.Reveal, onRecord.Reveal);
    }

    [TestMethod]
    [DataRow("ErpCustomerCreated", "account")]
    [DataRow("ErpCustomerUpdated", "account")]
    [DataRow("ErpCustomerDeleted", "account")]
    [DataRow("ErpContactCreated", "contact")]
    [DataRow("ErpContactUpdated", "contact")]
    [DataRow("ErpContactDeleted", "contact")]
    [DataRow("PartnerLeadSubmitted", "contact")]
    [DataRow("OrderStatusChanged", "order")]
    public void Every_event_type_the_adapter_handles_has_a_mapping(string eventTypeId, string entity)
    {
        var mapping = new CrmAdapterSystem(Client(new StubCrm()), new StubModes()).GetMapping(eventTypeId);

        Assert.IsNotNull(mapping, eventTypeId);
        Assert.IsNotEmpty(mapping.Fields, eventTypeId);
        Assert.AreEqual(entity, mapping.Settings["entity"], eventTypeId);
    }

    [TestMethod]
    public void Mapped_paths_are_properties_of_the_event()
    {
        var system = new CrmAdapterSystem(Client(new StubCrm()), new StubModes());
        foreach (var type in new[] { typeof(ErpCustomerCreated), typeof(ErpCustomerUpdated), typeof(ErpCustomerDeleted), typeof(ErpContactCreated), typeof(ErpContactUpdated), typeof(ErpContactDeleted), typeof(PartnerLeadSubmitted), typeof(OrderStatusChanged) })
        {
            foreach (var field in system.GetMapping(type.Name)!.Fields)
                Assert.IsNotNull(type.GetProperty(field.EventPath), $"{type.Name} has no {field.EventPath}");
        }
    }

    [TestMethod]
    public void The_mapping_of_ErpCustomerUpdated_names_each_CRM_field()
    {
        var mapping = new CrmAdapterSystem(Client(new StubCrm()), new StubModes()).GetMapping(nameof(ErpCustomerUpdated));

        Assert.IsNotNull(mapping);
        var fields = mapping.Fields.ToDictionary(f => f.EventPath, f => f.SystemField);
        Assert.AreEqual("ErpCustomerId", fields["ErpCustomerId"]);
        Assert.AreEqual("Id", fields["CrmAccountId"]);
        Assert.AreEqual("LegalName", fields["LegalName"]);
        Assert.AreEqual("TaxId", fields["TaxId"]);
        Assert.AreEqual("CountryCode", fields["CountryCode"]);
        Assert.AreEqual("ErpCustomerNumber", fields["CustomerNumber"]);
    }

    [TestMethod]
    public void An_event_type_the_adapter_does_not_handle_has_no_mapping()
    {
        Assert.IsNull(new CrmAdapterSystem(Client(new StubCrm()), new StubModes()).GetMapping(nameof(CrmAccountCreated)));
    }

    [TestMethod]
    public async Task CRM_is_healthy_when_it_answers_and_the_outage_is_off()
    {
        var health = await new CrmAdapterSystem(Client(new StubCrm()), new StubModes()).GetHealthAsync(CancellationToken.None);

        Assert.IsTrue(health.Reachable);
        Assert.IsNotNull(health.Message);
    }

    [TestMethod]
    public async Task CRM_with_the_outage_on_is_unreachable_and_says_so()
    {
        var modes = new StubModes { Probe = new CrmModeProbe(Reachable: true, Outage: true, Problem: null) };

        var health = await new CrmAdapterSystem(Client(new StubCrm()), modes).GetHealthAsync(CancellationToken.None);

        Assert.IsFalse(health.Reachable);
        StringAssert.Contains(health.Message, "outage", StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public async Task CRM_that_does_not_answer_is_unreachable_and_says_so()
    {
        var modes = new StubModes { Probe = new CrmModeProbe(Reachable: false, Outage: false, Problem: "crm-api did not answer (HttpRequestException)") };

        var health = await new CrmAdapterSystem(Client(new StubCrm()), modes).GetHealthAsync(CancellationToken.None);

        Assert.IsFalse(health.Reachable);
        StringAssert.Contains(health.Message, "did not answer", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task The_outage_probe_tells_an_unreachable_CRM_from_one_that_answers()
    {
        using var down = new HttpClient(new StubCrm { Throw = true }) { BaseAddress = new Uri("http://crm-api") };
        var unreachable = await new ErrorModeClient(down, NullLogger<ErrorModeClient>.Instance).ProbeAsync(CancellationToken.None);
        using var up = new HttpClient(new StubCrm { Outage = true }) { BaseAddress = new Uri("http://crm-api") };
        var inOutage = await new ErrorModeClient(up, NullLogger<ErrorModeClient>.Instance).ProbeAsync(CancellationToken.None);

        Assert.IsFalse(unreachable.Reachable);
        StringAssert.Contains(unreachable.Problem, "did not answer", StringComparison.Ordinal);
        Assert.DoesNotContain("crm-api:443", unreachable.Problem!, "Only the kind: the message names hosts.");
        Assert.IsTrue(inOutage.Reachable);
        Assert.IsTrue(inOutage.Outage);
    }

    // --- The call log -------------------------------------------------------------------------

    [TestMethod]
    [DataRow("/api/accounts/external/" + ErpCustomerId, ErpCustomerId)]
    [DataRow("/api/accounts/external/E2A7C9D1-5B3F-4A6E-8D2C-7F1E0B9A6C02", ErpCustomerId)]
    [DataRow("/api/accounts/external/" + ErpCustomerId + "/deleted", ErpCustomerId)]
    [DataRow("/api/accounts/external/not-a-guid", null)]
    [DataRow("/api/accounts/" + ErpCustomerId + "/link-erp", null)]
    [DataRow("/api/accounts/" + ErpCustomerId, null)]
    [DataRow("/api/contacts/upsert/" + ErpCustomerId, null)]
    [DataRow("/api/admin/error-mode", null)]
    public void The_account_key_is_the_ERP_customer_id_after_external(string path, string? expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri("https://crm-api"), path));

        Assert.AreEqual(expected, CrmAdapterMcp.AccountKey(request));
    }

    [TestMethod]
    [DataRow("/api/contacts/upsert/" + ContactId, ContactId)]
    [DataRow("/api/contacts/" + ContactId + "/deleted", ContactId)]
    [DataRow("/api/contacts/" + ContactId, ContactId)]
    [DataRow("/api/contacts/C1D2E3F4-A5B6-4C7D-8E9F-0A1B2C3D4E05", ContactId)]
    [DataRow("/api/contacts/not-a-guid", null)]
    [DataRow("/api/contacts/", null)]
    [DataRow("/api/accounts/external/" + ContactId, null)]
    public void The_contact_key_is_the_contact_id(string path, string? expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri("https://crm-api"), path));

        Assert.AreEqual(expected, CrmAdapterMcp.ContactKey(request));
    }

    [TestMethod]
    [DataRow("/api/orders/" + OrderId + "/status", OrderId)]
    [DataRow("/api/orders/0B6F3D52-7C1E-4F0A-9A57-3E2D1C4B5A61", OrderId)]
    [DataRow("/api/orders", null)]
    [DataRow("/api/orders/not-a-guid/status", null)]
    [DataRow("/api/contacts/" + OrderId, null)]
    public void The_order_key_is_the_order_id(string path, string? expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(new Uri("https://crm-api"), path));

        Assert.AreEqual(expected, CrmAdapterMcp.OrderKey(request));
    }

    [TestMethod]
    public async Task The_CRM_client_records_a_status_CRM_refused_under_the_order()
    {
        using var provider = Services(new StubCrm { Status = HttpStatusCode.NotFound, Reason = "Not Found" }, outage: false);
        var crm = provider.GetRequiredService<ICrmApiClient>();

        await Assert.ThrowsAsync<Exception>(() => crm.SetOrderStatusAsync(
            Guid.Parse(OrderId),
            new CrmAdapter::Crm.Adapter.Clients.OrderStatusPayload("Invoiced", "INV-200031", null, DateTimeOffset.UnixEpoch),
            CancellationToken.None));

        Assert.IsTrue(provider.GetRequiredService<AdapterCallLog>().TryGet("order", OrderId, out var call));
        Assert.AreEqual(404, call.StatusCode);
        Assert.AreEqual(AdapterCallOutcome.Failed, call.Outcome);
    }

    [TestMethod]
    public async Task The_CRM_client_records_its_calls_per_account_and_per_contact()
    {
        using var provider = Services(new StubCrm { Status = HttpStatusCode.UnprocessableEntity, Reason = "Unprocessable Entity" }, outage: false);
        var crm = provider.GetRequiredService<ICrmApiClient>();

        await Assert.ThrowsAsync<Exception>(() => crm.UpsertFromErpAsync(
            Guid.Parse(ErpCustomerId), new AccountUpsertPayload(null, "Contoso", null, "Denmark", "C-1"), CancellationToken.None));
        await Assert.ThrowsAsync<Exception>(() => crm.UpsertContactAsync(
            Guid.Parse(ContactId), new ContactPayload(null, "Mikkel", "Sørensen", null, null), CancellationToken.None));

        var log = provider.GetRequiredService<AdapterCallLog>();
        Assert.IsTrue(log.TryGet("account", ErpCustomerId, out var account));
        Assert.AreEqual(422, account.StatusCode);
        Assert.AreEqual(AdapterCallOutcome.Failed, account.Outcome);
        Assert.AreEqual("Unprocessable Entity", account.Message);
        Assert.IsTrue(log.TryGet("contact", ContactId, out var contact));
        Assert.AreEqual(422, contact.StatusCode);
        Assert.IsFalse(log.TryGet("contact", ErpCustomerId, out _));
    }

    [TestMethod]
    public async Task The_call_log_sees_the_outage_simulation()
    {
        var crm = new StubCrm();
        using var provider = Services(crm, outage: true);

        await Assert.ThrowsAsync<Exception>(() => provider.GetRequiredService<ICrmApiClient>()
            .MarkAccountByErpIdDeletedAsync(Guid.Parse(ErpCustomerId), CancellationToken.None));

        Assert.IsTrue(provider.GetRequiredService<AdapterCallLog>().TryGet("account", ErpCustomerId, out var call));
        Assert.AreEqual(503, call.StatusCode);
        Assert.IsEmpty(crm.Requests, "The outage answers before crm-api is called.");
    }

    // --- Version ----------------------------------------------------------------------------

    [TestMethod]
    public void The_adapter_build_carries_its_commit_for_adapter_get_health()
    {
        // The adapter is the entry assembly; adapter_get_health reports the part of its
        // informational version after '+'.
        var informational = typeof(CrmAdapterSystem).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion;

        StringAssert.Matches(informational, new System.Text.RegularExpressions.Regex(@"\+[0-9a-f]{40}$"), informational);
    }

    // --- Registration ------------------------------------------------------------------------

    [TestMethod]
    public void Without_a_tenant_and_audience_the_server_is_not_registered()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AdapterMcp:Audience"] = Tokens.Audience }).Build();

        Assert.IsFalse(CrmAdapterMcp.AddServer(services, configuration));
        Assert.IsFalse(services.Any(s => s.ServiceType == typeof(AdapterMcpHandler)));
    }

    // --- The endpoint, through the official MCP client -----------------------------------------

    [TestMethod]
    public async Task The_endpoint_serves_the_CRM_adapter_tools_to_an_MCP_client()
    {
        await using var host = await McpHost.StartAsync(new StubCrm(), configured: true);
        await using var client = await host.ConnectAsync();

        var tools = await client.ListToolsAsync();
        CollectionAssert.AreEquivalent(
            new[] { "adapter_get_record", "adapter_get_mapping", "adapter_get_last_call", "adapter_get_health" },
            tools.Select(t => t.Name).ToArray());

        var account = Structured(await client.CallToolAsync("adapter_get_record", new Dictionary<string, object?> { ["entity"] = "account", ["key"] = ErpCustomerId }));
        Assert.IsTrue(account.GetProperty("found").GetBoolean());
        Assert.AreEqual("Contoso Nordics ApS", account.GetProperty("record").GetProperty("legalName").GetString());
        Assert.AreEqual("******5678", account.GetProperty("record").GetProperty("taxId").GetString());

        var contact = Structured(await client.CallToolAsync("adapter_get_record", new Dictionary<string, object?> { ["entity"] = "contact", ["key"] = ContactId }));
        Assert.IsTrue(contact.GetProperty("found").GetBoolean());
        Assert.AreNotEqual("mikkel.sorensen@contoso.example", contact.GetProperty("record").GetProperty("email").GetString());
        StringAssert.EndsWith(contact.GetProperty("record").GetProperty("phone").GetString(), "54", StringComparison.Ordinal);
        Assert.AreNotEqual("+45 40 98 76 54", contact.GetProperty("record").GetProperty("phone").GetString());

        var last = Structured(await client.CallToolAsync("adapter_get_last_call", new Dictionary<string, object?> { ["entity"] = "account", ["key"] = ErpCustomerId }));
        Assert.IsTrue(last.GetProperty("found").GetBoolean());
        Assert.AreEqual(200, last.GetProperty("statusCode").GetInt32());

        var mapping = Structured(await client.CallToolAsync("adapter_get_mapping", new Dictionary<string, object?> { ["eventTypeId"] = "ErpCustomerUpdated" }));
        Assert.IsTrue(mapping.GetProperty("known").GetBoolean());

        var health = Structured(await client.CallToolAsync("adapter_get_health", new Dictionary<string, object?>()));
        Assert.IsTrue(health.GetProperty("reachable").GetBoolean());
    }

    [TestMethod]
    public async Task The_endpoint_refuses_a_caller_without_a_token()
    {
        await using var host = await McpHost.StartAsync(new StubCrm(), configured: true);

        using var response = await host.PostAsync(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task The_endpoint_answers_404_when_the_server_is_not_configured()
    {
        await using var host = await McpHost.StartAsync(new StubCrm(), configured: false);

        using var response = await host.PostAsync(Tokens.Create());

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static SensitiveAttribute? Sensitive(Type type, string property)
        => type.GetProperty(property)?.GetCustomAttributes(typeof(SensitiveAttribute), true).Cast<SensitiveAttribute>().SingleOrDefault();

    private static JsonElement Structured(CallToolResult result)
    {
        Assert.AreNotEqual(true, result.IsError, result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    private static CrmApiClient Client(StubCrm crm) => new(new HttpClient(crm) { BaseAddress = new Uri("http://crm-api") });

    /// <summary>The adapter's own CRM client registration, over a stub CRM and a fixed outage flag.</summary>
    private static ServiceProvider Services(StubCrm crm, bool outage)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IErrorModeClient>(new StubModes { Probe = new CrmModeProbe(true, outage, null) });
        CrmAdapterMcp.AddCrmApiClient(services, "http://crm-api").ConfigurePrimaryHttpMessageHandler(() => crm);
        return services.BuildServiceProvider();
    }

    /// <summary>crm-api as the adapter sees it: one account, one contact, the outage flag.</summary>
    internal sealed class StubCrm : HttpMessageHandler
    {
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        public string? Reason { get; init; }

        public bool Outage { get; init; }

        public bool Throw { get; init; }

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Throw)
                throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (crm-api:443)");

            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/api/admin/", StringComparison.Ordinal))
                return Task.FromResult(Json($$"""{"enabled":{{(Outage ? "true" : "false")}},"changedAt":"2026-11-25T09:00:00+00:00"}"""));

            var body = path.StartsWith("/api/contacts/", StringComparison.Ordinal) ? ContactJson
                : path.StartsWith("/api/orders/", StringComparison.Ordinal) ? OrderJson
                : AccountJson;
            var response = Status == HttpStatusCode.OK ? Json(body) : new HttpResponseMessage(Status) { Content = new StringContent("{}") };
            if (Reason is not null)
                response.ReasonPhrase = Reason;
            return Task.FromResult(response);
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    internal sealed class StubModes : IErrorModeClient
    {
        public CrmModeProbe Probe { get; init; } = new(Reachable: true, Outage: false, Problem: null);

        public Task<bool> IsErrorModeEnabledAsync(CancellationToken cancellationToken) => Task.FromResult(Probe.Outage);

        public Task<CrmModeProbe> ProbeAsync(CancellationToken cancellationToken) => Task.FromResult(Probe);
    }

    /// <summary>The adapter's registration and its own endpoint mapping, on a TestServer.</summary>
    private sealed class McpHost : IAsyncDisposable
    {
        private readonly IHost _host;

        private McpHost(IHost host) => _host = host;

        private TestServer Server => _host.GetTestServer();

        public static async Task<McpHost> StartAsync(StubCrm crm, bool configured)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configured ? Tokens.Settings() : [])
                .Build();
            var host = await new HostBuilder()
                .ConfigureWebHost(web =>
                {
                    web.UseTestServer();
                    web.ConfigureServices(services =>
                    {
                        services.AddLogging();
                        services.AddRouting();
                        services.AddSingleton<IErrorModeClient>(new StubModes());
                        CrmAdapterMcp.AddCrmApiClient(services, "http://crm-api").ConfigurePrimaryHttpMessageHandler(() => crm);
                        if (CrmAdapterMcp.AddServer(services, configuration))
                            services.Replace(ServiceDescriptor.Singleton(Tokens.Validator()));
                    });
                    web.Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints => CrmAdapterMcp.MapServer(endpoints));
                    });
                })
                .StartAsync();
            return new McpHost(host);
        }

        public async Task<McpClient> ConnectAsync()
        {
            var http = Server.CreateClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Tokens.Create());
            var transport = new HttpClientTransport(
                new HttpClientTransportOptions { Endpoint = new Uri(Server.BaseAddress, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
                http,
                NullLoggerFactory.Instance,
                ownsHttpClient: true);
            return await McpClient.CreateAsync(transport);
        }

        public async Task<HttpResponseMessage> PostAsync(string? token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var client = Server.CreateClient();
            return await client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }
}
