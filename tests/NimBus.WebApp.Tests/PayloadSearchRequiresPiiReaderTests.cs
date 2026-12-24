#pragma warning disable CA1707, CA2007
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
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

/// <summary>Who may search an endpoint's events by payload, and what the audit row of such a search records.</summary>
[TestClass]
public class PayloadSearchRequiresPiiReaderTests
{
    private const string Term = "needle";

    public static IEnumerable<object[]> EveryRefusal =>
        from role in new[] { AccessRole.Reader, AccessRole.Contributor, AccessRole.Owner }
        from endpoint in AllEndpoints
        select new object[] { role, endpoint.Id };

    public static IEnumerable<object[]> EveryEndpoint => AllEndpoints.Select(e => new object[] { e.Id });

    private static Endpoint[] AllEndpoints => [new PublicEndpoint(), new PrivateEndpoint(), new DynamicEndpoint(), new EmptyEndpoint()];

    [TestMethod]
    [DynamicData(nameof(EveryRefusal))]
    public async Task Without_PiiReader_no_role_searches_by_payload(AccessRole role, string endpointId)
    {
        var h = new Harness(role, pii: false);

        // Any casing names the endpoint; the audit row carries its canonical id.
        var result = await h.Search(endpointId.ToUpperInvariant(), Term, continuationToken: "position");

        Assert.IsNull(result.Value);
        AssertRefused(result.Result, endpointId);
        Assert.IsNull(h.Store.Filter, "The store must not be asked.");
        var (audit, data) = await h.SingleAudit();
        Assert.IsTrue(audit.Audit.AccessDenied);
        Assert.AreEqual(endpointId, audit.EndpointId);
        Assert.AreEqual("position", (string?)data["continuationToken"]);
        AssertRecordsHashOnly(data);
    }

    [TestMethod]
    [DynamicData(nameof(EveryEndpoint))]
    public async Task A_PiiReader_searches_every_contract(string endpointId)
    {
        var h = new Harness(AccessRole.Reader, pii: true);

        var result = await h.Search(endpointId, Term, continuationToken: "0");

        Assert.IsNotNull(result.Value);
        Assert.AreEqual(Term, h.Store.Filter!.Payload);
        Assert.IsTrue(h.Store.Filter.EventTypeId is null or { Count: 0 }, "The search is not narrowed to some event types.");
        var (audit, data) = await h.SingleAudit();
        Assert.IsFalse(audit.Audit.AccessDenied);
        AssertRecordsHashOnly(data);
    }

    [TestMethod]
    [DataRow(false, null)]
    [DataRow(false, "")]
    [DataRow(false, "  ")]
    [DataRow(true, "  ")]
    public async Task A_blank_term_counts_as_none(bool pii, string? term)
    {
        var h = new Harness(AccessRole.Reader, pii);

        var result = await h.Search(nameof(PrivateEndpoint), term);

        Assert.IsNotNull(result.Value);
        Assert.IsNull(h.Store.Filter!.Payload);
    }

    // The endpoint read check runs first, so a caller who cannot read the endpoint gets the same
    // ForbidResult regardless of PiiReader and learns nothing new from a payload term.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task An_unreadable_endpoint_stays_forbidden_and_audits_a_hash_of_the_term(bool pii)
    {
        var h = new Harness(AccessRole.None, pii);

        var result = await h.Search(nameof(PublicEndpoint).ToUpperInvariant(), Term);

        Assert.IsNull(result.Value);
        Assert.IsInstanceOfType<ForbidResult>(result.Result);
        Assert.IsNull(h.Store.Filter, "The store must not be asked.");
        var (audit, data) = await h.SingleAudit();
        Assert.IsTrue(audit.Audit.AccessDenied);
        Assert.AreEqual(nameof(PublicEndpoint), audit.EndpointId);
        AssertRecordsHashOnly(data);
    }

    [TestMethod]
    public async Task An_unknown_endpoint_stays_not_found()
    {
        var h = new Harness(AccessRole.Reader, pii: false);

        var result = await h.Search("NoSuchEndpoint", Term);

        Assert.IsNull(result.Value);
        Assert.IsInstanceOfType<NotFoundObjectResult>(result.Result);
        Assert.IsNull(h.Store.Filter, "The store must not be asked.");
        Assert.AreEqual(0, await h.AuditCount());
    }

