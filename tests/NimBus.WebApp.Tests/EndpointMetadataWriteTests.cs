#pragma warning disable CA1707, CA2007
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using ApiCorrectionSetting = NimBus.WebApp.ManagementApi.CorrectionSetting;
using ApiRecordBinding = NimBus.WebApp.ManagementApi.RecordBinding;
using ApiTechnicalContact = NimBus.WebApp.ManagementApi.TechnicalContact;

namespace NimBus.WebApp.Tests;

/// <summary>
/// <c>POST /api/v1/metadata/{endpointId}</c> edits an endpoint's ownership. It writes to the
/// endpoint in the route only, keeps the heartbeat and subscription state stored on the same
/// record, validates lengths against the SQL columns and records an audit row first.
/// </summary>
[TestClass]
public sealed class EndpointMetadataWriteTests
{
    private const string Endpoint = "ep-a";
    private const string Other = "ep-b";

    [TestMethod]
    public async Task The_write_keeps_the_heartbeat_and_subscription_state()
    {
        var store = new InMemoryMessageStore();
        await store.SetEndpointMetadata(new EndpointMetadata
        {
            EndpointId = Endpoint,
            IsHeartbeatEnabled = true,
            EndpointHeartbeatStatus = HeartbeatStatus.On,
            SubscriptionStatus = false,
            EndpointOwner = "Old owner",
        });
        var sut = CreateSut(store, new RecordingAudit());

        var result = await sut.PostMetadataEndpointAsync(Body(Endpoint, "New owner"), Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.AreEqual("New owner", stored!.EndpointOwner);
        Assert.IsTrue(stored.IsHeartbeatEnabled);
        Assert.AreEqual(HeartbeatStatus.On, stored.EndpointHeartbeatStatus);
        Assert.IsFalse(stored.SubscriptionStatus);
    }

    [TestMethod]
    public async Task A_body_naming_another_endpoint_is_refused_and_changes_nothing()
    {
        var store = new InMemoryMessageStore();
        await store.SetEndpointMetadata(new EndpointMetadata { EndpointId = Other, EndpointOwner = "B's owner" });
        var sut = CreateSut(store, new RecordingAudit());

        var result = await sut.PostMetadataEndpointAsync(Body(Other, "Someone else"), Endpoint);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.AreEqual("B's owner", (await store.GetEndpointMetadata(Other))!.EndpointOwner);
        Assert.IsNull(await store.GetEndpointMetadata(Endpoint));
    }

    [TestMethod]
    public async Task A_body_without_an_id_writes_to_the_route_endpoint()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());

        var result = await sut.PostMetadataEndpointAsync(Body(id: null, "Owner"), Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        Assert.AreEqual("Owner", (await store.GetEndpointMetadata(Endpoint))!.EndpointOwner);
    }

