#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NimBus.Core.Messages.PII;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Insights;
using Api = NimBus.WebApp.ManagementApi;
using Endpoint = NimBus.Core.Endpoints.Endpoint;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Who may search failures by error text, on each of the three Failed page operations, and what
/// the audit row of such a search records.
/// </summary>
[TestClass]
public sealed class FailedErrorTextSearchTests
{
    private const string Term = "Jane Roe";
    private const string Search = "search";
    private const string Histogram = "histogram";
    private const string ErrorGroups = "error-groups";

    private static readonly Dictionary<string, Func<FailedImplementation, Api.FailedSearchFilter, Task<(ActionResult? Result, object? Value)>>> Routes = new()
    {
        [Search] = async (sut, filter) => Unpack(await sut.PostFailedSearchAsync(new Api.FailedSearchRequest { Filter = filter })),
        [Histogram] = async (sut, filter) => Unpack(await sut.PostFailedHistogramAsync(new Api.FailedHistogramRequest { Filter = filter })),
        [ErrorGroups] = async (sut, filter) => Unpack(await sut.PostFailedErrorGroupsAsync(new Api.FailedErrorGroupsRequest { Filter = filter })),
    };

    public static IEnumerable<object[]> EveryRoute => Routes.Keys.Select(route => new object[] { route });

    /// <summary>Every route, for each role and for an endpoint with and one without sensitive fields.</summary>
    public static IEnumerable<object[]> EveryRefusal =>
        from route in Routes.Keys
        from role in new[] { AccessRole.Reader, AccessRole.Contributor, AccessRole.Owner }
        from endpointId in new[] { nameof(PublicEndpoint), nameof(PrivateEndpoint) }
        select new object[] { route, role, endpointId };

    // ── Refused without PiiReader ──────────────────────────────────────────

    [TestMethod]
    [DynamicData(nameof(EveryRefusal))]
    public async Task Without_pii_reader_no_role_searches_by_error_text(string route, AccessRole role, string endpointId)
    {
        var h = new Harness(pii: false, role: role);

        // Any casing names the endpoint; the audit row carries its canonical id.
        var (result, value) = await Routes[route](h.Failed, Filter(Term, endpointId.ToUpperInvariant()));

        Assert.IsNull(value);
        AssertRefused(result);
        Assert.AreEqual(0, h.Recording.Calls, "The store must not be asked.");
        var (raw, filter, audit) = await h.SingleAuditAsync();
        Assert.IsTrue(audit.Audit.AccessDenied);
        Assert.AreEqual(endpointId, audit.EndpointId);
        AssertHashedOnly(raw, filter);
        Assert.AreEqual("s-1", (string?)filter["sessionId"], "The other filter fields are still recorded.");
    }

    [TestMethod]
    [DynamicData(nameof(EveryRoute))]
    public async Task A_refused_search_across_several_endpoints_is_audited_without_one(string route)
    {
        var h = new Harness(pii: false);

        var (result, _) = await Routes[route](h.Failed, Filter(Term, nameof(PublicEndpoint), nameof(PrivateEndpoint)));

        AssertRefused(result);
        Assert.AreEqual(0, h.Recording.Calls);
        var (raw, filter, audit) = await h.SingleAuditAsync();
        Assert.IsTrue(audit.Audit.AccessDenied);
        Assert.IsTrue(string.IsNullOrEmpty(audit.EndpointId));
        AssertHashedOnly(raw, filter);
    }

    [TestMethod]
    [DynamicData(nameof(EveryRoute))]
    public async Task A_search_across_every_readable_endpoint_is_refused(string route)
    {
        var h = new Harness(pii: false);

        var (result, _) = await Routes[route](h.Failed, Filter(Term));

        AssertRefused(result);
        Assert.AreEqual(0, h.Recording.Calls);
    }

    // The endpoints are checked first, so the answer about them does not depend on the term.
    [TestMethod]
    [DynamicData(nameof(EveryRoute))]
    public async Task An_unknown_endpoint_stays_a_bad_request(string route)
    {
        var h = new Harness(pii: false);

        var (result, _) = await Routes[route](h.Failed, Filter(Term, nameof(PublicEndpoint), "Nope"));

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.AreEqual("Unknown endpoint 'Nope'.", ((BadRequestObjectResult)result!).Value);
        Assert.AreEqual(0, h.Recording.Calls);
    }