    // The audit log cuts Data at a fixed length, so payloadHash comes first in eventFilter.
    [TestMethod]
    public async Task The_hash_survives_a_filter_larger_than_an_audit_row()
    {
        var h = new Harness(AccessRole.Owner, pii: false);
        var eventTypes = Enumerable.Range(0, 400).Select(i => $"SomeLongEventTypeName{i}").ToList();

        var result = await h.Search(nameof(PublicEndpoint), Term, eventTypeIds: eventTypes);

        AssertRefused(result.Result, nameof(PublicEndpoint));
        var data = await h.SingleAuditData();
        Assert.IsTrue(data.Length > AuditLogService.DataTruncationLimit, "The filter must be large enough to be cut.");
        StringAssert.Contains(data, $"\"payloadHash\":\"{OperatorPayloadEdit.Hash(Term)}\"", StringComparison.Ordinal);
        Assert.IsFalse(data.Contains(Term, StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task The_hash_survives_a_long_continuation_token()
    {
        var h = new Harness(AccessRole.Owner, pii: false);

        var result = await h.Search(nameof(PublicEndpoint), Term, continuationToken: new string('t', 5000));

        AssertRefused(result.Result, nameof(PublicEndpoint));
        var data = await h.SingleAuditData();
        Assert.IsTrue(data.Length > AuditLogService.DataTruncationLimit, "The token must be long enough to be cut.");
        StringAssert.Contains(data, $"\"payloadHash\":\"{OperatorPayloadEdit.Hash(Term)}\"", StringComparison.Ordinal);
        Assert.IsFalse(data.Contains(Term, StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertRefused(ActionResult? result, string endpointId)
    {
        Assert.IsInstanceOfType<ObjectResult>(result);
        var refusal = (ObjectResult)result!;
        Assert.AreEqual(StatusCodes.Status403Forbidden, refusal.StatusCode);
        Assert.IsInstanceOfType<Api.ProblemDetails>(refusal.Value);
        var problem = (Api.ProblemDetails)refusal.Value!;
        Assert.AreEqual("PayloadSearchRequiresPiiReader", problem.Code);
        StringAssert.Contains(problem.Detail, "PiiReader", StringComparison.Ordinal);
        StringAssert.Contains(problem.Detail, "Access Control", StringComparison.Ordinal);
        Assert.IsFalse(problem.Detail.Contains(endpointId, StringComparison.OrdinalIgnoreCase), "The refusal is the same for every endpoint and names none.");
        Assert.IsFalse(problem.Detail.Contains(Term, StringComparison.Ordinal));
    }

    // The audit log cuts long data at the end, so eventFilter and the hash of the term come first.
    private static void AssertRecordsHashOnly(JObject data)
    {
        Assert.AreEqual("eventFilter", data.Properties().First().Name);
        var filter = (JObject)data["eventFilter"]!;
        Assert.AreEqual("payloadHash", filter.Properties().First().Name);
        Assert.AreEqual(OperatorPayloadEdit.Hash(Term), (string?)filter["payloadHash"]);
        Assert.IsNull(filter["payload"]);
        Assert.AreEqual("s-1", (string?)filter["sessionId"], "The other filter fields are still recorded.");
    }

    private sealed class Harness
    {
        private readonly InMemoryMessageStore _inner = new();
        private readonly EventImplementation _sut;

        public PayloadSearchPolicyTests.SearchStore Store { get; }

        public Harness(AccessRole role, bool pii)
        {
            var platform = new EveryEndpointPlatform();
            var trackingStore = DispatchProxy.Create<IMessageTrackingStore, PayloadSearchPolicyTests.SearchStore>();
            Store = (PayloadSearchPolicyTests.SearchStore)trackingStore;
            Store.Inner = _inner;
            var masker = new EventJsonMasker(platform);
            _sut = new EventImplementation(null!, platform, null!, null!, NullLogger<EventImplementation>.Instance, trackingStore,
                new RoleAuthorization(role, pii), null!, null!, new AuditLogService(NullLogger<AuditLogService>.Instance, _inner), null!,
                new HttpContextAccessor { HttpContext = new DefaultHttpContext() }, new PayloadRedaction(masker), masker);
        }

        public Task<ActionResult<Api.SearchResponse>> Search(
            string endpointId,
            string? term,
            string? continuationToken = null,
            List<string>? eventTypeIds = null) =>
            _sut.PostApiEventEndpointIdGetByFilterAsync(new Api.SearchRequest
            {
                EventFilter = new Api.EventFilter { Payload = term, SessionId = "s-1", EventTypeId = eventTypeIds ?? [] },
                ContinuationToken = continuationToken,
                MaxSearchItemsCount = 10,
            }, endpointId);

        public async Task<int> AuditCount() =>
            (await _inner.SearchAudits(new AuditFilter(), null, 10)).Audits.Count();

        public async Task<string> SingleAuditData() =>
            (await _inner.SearchAudits(new AuditFilter(), null, 10)).Audits.Single().Audit.Data!;

        public async Task<(AuditSearchItem Audit, JObject Data)> SingleAudit()
        {
            var audit = (await _inner.SearchAudits(new AuditFilter(), null, 10)).Audits.Single();
            return (audit, JObject.Parse(audit.Audit.Data!));
        }
    }

    private sealed class PublicEndpoint : Endpoint { public PublicEndpoint() { Consumes<PayloadSearchPolicyTests.PublicEvent>(); } }
    private sealed class PrivateEndpoint : Endpoint { public PrivateEndpoint() { Consumes<PayloadSearchPolicyTests.PrivateEvent>(); } }
    private sealed class DynamicEndpoint : Endpoint { public DynamicEndpoint() { Consumes<PayloadSearchPolicyTests.DynamicEvent>(); } }
    private sealed class EmptyEndpoint : Endpoint { }
    private sealed class EveryEndpointPlatform : NimBus.Core.Platform
    {
        public EveryEndpointPlatform() { foreach (var endpoint in AllEndpoints) AddEndpoint(endpoint); }
    }

    private sealed class RoleAuthorization(AccessRole role, bool pii) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(role >= required);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(pii);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());
        public string? GetCurrentUserName() => "caller";
    }
}
