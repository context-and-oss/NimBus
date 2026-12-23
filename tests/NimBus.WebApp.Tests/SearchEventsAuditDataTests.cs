#pragma warning disable CA1707, CA2007
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;
using Api = NimBus.WebApp.ManagementApi;
using Endpoint = NimBus.Core.Endpoints.Endpoint;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Security review M2: the SearchEvents audit row is readable through the endpoint-scoped
/// audit search, so it records a SHA-256 of the payload search term rather than the term.
/// </summary>
[TestClass]
public class SearchEventsAuditDataTests
{
    private const string Term = "\"ssn\":\"123-45-6789\"";

    private InMemoryMessageStore _store = null!;
    private PayloadSearchPolicyTests.SearchStore _recording = null!;

    private async Task<(ActionResult<Api.SearchResponse> Result, Endpoint Endpoint)> Search(
        string? payload, bool sensitive = false, bool pii = true, bool reader = true, Endpoint? receiver = null)
    {
        Endpoint endpoint = receiver ?? (sensitive ? new Receiver<PayloadSearchPolicyTests.PrivateEvent>() : new Receiver<PayloadSearchPolicyTests.PublicEvent>());
        var platform = new SearchPlatform(endpoint);
        _store = new InMemoryMessageStore();
        var trackingStore = DispatchProxy.Create<IMessageTrackingStore, PayloadSearchPolicyTests.SearchStore>();
        _recording = (PayloadSearchPolicyTests.SearchStore)trackingStore;
        _recording.Inner = _store;
        var sut = new EventImplementation(null!, platform, null!, null!,
            NullLogger<EventImplementation>.Instance, trackingStore, new FixedAuthorization(pii, reader), null!, null!,
            new AuditLogService(NullLogger<AuditLogService>.Instance, _store), null!,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new PayloadRedaction(new EventJsonMasker(platform)), new EventJsonMasker(platform));
        var result = await sut.PostApiEventEndpointIdGetByFilterAsync(new Api.SearchRequest
        {
            EventFilter = new Api.EventFilter { Payload = payload, EventTypeId = [], ResolutionStatus = [Api.ResolutionStatus.Failed] },
            MaxSearchItemsCount = 25,
        }, endpoint.Id);
        return (result, endpoint);
    }

    private async Task<(string Raw, JObject EventFilter, bool AccessDenied)> SearchAuditRow(string endpointId)
    {
        var audits = await _store.SearchAudits(new AuditFilter { EndpointId = endpointId, AuditType = MessageAuditType.SearchEvents }, null, 10);
        var row = audits.Audits.Single();
        var data = JObject.Parse(row.Audit.Data!);
        Assert.AreEqual(25, (int?)data["maxSearchItemsCount"], "Other request fields are still recorded.");
        var filter = (JObject)data["eventFilter"]!;
        Assert.AreEqual(1, filter["resolutionStatus"]!.Count(), "Other filter fields are still recorded.");
        return (row.Audit.Data!, filter, row.Audit.AccessDenied);
    }

    private static void AssertHashedOnly(string raw, JObject filter)
    {
        Assert.IsFalse(raw.Contains("123-45-6789", StringComparison.Ordinal), "The audit row holds the search term.");
        Assert.IsTrue(filter["payload"] is null || filter["payload"]!.Type == JTokenType.Null);
        Assert.AreEqual(OperatorPayloadEdit.Hash(Term), (string?)filter["payloadHash"]);
    }

    [TestMethod]
    public async Task Successful_search_audits_a_hash_of_the_term_and_still_searches_by_the_term()
    {
        var (result, endpoint) = await Search(Term);

        Assert.IsNotNull(result.Value);
        Assert.AreEqual(Term, _recording.Filter!.Payload, "The store still receives the original term.");
        var (raw, filter, denied) = await SearchAuditRow(endpoint.Id);
        Assert.IsFalse(denied);
        AssertHashedOnly(raw, filter);
    }

    [TestMethod]
    public async Task Reader_denied_search_audits_a_hash_of_the_term()
    {
        var (result, endpoint) = await Search(Term, reader: false);

        Assert.IsInstanceOfType<ForbidResult>(result.Result);
        var (raw, filter, denied) = await SearchAuditRow(endpoint.Id);
        Assert.IsTrue(denied);
        AssertHashedOnly(raw, filter);
    }