    [TestMethod]
    [DataRow(Search, false)]
    [DataRow(Search, true)]
    [DataRow(Histogram, false)]
    [DataRow(Histogram, true)]
    [DataRow(ErrorGroups, false)]
    [DataRow(ErrorGroups, true)]
    public async Task An_unreadable_endpoint_stays_forbidden_and_audits_a_hash_of_the_term(string route, bool pii)
    {
        var h = new Harness(pii, unreadable: nameof(PublicEndpoint));

        var (result, _) = await Routes[route](h.Failed, Filter(Term, nameof(PrivateEndpoint), nameof(PublicEndpoint)));

        Assert.IsInstanceOfType<ForbidResult>(result);
        Assert.AreEqual(0, h.Recording.Calls);
        var (raw, filter, audit) = await h.SingleAuditAsync();
        Assert.IsTrue(audit.Audit.AccessDenied);
        Assert.AreEqual(nameof(PublicEndpoint), audit.EndpointId);
        AssertHashedOnly(raw, filter);
    }

    // ── Unchanged ──────────────────────────────────────────────────────────

    [TestMethod]
    [DynamicData(nameof(EveryRoute))]
    public async Task A_pii_reader_searches_every_endpoint_by_the_term_as_typed(string route)
    {
        var h = new Harness(pii: true);

        var (_, value) = await Routes[route](h.Failed, Filter(Term));

        Assert.IsNotNull(value);
        var asked = h.Recording.Filters.Single();
        Assert.AreEqual(Term, asked.ErrorText);
        Assert.HasCount(2, h.Recording.Scopes.Single());
    }

    [TestMethod]
    [DataRow(Search, null)]
    [DataRow(Search, "   ")]
    [DataRow(Histogram, null)]
    [DataRow(Histogram, "   ")]
    [DataRow(ErrorGroups, null)]
    [DataRow(ErrorGroups, "   ")]
    public async Task Without_a_term_every_other_filter_works_as_before(string route, string? term)
    {
        var h = new Harness(pii: false);

        var (_, value) = await Routes[route](h.Failed, Filter(term));

        Assert.IsNotNull(value);
        var asked = h.Recording.Filters.Single();
        Assert.IsNull(asked.ErrorText);
        Assert.AreEqual("s-1", asked.SessionId);
    }

    [TestMethod]
    [DynamicData(nameof(EveryRoute))]
    public async Task The_store_and_the_audit_row_use_the_term_without_surrounding_whitespace(string route)
    {
        var padded = $"  {Term}\t";
        var answered = new Harness(pii: true);
        await Routes[route](answered.Failed, Filter(padded));
        Assert.AreEqual(Term, answered.Recording.Filters.Single().ErrorText);

        var refused = new Harness(pii: false);
        await Routes[route](refused.Failed, Filter(padded));
        var (raw, filter, _) = await refused.SingleAuditAsync();
        AssertHashedOnly(raw, filter);
    }

    // ── Audit row ──────────────────────────────────────────────────────────

    [TestMethod]
    public async Task An_answered_histogram_writes_no_audit_row()
    {
        var h = new Harness(pii: true);

        var (_, value) = await Routes[Histogram](h.Failed, Filter(Term));

        Assert.IsNotNull(value);
        Assert.AreEqual(0, await h.AuditCountAsync());
    }