    [TestMethod]
    public async Task Missing_technical_contacts_are_stored_as_none()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.TechnicalContacts = null!;

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        Assert.AreEqual(0, (await store.GetEndpointMetadata(Endpoint))!.TechnicalContacts!.Count);
    }

    [TestMethod]
    [DataRow(201, 0, DisplayName = "owner too long")]
    [DataRow(0, 401, DisplayName = "email too long")]
    public async Task Values_longer_than_the_stored_columns_are_refused(int ownerLength, int emailLength)
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, new string('o', ownerLength));
        body.EndpointOwnerEmail = new string('e', emailLength);

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.IsNull(await store.GetEndpointMetadata(Endpoint));
    }

    [TestMethod]
    public async Task The_change_is_audited_with_the_values_before_and_after()
    {
        var store = new InMemoryMessageStore();
        await store.SetEndpointMetadata(new EndpointMetadata { EndpointId = Endpoint, EndpointOwner = "Old owner" });
        var audit = new RecordingAudit();
        var sut = CreateSut(store, audit);

        await sut.PostMetadataEndpointAsync(Body(Endpoint, "New owner"), Endpoint);

        var row = audit.Required.Single();
        Assert.AreEqual(MessageAuditType.UpdateEndpointMetadata, row.Type);
        Assert.AreEqual(Endpoint, row.EndpointId);
        StringAssert.Contains(row.Data, "Old owner");
        StringAssert.Contains(row.Data, "New owner");
    }

    [TestMethod]
    public async Task An_unwritable_audit_refuses_the_change()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit { Fail = true });

        var result = await sut.PostMetadataEndpointAsync(Body(Endpoint, "Owner"), Endpoint);

        Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, ((ObjectResult)result).StatusCode);
        Assert.IsNull(await store.GetEndpointMetadata(Endpoint));
    }

    [TestMethod]
    public async Task The_code_location_is_stored_trimmed()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.SourceSystem = " Dynamics 365 Sales ";
        body.RepositoryUrl = " https://github.com/example/crm-adapter ";
        body.TicketLinkTemplate = "https://github.com/example/crm-adapter/issues/{ticketId}";

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.AreEqual("Dynamics 365 Sales", stored!.SourceSystem);
        Assert.AreEqual("https://github.com/example/crm-adapter", stored.RepositoryUrl);
        Assert.AreEqual("https://github.com/example/crm-adapter/issues/{ticketId}", stored.TicketLinkTemplate);
    }

    [TestMethod]
    [DataRow("http://github.com/example/adapter", null, DisplayName = "repository over http")]
    [DataRow("https://user:secret@github.com/example/adapter", null, DisplayName = "repository with credentials")]
    [DataRow("https://github.com/example/adapter?token=1", null, DisplayName = "repository with a query string")]
    [DataRow("git@github.com:example/adapter.git", null, DisplayName = "repository over ssh")]
    [DataRow(null, "https://github.com/example/adapter/issues/1", DisplayName = "ticket link without the placeholder")]
    [DataRow(null, "javascript:alert({ticketId})", DisplayName = "ticket link that is not https")]
    public async Task An_unsafe_code_location_is_refused(string? repositoryUrl, string? ticketLinkTemplate)
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.RepositoryUrl = repositoryUrl!;
        body.TicketLinkTemplate = ticketLinkTemplate!;

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.IsNull(await store.GetEndpointMetadata(Endpoint));
    }

    [TestMethod]
    public async Task The_approval_expiry_is_stored_audited_and_cleared_by_leaving_it_out()
    {
        var store = new InMemoryMessageStore();
        var audit = new RecordingAudit();
        var sut = CreateSut(store, audit);
        var body = Body(Endpoint, "Owner");
        body.ApprovalExpiryHours = 24;

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        Assert.AreEqual(24, (await store.GetEndpointMetadata(Endpoint))!.ApprovalExpiryHours);
        StringAssert.Contains(audit.Required.Single().Data, "\"approvalExpiryHours\":24");

        // The write replaces the record: a body without it stores the default again.
        await sut.PostMetadataEndpointAsync(Body(Endpoint, "Owner"), Endpoint);
        Assert.IsNull((await store.GetEndpointMetadata(Endpoint))!.ApprovalExpiryHours);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-5)]
    [DataRow(721)]
    public async Task An_approval_expiry_outside_one_hour_to_thirty_days_is_refused(int hours)
    {
        var store = new InMemoryMessageStore();
        var audit = new RecordingAudit();
        var sut = CreateSut(store, audit);
        var body = Body(Endpoint, "Owner");
        body.ApprovalExpiryHours = hours;

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.IsNull(await store.GetEndpointMetadata(Endpoint));
        Assert.AreEqual(0, audit.Required.Count);
    }

    [TestMethod]
    public async Task The_adapter_address_and_record_bindings_are_stored_trimmed()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.AdapterMcpUrl = " https://erp-adapter.example.com/api/mcp ";
        body.RecordBindings = [Binding(" CrmAccountCreated ", " $.AccountId ", " customer ")];

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.AreEqual("https://erp-adapter.example.com/api/mcp", stored!.AdapterMcpUrl);
        var binding = stored.RecordBindings!.Single();
        Assert.AreEqual("CrmAccountCreated", binding.EventTypeId);
        Assert.AreEqual("$.AccountId", binding.PayloadPath);
        Assert.AreEqual("customer", binding.Entity);
    }

    [TestMethod]
    public async Task Missing_record_bindings_are_stored_as_none()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.RecordBindings = null!;

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        Assert.AreEqual(0, (await store.GetEndpointMetadata(Endpoint))!.RecordBindings!.Count);
    }

    [TestMethod]
    [DataRow("http://erp-adapter.example.com/api/mcp", DisplayName = "over http")]
    [DataRow("https://user:secret@erp-adapter.example.com/api/mcp", DisplayName = "with credentials")]
    [DataRow("https://erp-adapter.example.com/api/mcp?code=1", DisplayName = "with a query string")]
    [DataRow("erp-adapter.example.com/api/mcp", DisplayName = "not absolute")]
    public async Task An_unsafe_adapter_address_is_refused(string adapterMcpUrl)
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.AdapterMcpUrl = adapterMcpUrl;

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.IsNull(await store.GetEndpointMetadata(Endpoint));
    }

    [TestMethod]
    [DataRow("", "$.AccountId", "customer", DisplayName = "no event type")]
    [DataRow("CrmAccountCreated", "", "customer", DisplayName = "no path")]
    [DataRow("CrmAccountCreated", "AccountId", "customer", DisplayName = "path without $")]
    [DataRow("CrmAccountCreated", "$..AccountId", "customer", DisplayName = "recursive descent")]
    [DataRow("CrmAccountCreated", "$.Lines[0].Id", "customer", DisplayName = "array index")]
    [DataRow("CrmAccountCreated", "$.Lines[*].Id", "customer", DisplayName = "wildcard")]
    [DataRow("CrmAccountCreated", "$.AccountId", "", DisplayName = "no entity")]
    [DataRow("CrmAccountCreated", "$.AccountId", "customer record", DisplayName = "entity with a space")]
    public async Task An_invalid_record_binding_is_refused(string eventTypeId, string payloadPath, string entity)
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.RecordBindings = [Binding(eventTypeId, payloadPath, entity)];

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.IsNull(await store.GetEndpointMetadata(Endpoint));
    }

    [TestMethod]
    public async Task The_same_path_bound_twice_for_one_event_type_is_refused()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.RecordBindings =
        [
            Binding("CrmAccountCreated", "$.AccountId", "customer"),
            Binding("CrmAccountCreated", "$.accountId", "account"),
        ];

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
    }

    [TestMethod]
    public async Task The_adapter_address_and_bindings_are_audited()
    {
        var store = new InMemoryMessageStore();
        var audit = new RecordingAudit();
        var sut = CreateSut(store, audit);
        var body = Body(Endpoint, "Owner");
        body.AdapterMcpUrl = "https://erp-adapter.example.com/api/mcp";
        body.RecordBindings = [Binding("CrmAccountCreated", "$.AccountId", "customer")];

        await sut.PostMetadataEndpointAsync(body, Endpoint);

        var data = audit.Required.Single().Data;
        StringAssert.Contains(data, "https://erp-adapter.example.com/api/mcp");
        StringAssert.Contains(data, "$.AccountId");
        StringAssert.Contains(data, "customer");
    }

    [TestMethod]
    public async Task Correction_settings_are_stored_trimmed_with_their_evidence_source()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.RecordBindings = [Binding("CustomerCreated", "$.AccountId", "customer")];
        body.CorrectionSettings =
        [
            Correction(" CustomerCreated ", " $.CountryCode ", " $.AccountId ", " country "),
            Correction("CustomerCreated", "$.Address.Street"),
        ];

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        var stored = (await store.GetEndpointMetadata(Endpoint))!.CorrectionSettings!;
        Assert.AreEqual(2, stored.Count);
        var country = stored.Single(s => s.PayloadPath == "$.CountryCode");
        Assert.AreEqual("CustomerCreated", country.EventTypeId);
        Assert.AreEqual("$.AccountId", country.EvidenceRecordPath);
        Assert.AreEqual("country", country.EvidenceField);
        var street = stored.Single(s => s.PayloadPath == "$.Address.Street");
        Assert.IsNull(street.EvidenceRecordPath);
        Assert.IsNull(street.EvidenceField);
    }

    [TestMethod]
    public async Task Missing_correction_settings_are_stored_as_none()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.CorrectionSettings = null!;

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        Assert.AreEqual(0, (await store.GetEndpointMetadata(Endpoint))!.CorrectionSettings!.Count);
    }

    [TestMethod]
    [DataRow("", "$.CountryCode", null, null, DisplayName = "no event type")]
    [DataRow("CustomerCreated", "", null, null, DisplayName = "no path")]
    [DataRow("CustomerCreated", "$.Lines[0].Street", null, null, DisplayName = "array index")]
    [DataRow("CustomerCreated", "$.Cpr", null, null, DisplayName = "sensitive path")]
    [DataRow("CustomerCreated", "$.Address", null, null, DisplayName = "an object")]
    [DataRow("CustomerCreated", "$.Missing", null, null, DisplayName = "no such field")]
    [DataRow("UnknownEvent", "$.CountryCode", null, null, DisplayName = "event type not known")]
    [DataRow("CustomerCreated", "$.CountryCode", "$.AccountId", null, DisplayName = "evidence record without field")]
    [DataRow("CustomerCreated", "$.CountryCode", null, "country", DisplayName = "evidence field without record")]
    [DataRow("CustomerCreated", "$.CountryCode", "$.OtherId", "country", DisplayName = "evidence record not bound")]
    [DataRow("CustomerCreated", "$.CountryCode", "$.AccountId", "country code", DisplayName = "evidence field with a space")]
    public async Task An_invalid_correction_setting_is_refused(string eventTypeId, string payloadPath, string? evidenceRecordPath, string? evidenceField)
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.RecordBindings = [Binding("CustomerCreated", "$.AccountId", "customer")];
        body.CorrectionSettings = [Correction(eventTypeId, payloadPath, evidenceRecordPath, evidenceField)];

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.IsNull(await store.GetEndpointMetadata(Endpoint));
    }

    [TestMethod]
    public async Task Evidence_bound_to_the_record_of_another_event_type_is_refused()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.RecordBindings = [Binding("OtherCreated", "$.AccountId", "customer")];
        body.CorrectionSettings = [Correction("CustomerCreated", "$.CountryCode", "$.AccountId", "country")];

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
    }

    [TestMethod]
    public async Task The_same_correctable_path_twice_for_one_event_type_is_refused()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.CorrectionSettings =
        [
            Correction("CustomerCreated", "$.CountryCode"),
            Correction("customercreated", "$.countrycode"),
        ];

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
    }

    [TestMethod]
    public async Task A_correctable_path_is_stored_in_the_payload_spelling()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.CorrectionSettings = [Correction("CustomerCreated", "$.countrycode"), Correction("CustomerCreated", "$.address.street")];

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        var paths = (await store.GetEndpointMetadata(Endpoint))!.CorrectionSettings!.Select(s => s.PayloadPath).ToList();
        CollectionAssert.AreEquivalent(new[] { "$.CountryCode", "$.Address.Street" }, paths);
    }

    [TestMethod]
    public async Task A_stored_setting_of_an_event_type_no_longer_known_does_not_block_another_change()
    {
        var store = new InMemoryMessageStore();
        await store.SetEndpointMetadata(new EndpointMetadata
        {
            EndpointId = Endpoint,
            CorrectionSettings = [new NimBus.MessageStore.States.CorrectionSetting { EventTypeId = "RetiredEvent", PayloadPath = "$.Code" }],
        });
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "New owner");
        body.CorrectionSettings = [Correction("RetiredEvent", "$.Code")];

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.AreEqual("New owner", stored!.EndpointOwner);
        Assert.AreEqual("$.Code", stored.CorrectionSettings!.Single().PayloadPath);
    }

    [TestMethod]
    public async Task An_empty_correction_setting_is_refused()
    {
        var store = new InMemoryMessageStore();
        var sut = CreateSut(store, new RecordingAudit());
        var body = Body(Endpoint, "Owner");
        body.CorrectionSettings = [null!];

        var result = await sut.PostMetadataEndpointAsync(body, Endpoint);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
    }

    [TestMethod]
    public async Task Correction_settings_are_audited()
    {
        var store = new InMemoryMessageStore();
        var audit = new RecordingAudit();
        var sut = CreateSut(store, audit);
        var body = Body(Endpoint, "Owner");
        body.RecordBindings = [Binding("CustomerCreated", "$.AccountId", "customer")];
        body.CorrectionSettings = [Correction("CustomerCreated", "$.CountryCode", "$.AccountId", "country")];

        await sut.PostMetadataEndpointAsync(body, Endpoint);

        var data = audit.Required.Single().Data;
        StringAssert.Contains(data, "correctionSettings");
        StringAssert.Contains(data, "$.CountryCode");
        StringAssert.Contains(data, "country");
    }

    [TestMethod]
    public void Endpoint_metadata_changes_are_always_recorded()
        => Assert.IsTrue(AuditSettingsProvider.AlwaysRecorded.Contains(MessageAuditType.UpdateEndpointMetadata));

    private static Metadata Body(string? id, string owner) => new()
    {
        Id = id!,
        EndpointOwner = owner,
        EndpointOwnerTeam = "Team",
        EndpointOwnerEmail = "owner@example.com",
        TechnicalContacts = [new ApiTechnicalContact { Name = "Contact", Email = "contact@example.com" }],
    };

    private static ApiRecordBinding Binding(string eventTypeId, string payloadPath, string entity)
        => new() { EventTypeId = eventTypeId, PayloadPath = payloadPath, Entity = entity };

    private static ApiCorrectionSetting Correction(string eventTypeId, string payloadPath, string? evidenceRecordPath = null, string? evidenceField = null)
        => new() { EventTypeId = eventTypeId, PayloadPath = payloadPath, EvidenceRecordPath = evidenceRecordPath!, EvidenceField = evidenceField! };

    /// <summary>A nested object of <see cref="CustomerCreated"/>.</summary>
    public class CustomerAddress
    {
        public string Street { get; set; } = string.Empty;
    }

    /// <summary>The event type the correction settings name, known to <see cref="FakePlatform"/>.</summary>
    public class CustomerCreated : NimBus.Core.Events.Event
    {
        public string AccountId { get; set; } = string.Empty;

        public string CountryCode { get; set; } = string.Empty;

        [NimBus.Core.Messages.PII.Sensitive]
        public string Cpr { get; set; } = string.Empty;

        public CustomerAddress Address { get; set; } = new();

        public List<CustomerAddress> Lines { get; set; } = [];
    }

    private static EndpointImplementation CreateSut(InMemoryMessageStore store, RecordingAudit audit)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Environment"] = "dev" })
            .Build();

        return new EndpointImplementation(
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new FakePlatform(Endpoint, Other),
            configuration,
            store,
            store,
            store,
            serviceBusManagement: null!,
            new OwnerOfRouteEndpointOnly(),
            NullLogger<EndpointImplementation>.Instance,
            audit,
            new StoreResultCache(new MemoryCache(new MemoryCacheOptions())),
            PayloadRedactionTests.NewRedaction());
    }

    private sealed class RecordingAudit : IAuditLogService
    {
        public bool Fail { get; init; }

        public List<(MessageAuditType Type, string? EndpointId, string Data)> Required { get; } = [];

        public Task LogAuditAsync(
            MessageAuditType type,
            HttpContext context,
            bool accessDenied = false,
            string? data = null,
            string? eventId = null,
            string? endpointId = null,
            string? eventTypeId = null,
            string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task LogRequiredAuditAsync(
            MessageAuditType type,
            HttpContext context,
            string? data = null,
            string? eventId = null,
            string? endpointId = null,
            string? eventTypeId = null,
            CancellationToken cancellationToken = default)
        {
            if (Fail)
                throw new AuditUnavailableException();
            Required.Add((type, endpointId, data ?? string.Empty));
            return Task.CompletedTask;
        }
    }

    /// <summary>Owner of the route endpoint <see cref="Endpoint"/> only.</summary>
    private sealed class OwnerOfRouteEndpointOnly : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null)
            => Task.FromResult(endpointId == Endpoint);

        public Task<bool> CanReadPiiAsync() => Task.FromResult(false);

        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());

        public string GetCurrentUserName() => "test-user";
    }

    private sealed class FakePlatform(params string[] endpointIds) : IPlatform
    {
        public IEnumerable<IEndpoint> Endpoints { get; } = endpointIds.Select(id => (IEndpoint)new FakeEndpoint(id)).ToList();
        public IEnumerable<IEventType> EventTypes => [new EventType<CustomerCreated>()];
        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => [];
        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => [];
    }

    private sealed class FakeEndpoint(string id) : IEndpoint
    {
        public string Id { get; } = id;
        public string Name => Id;
        public string Description => string.Empty;
        public string Namespace => string.Empty;
        public string SecurityGroupName => string.Empty;
        public ISystem System => null!;
        public IEnumerable<IEventType> EventTypesProduced => [];
        public IEnumerable<IEventType> EventTypesConsumed => [];
        public IEnumerable<IRoleAssignment> RoleAssignments => [];
    }
}