    [TestMethod]
    public async Task Payload_policy_denied_search_audits_a_hash_of_the_term()
    {
        var (result, endpoint) = await Search(Term, sensitive: true, pii: false);

        Assert.IsInstanceOfType<ObjectResult>(result.Result);
        Assert.AreEqual(403, ((ObjectResult)result.Result!).StatusCode);
        var (raw, filter, denied) = await SearchAuditRow(endpoint.Id);
        Assert.IsTrue(denied);
        AssertHashedOnly(raw, filter);
    }

    [TestMethod]
    public async Task Reader_search_is_denied_and_audited_when_a_sensitive_member_is_no_longer_serialized()
    {
        var (result, endpoint) = await Search(Term, pii: false, receiver: new Receiver<PayloadSearchPolicyTests.JsonIgnoredEvent>());

        Assert.IsInstanceOfType<ObjectResult>(result.Result);
        Assert.AreEqual(403, ((ObjectResult)result.Result!).StatusCode);
        Assert.IsNull(_recording.Filter, "The store is not searched.");
        var (raw, filter, denied) = await SearchAuditRow(endpoint.Id);
        Assert.IsTrue(denied);
        AssertHashedOnly(raw, filter);
    }

    [TestMethod]
    public Task Reader_search_is_denied_and_audited_when_a_contract_cannot_be_resolved()
        => Reader_search_is_denied_and_audited(new Receiver<PayloadSearchPolicyMaskedShapeTests.ContractWithUnserializedMemberOfDuplicateJsonNames>());

    [TestMethod]
    public Task Reader_search_is_denied_and_audited_when_a_generic_member_expands_without_end()
        => Reader_search_is_denied_and_audited(new Receiver<PayloadSearchPolicyMaskedShapeTests.ExpandingGenericProperty>());

    private async Task Reader_search_is_denied_and_audited(Endpoint receiver)
    {
        var (result, endpoint) = await Search(Term, pii: false, receiver: receiver);

        Assert.IsInstanceOfType<ObjectResult>(result.Result);
        Assert.AreEqual(403, ((ObjectResult)result.Result!).StatusCode);
        Assert.IsNull(_recording.Filter, "The store is not searched.");
        var (raw, filter, denied) = await SearchAuditRow(endpoint.Id);
        Assert.IsTrue(denied);
        AssertHashedOnly(raw, filter);
    }

    [TestMethod]
    public async Task PiiReader_search_is_answered_when_a_sensitive_member_is_no_longer_serialized()
    {
        var (result, endpoint) = await Search(Term, pii: true, receiver: new Receiver<PayloadSearchPolicyTests.JsonIgnoredEvent>());

        Assert.IsNotNull(result.Value);
        Assert.AreEqual(Term, _recording.Filter!.Payload);
        Assert.AreEqual(0, _recording.Filter.EventTypeId!.Count, "A PiiReader's search is not narrowed to the catalog's types.");
        var (_, _, denied) = await SearchAuditRow(endpoint.Id);
        Assert.IsFalse(denied);
    }

    [TestMethod]
    [DataRow("", true)]
    [DataRow("   ", true)]
    [DataRow("\t\r\n", true)]
    [DataRow("   ", false)]
    public async Task Blank_term_is_not_sent_to_the_store(string payload, bool pii)
    {
        var (result, _) = await Search(payload, sensitive: true, pii: pii);

        Assert.IsNotNull(result.Value);
        Assert.IsNull(_recording.Filter!.Payload);
        Assert.AreEqual(0, _recording.Filter.EventTypeId!.Count, "Without a term the search is not narrowed.");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("   ")]
    public async Task Blank_term_records_no_hash(string? payload)
    {
        var (result, endpoint) = await Search(payload);

        Assert.IsNotNull(result.Value);
        var (_, filter, _) = await SearchAuditRow(endpoint.Id);
        Assert.IsTrue(filter["payloadHash"] is null || filter["payloadHash"]!.Type == JTokenType.Null);
        Assert.IsTrue(filter["payload"] is null || filter["payload"]!.Type == JTokenType.Null);
    }

    private sealed class Receiver<T> : Endpoint where T : IEvent, new()
    {
        public Receiver() { Consumes<T>(); }
    }

    private sealed class SearchPlatform : NimBus.Core.Platform
    {
        public SearchPlatform(Endpoint endpoint) { AddEndpoint(endpoint); }
    }

    private sealed class FixedAuthorization(bool pii, bool reader) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(reader);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(pii);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());
        public string? GetCurrentUserName() => "reader";
    }
}