    // The audit log cuts Data at a fixed length, so the hash comes before the parts that can grow.
    [TestMethod]
    [DynamicData(nameof(EveryRoute))]
    public async Task The_hash_survives_a_filter_larger_than_an_audit_row(string route)
    {
        var h = new Harness(pii: false);
        var filter = Filter(Term, nameof(PublicEndpoint));
        filter.EventTypeId = Enumerable.Range(0, 400).Select(i => $"SomeLongEventTypeName{i}").ToList();

        await Routes[route](h.Failed, filter);

        var data = await h.SingleAuditDataAsync();
        Assert.IsTrue(data.Length > AuditLogService.DataTruncationLimit, "The filter must be large enough to be cut.");
        StringAssert.Contains(data, $"\"errorTextHash\":\"{OperatorPayloadEdit.Hash(Term)}\"", StringComparison.Ordinal);
        Assert.IsFalse(data.Contains(Term, StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    [DataRow(Search)]
    [DataRow(ErrorGroups)]
    public async Task An_answered_search_audits_a_hash_of_the_term(string route)
    {
        var h = new Harness(pii: true);

        await Routes[route](h.Failed, Filter(Term, nameof(PrivateEndpoint)));

        var (raw, filter, audit) = await h.SingleAuditAsync();
        Assert.IsFalse(audit.Audit.AccessDenied);
        AssertHashedOnly(raw, filter);
        Assert.AreEqual(nameof(PrivateEndpoint), (string?)filter["endpointIds"]!.Single(), "The other filter fields are still recorded.");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("   ")]
    public async Task Without_a_term_the_audit_row_has_no_hash(string? term)
    {
        var h = new Harness(pii: false);

        await Routes[Search](h.Failed, Filter(term));

        var (_, filter, _) = await h.SingleAuditAsync();
        Assert.IsTrue(IsAbsent(filter["errorTextHash"]));
        Assert.IsTrue(IsAbsent(filter["errorText"]));
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    private static (ActionResult? Result, object? Value) Unpack<T>(ActionResult<T> result) => (result.Result, result.Value);

    private static Api.FailedSearchFilter Filter(string? term, params string[] endpointIds) =>
        new() { ErrorText = term!, SessionId = "s-1", EndpointIds = endpointIds.ToList() };

    private static void AssertRefused(ActionResult? result)
    {
        Assert.IsInstanceOfType<ObjectResult>(result);
        var refused = (ObjectResult)result!;
        Assert.AreEqual(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.IsInstanceOfType<Api.ProblemDetails>(refused.Value);
        var problem = (Api.ProblemDetails)refused.Value!;
        Assert.AreEqual("ErrorTextSearchRequiresPiiReader", problem.Code);
        StringAssert.Contains(problem.Detail, "PiiReader", StringComparison.Ordinal);
        StringAssert.Contains(problem.Detail, "Access Control", StringComparison.Ordinal);
        Assert.IsFalse(problem.Detail.Contains("Endpoint", StringComparison.Ordinal), "The refusal is the same for every endpoint and names none.");
        Assert.IsFalse(problem.Detail.Contains(Term, StringComparison.Ordinal));
    }

    private static void AssertHashedOnly(string raw, JObject filter)
    {
        Assert.IsFalse(raw.Contains(Term, StringComparison.OrdinalIgnoreCase), "The audit row holds the search term.");
        Assert.IsTrue(IsAbsent(filter["errorText"]));
        Assert.AreEqual(OperatorPayloadEdit.Hash(Term), (string?)filter["errorTextHash"]);
    }

    private static bool IsAbsent(JToken? token) => token is null || token.Type == JTokenType.Null;

    private sealed class Harness
    {
        private readonly InMemoryMessageStore _store = new();

        public Harness(bool pii, string? unreadable = null, AccessRole role = AccessRole.Reader)
        {
            var platform = new SearchPlatform();
            Recording = FailedImplementationTests.RecordingStore.Wrap(_store, throwOn: null);
            Failed = new FailedImplementation(platform, (IMessageTrackingStore)(object)Recording, new Authorization(pii, unreadable, role),
                new AuditLogService(NullLogger<AuditLogService>.Instance, _store),
                new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
                new PayloadRedaction(new EventJsonMasker(platform), platform), NullLogger<FailedImplementation>.Instance,
                new FailedInsightsServiceTests.FakeEnrichment { IsEnabled = false }, FailedInsightsServiceTests.NewCache(),
                Options.Create(new FailedInsightsOptions()));
        }

        public FailedImplementation Failed { get; }
        public FailedImplementationTests.RecordingStore Recording { get; }

        public async Task<int> AuditCountAsync() =>
            (await _store.SearchAudits(new AuditFilter(), null, 10)).Audits.Count();

        /// <summary>The recorded text, which is no longer valid JSON once it is cut.</summary>
        public async Task<string> SingleAuditDataAsync() =>
            (await _store.SearchAudits(new AuditFilter(), null, 10)).Audits.Single().Audit.Data!;

        public async Task<(string Raw, JObject Filter, AuditSearchItem Audit)> SingleAuditAsync()
        {
            var audit = (await _store.SearchAudits(new AuditFilter(), null, 10)).Audits.Single();
            Assert.AreEqual(MessageAuditType.SearchEvents, audit.Audit.AuditType);
            return (audit.Audit.Data!, (JObject)JObject.Parse(audit.Audit.Data!)["filter"]!, audit);
        }
    }

    private sealed class Authorization(bool pii, string? unreadable, AccessRole role) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) =>
            Task.FromResult(required <= role && endpointId != unreadable);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(pii);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());
        public string? GetCurrentUserName() => "reader";
    }

    private sealed class SearchPlatform : NimBus.Core.Platform
    {
        public SearchPlatform()
        {
            AddEndpoint(new PublicEndpoint());
            AddEndpoint(new PrivateEndpoint());
        }
    }

    private sealed class PublicEndpoint : Endpoint
    {
        public PublicEndpoint() { Consumes<PayloadSearchPolicyTests.PublicEvent>(); }
    }

    private sealed class PrivateEndpoint : Endpoint
    {
        public PrivateEndpoint() { Consumes<PayloadSearchPolicyTests.PrivateEvent>(); }
    }
}
