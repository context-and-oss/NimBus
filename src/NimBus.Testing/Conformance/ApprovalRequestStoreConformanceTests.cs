#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.Testing.Conformance;

/// <summary>
/// Provider-agnostic conformance suite for <see cref="IApprovalRequestStore"/>, the approval
/// requests of Spec 051 §3. Every test scopes its requests by unique ids and endpoints, so a
/// shared backend may hold other rows.
/// </summary>
[TestClass]
public abstract class ApprovalRequestStoreConformanceTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly string _scope = Guid.NewGuid().ToString("N")[..12];

    /// <summary>A freshly initialized store.</summary>
    protected abstract IApprovalRequestStore CreateStore();

    private string Endpoint => "endpoint-" + _scope;

    private string Id(string suffix) => $"{_scope}{suffix}".PadRight(32, '0')[..32];

    private ApprovalRequest New(string suffix, string eventId = "event-1", Action<ApprovalRequest>? configure = null)
    {
        var request = new ApprovalRequest
        {
            RequestId = Id(suffix),
            EndpointId = Endpoint,
            EventId = eventId,
            SessionId = "session",
            EventTypeId = "CustomerCreated",
            MessageId = "failed-attempt",
            TenantId = "tenant",
            Caller = "caller-" + _scope,
            ClientId = "client-" + _scope,
            IsWorkload = true,
            RequestedBy = "app:client",
            IdempotencyKey = Guid.NewGuid().ToString(),
            ContentHash = "hash",
            Summary = "The country code is not an ISO code.",
            Fields =
            [
                new ApprovalSuspectField { Path = "$.CountryCode", Reason = "Not an ISO code." },
            ],
            State = ApprovalRequestState.Pending,
            CreatedAtUtc = T0,
            UpdatedAtUtc = T0,
            ExpiresAtUtc = T0.AddDays(3),
            // Far ahead, so a store that expires items itself keeps them for the test.
            PurgeAtUtc = DateTime.UtcNow.AddDays(30),
            TimeToLiveSeconds = 30 * 24 * 3600,
        };
        configure?.Invoke(request);
        return request;
    }

    private static async Task<ApprovalRequest> CreateAsync(IApprovalRequestStore store, ApprovalRequest request)
    {
        var result = await store.TryCreateApprovalRequest(request);
        Assert.AreEqual(ApprovalRequestCreateOutcome.Created, result.Outcome);
        return result.Request;
    }

    private static async Task<ApprovalRequest> DecideAsync(IApprovalRequestStore store, ApprovalRequest request, ApprovalRequestState state)
    {
        var version = request.Version;
        request.State = state;
        request.DecidedBy = "reviewer@example.com";
        request.DecidedAtUtc = T0.AddHours(1);
        request.UpdatedAtUtc = T0.AddHours(1);
        Assert.IsTrue(await store.TryUpdateApprovalRequest(request, version));
        return request;
    }

    [TestMethod]
    public async Task Create_then_get_round_trips_every_field()
    {
        var store = CreateStore();
        var request = New("a", configure: r =>
        {
            r.Fields =
            [
                new ApprovalSuspectField
                {
                    Path = "$.CountryCode",
                    Reason = "Not an ISO code.",
                    EvidenceEntity = "customer",
                    EvidenceField = "country",
                    EvidenceRecordPath = "$.AccountId",
                    EvidenceValue = "DK",
                    EvidenceReadAtUtc = T0.AddMinutes(-5),
                },
                new ApprovalSuspectField { Path = "$.Address.City", Reason = "Empty." },
            ];
            r.State = ApprovalRequestState.Approved;
            r.DecidedBy = "reviewer@example.com";
            r.DecidedAtUtc = T0.AddHours(2);
            r.Note = "Checked against the CRM.";
            r.Values = [new ApprovalFieldValue { Path = "$.CountryCode", Value = "DK" }];
            r.OperationId = "0123456789abcdef0123456789abcdef";
            r.LeaseUntilUtc = T0.AddHours(2).AddMinutes(2);
            r.Detail = "detail";
        });

        var created = await store.TryCreateApprovalRequest(request);
        var read = await store.GetApprovalRequest(request.RequestId);

        Assert.AreEqual(ApprovalRequestCreateOutcome.Created, created.Outcome);
        Assert.IsNotNull(read);
        Assert.IsFalse(string.IsNullOrEmpty(read.Version));
        Assert.AreEqual(created.Request.Version, read.Version);
        Assert.AreEqual(request.RequestId, read.RequestId);
        Assert.AreEqual(Endpoint, read.EndpointId);
        Assert.AreEqual("event-1", read.EventId);
        Assert.AreEqual("session", read.SessionId);
        Assert.AreEqual("CustomerCreated", read.EventTypeId);
        Assert.AreEqual("failed-attempt", read.MessageId);
        Assert.AreEqual("tenant", read.TenantId);
        Assert.AreEqual(request.Caller, read.Caller);
        Assert.AreEqual(request.ClientId, read.ClientId);
        Assert.IsTrue(read.IsWorkload);
        Assert.AreEqual("app:client", read.RequestedBy);
        Assert.AreEqual(request.IdempotencyKey, read.IdempotencyKey);
        Assert.AreEqual("hash", read.ContentHash);
        Assert.AreEqual(request.Summary, read.Summary);
        Assert.AreEqual(ApprovalRequestState.Approved, read.State);
        Assert.AreEqual(T0, read.CreatedAtUtc);
        Assert.AreEqual(DateTimeKind.Utc, read.CreatedAtUtc.Kind);
        Assert.AreEqual(T0, read.UpdatedAtUtc);
        Assert.AreEqual(T0.AddDays(3), read.ExpiresAtUtc);
        Assert.AreEqual("reviewer@example.com", read.DecidedBy);
        Assert.AreEqual(T0.AddHours(2), read.DecidedAtUtc);
        Assert.AreEqual("Checked against the CRM.", read.Note);
        Assert.AreEqual("0123456789abcdef0123456789abcdef", read.OperationId);
        Assert.AreEqual(T0.AddHours(2).AddMinutes(2), read.LeaseUntilUtc);
        Assert.AreEqual("detail", read.Detail);
        Assert.AreEqual(request.PurgeAtUtc, read.PurgeAtUtc);

        Assert.AreEqual(2, read.Fields.Count);
        var evidence = read.Fields[0];
        Assert.AreEqual("$.CountryCode", evidence.Path);
        Assert.AreEqual("Not an ISO code.", evidence.Reason);
        Assert.AreEqual("customer", evidence.EvidenceEntity);
        Assert.AreEqual("country", evidence.EvidenceField);
        Assert.AreEqual("$.AccountId", evidence.EvidenceRecordPath);
        Assert.AreEqual("DK", evidence.EvidenceValue);
        Assert.AreEqual(T0.AddMinutes(-5), evidence.EvidenceReadAtUtc);
        Assert.AreEqual("$.Address.City", read.Fields[1].Path);
        Assert.IsNull(read.Fields[1].EvidenceValue);
        Assert.IsNull(read.Fields[1].EvidenceReadAtUtc);

        Assert.IsNotNull(read.Values);
        Assert.AreEqual(1, read.Values.Count);
        Assert.AreEqual("$.CountryCode", read.Values[0].Path);
        Assert.AreEqual("DK", read.Values[0].Value);
    }

    [TestMethod]
    public async Task A_request_without_a_decision_reads_back_without_one()
    {
        var store = CreateStore();
        var request = New("b", configure: r => { r.SessionId = null; r.ClientId = null; r.RequestedBy = null; });

        await CreateAsync(store, request);
        var read = await store.GetApprovalRequest(request.RequestId);

        Assert.IsNotNull(read);
        Assert.AreEqual(ApprovalRequestState.Pending, read.State);
        Assert.IsNull(read.SessionId);
        Assert.IsNull(read.ClientId);
        Assert.IsNull(read.RequestedBy);
        Assert.IsNull(read.DecidedBy);
        Assert.IsNull(read.DecidedAtUtc);
        Assert.IsNull(read.Note);
        Assert.IsNull(read.OperationId);
        Assert.IsNull(read.LeaseUntilUtc);
        Assert.IsNull(read.Detail);
        Assert.IsTrue(read.Values is null || read.Values.Count == 0);
    }

    [TestMethod]
    public async Task A_missing_request_reads_as_null()
        => Assert.IsNull(await CreateStore().GetApprovalRequest(Id("missing")));

    [TestMethod]
    public async Task Creating_the_same_id_again_returns_the_stored_request_and_changes_nothing()
    {
        var store = CreateStore();
        await CreateAsync(store, New("c"));

        var again = await store.TryCreateApprovalRequest(New("c", configure: r => r.Summary = "Another summary."));

        Assert.AreEqual(ApprovalRequestCreateOutcome.Exists, again.Outcome);
        Assert.AreEqual("The country code is not an ISO code.", again.Request.Summary);
        Assert.AreEqual("The country code is not an ISO code.", (await store.GetApprovalRequest(Id("c")))!.Summary);
    }

    [TestMethod]
    public async Task The_same_id_is_found_whatever_state_the_request_is_in()
    {
        var store = CreateStore();
        var first = await CreateAsync(store, New("d"));
        await DecideAsync(store, first, ApprovalRequestState.Rejected);

        var again = await store.TryCreateApprovalRequest(New("d"));

        Assert.AreEqual(ApprovalRequestCreateOutcome.Exists, again.Outcome);
        Assert.AreEqual(ApprovalRequestState.Rejected, again.Request.State);
    }

    [TestMethod]
    public async Task A_message_with_a_pending_request_refuses_a_second_and_names_the_first()
    {
        var store = CreateStore();
        var first = await CreateAsync(store, New("e1"));

        var second = await store.TryCreateApprovalRequest(New("e2"));

        Assert.AreEqual(ApprovalRequestCreateOutcome.PendingExists, second.Outcome);
        Assert.AreEqual(first.RequestId, second.Request.RequestId);
        Assert.AreEqual(first.ClientId, second.Request.ClientId);
        Assert.IsNull(await store.GetApprovalRequest(Id("e2")));
    }

    [TestMethod]
    public async Task Another_message_on_the_endpoint_takes_its_own_pending_request()
    {
        var store = CreateStore();
        await CreateAsync(store, New("f1", "event-1"));

        var other = await store.TryCreateApprovalRequest(New("f2", "event-2"));

        Assert.AreEqual(ApprovalRequestCreateOutcome.Created, other.Outcome);
    }

    [TestMethod]
    [DataRow(ApprovalRequestState.Approved)]
    [DataRow(ApprovalRequestState.Rejected)]
    [DataRow(ApprovalRequestState.Expired)]
    [DataRow(ApprovalRequestState.Stale)]
    public async Task A_request_that_left_pending_frees_its_message_for_another(ApprovalRequestState state)
    {
        var store = CreateStore();
        var first = await CreateAsync(store, New("g1"));
        await DecideAsync(store, first, state);

        var second = await store.TryCreateApprovalRequest(New("g2"));

        Assert.AreEqual(ApprovalRequestCreateOutcome.Created, second.Outcome);
        Assert.AreEqual(state, (await store.GetApprovalRequest(Id("g1")))!.State);
    }

    [TestMethod]
    public async Task Requests_filed_at_once_for_one_message_store_exactly_one()
    {
        var store = CreateStore();

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(i => Task.Run(() => store.TryCreateApprovalRequest(New("h" + i)))));

        var created = results.Where(r => r.Outcome == ApprovalRequestCreateOutcome.Created).ToList();
        Assert.AreEqual(1, created.Count);
        foreach (var refused in results.Where(r => r.Outcome != ApprovalRequestCreateOutcome.Created))
        {
            Assert.AreEqual(ApprovalRequestCreateOutcome.PendingExists, refused.Outcome);
            Assert.AreEqual(created[0].Request.RequestId, refused.Request.RequestId);
        }

        var pending = await store.ListApprovalRequests(new ApprovalRequestQuery
        {
            States = [ApprovalRequestState.Pending],
            EndpointIds = [Endpoint],
        });
        Assert.AreEqual(1, pending.Count);
    }

    [TestMethod]
    public async Task Update_succeeds_on_the_current_version_and_sets_a_new_one()
    {
        var store = CreateStore();
        var request = await CreateAsync(store, New("i"));
        var version = request.Version;

        request.State = ApprovalRequestState.Approved;
        request.Values = [new ApprovalFieldValue { Path = "$.CountryCode", Value = "DK" }];
        request.LeaseUntilUtc = T0.AddMinutes(2);
        var updated = await store.TryUpdateApprovalRequest(request, version);

        Assert.IsTrue(updated);
        Assert.AreNotEqual(version, request.Version);
        var read = await store.GetApprovalRequest(request.RequestId);
        Assert.AreEqual(ApprovalRequestState.Approved, read!.State);
        Assert.AreEqual(request.Version, read.Version);
        Assert.AreEqual("DK", read.Values![0].Value);
    }

    [TestMethod]
    public async Task Update_on_a_stale_version_writes_nothing()
    {
        var store = CreateStore();
        var request = await CreateAsync(store, New("j"));
        var stale = request.Clone();
        await DecideAsync(store, request, ApprovalRequestState.Rejected);

        stale.State = ApprovalRequestState.Approved;
        var updated = await store.TryUpdateApprovalRequest(stale, stale.Version);

        Assert.IsFalse(updated);
        Assert.AreEqual(ApprovalRequestState.Rejected, (await store.GetApprovalRequest(request.RequestId))!.State);
    }

    [TestMethod]
    public async Task Of_two_decisions_on_one_version_exactly_one_is_stored()
    {
        var store = CreateStore();
        var request = await CreateAsync(store, New("k"));

        var outcomes = await Task.WhenAll(new[] { ApprovalRequestState.Approved, ApprovalRequestState.Rejected }
            .Select(state => Task.Run(async () =>
            {
                var copy = request.Clone();
                copy.State = state;
                return (State: state, Stored: await store.TryUpdateApprovalRequest(copy, request.Version));
            })));

        Assert.AreEqual(1, outcomes.Count(o => o.Stored));
        Assert.AreEqual(outcomes.Single(o => o.Stored).State, (await store.GetApprovalRequest(request.RequestId))!.State);
    }

    [TestMethod]
    public async Task Update_of_a_missing_request_returns_false()
        => Assert.IsFalse(await CreateStore().TryUpdateApprovalRequest(New("l"), "no-such-version"));

    [TestMethod]
    public async Task List_filters_by_state_endpoint_and_event_oldest_first()
    {
        var store = CreateStore();
        var other = "other-" + _scope;
        await CreateAsync(store, New("m2", "event-2", r => r.CreatedAtUtc = T0.AddMinutes(2)));
        await CreateAsync(store, New("m1", "event-1", r => r.CreatedAtUtc = T0.AddMinutes(1)));
        var decided = await CreateAsync(store, New("m3", "event-3", r => r.CreatedAtUtc = T0.AddMinutes(3)));
        await DecideAsync(store, decided, ApprovalRequestState.Rejected);
        await CreateAsync(store, New("m4", "event-1", r => { r.EndpointId = other; r.CreatedAtUtc = T0; }));

        var pending = await store.ListApprovalRequests(new ApprovalRequestQuery { States = [ApprovalRequestState.Pending], EndpointIds = [Endpoint] });
        var all = await store.ListApprovalRequests(new ApprovalRequestQuery { EndpointIds = [Endpoint] });
        var both = await store.ListApprovalRequests(new ApprovalRequestQuery { States = [ApprovalRequestState.Pending], EndpointIds = [Endpoint, other] });
        var byEvent = await store.ListApprovalRequests(new ApprovalRequestQuery { EndpointIds = [Endpoint], EventId = "event-3" });
        var first = await store.ListApprovalRequests(new ApprovalRequestQuery { EndpointIds = [Endpoint, other], Limit = 2 });
        var none = await store.ListApprovalRequests(new ApprovalRequestQuery { EndpointIds = [] });
        var everywhere = await store.ListApprovalRequests(new ApprovalRequestQuery { States = [ApprovalRequestState.Rejected], Limit = 1000 });

        CollectionAssert.AreEqual(new[] { Id("m1"), Id("m2") }, Ids(pending));
        CollectionAssert.AreEqual(new[] { Id("m1"), Id("m2"), Id("m3") }, Ids(all));
        CollectionAssert.AreEqual(new[] { Id("m4"), Id("m1"), Id("m2") }, Ids(both));
        CollectionAssert.AreEqual(new[] { Id("m3") }, Ids(byEvent));
        CollectionAssert.AreEqual(new[] { Id("m4"), Id("m1") }, Ids(first));
        Assert.AreEqual(0, none.Count);
        CollectionAssert.Contains(Ids(everywhere), Id("m3"));
        Assert.IsTrue(everywhere.All(r => r.State == ApprovalRequestState.Rejected));
    }

    [TestMethod]
    public async Task List_breaks_ties_in_time_by_request_id()
    {
        var store = CreateStore();
        await CreateAsync(store, New("n2", "event-2"));
        await CreateAsync(store, New("n1", "event-1"));
        await CreateAsync(store, New("n3", "event-3"));

        var listed = await store.ListApprovalRequests(new ApprovalRequestQuery { EndpointIds = [Endpoint] });

        CollectionAssert.AreEqual(new[] { Id("n1"), Id("n2"), Id("n3") }, Ids(listed));
    }

    [TestMethod]
    public async Task List_finds_the_requests_whose_resubmit_is_owed_and_those_decided_since_a_time()
    {
        var store = CreateStore();
        var owed = await CreateAsync(store, New("q1", "event-1"));
        await DecideAsync(store, owed, ApprovalRequestState.Approved);
        var started = await CreateAsync(store, New("q2", "event-2"));
        started.OperationId = "0123456789abcdef0123456789abcdef";
        await DecideAsync(store, started, ApprovalRequestState.Approved);
        var early = await CreateAsync(store, New("q3", "event-3"));
        early.OperationId = "fedcba9876543210fedcba9876543210";
        early.State = ApprovalRequestState.Approved;
        early.DecidedAtUtc = T0.AddMinutes(-30);
        Assert.IsTrue(await store.TryUpdateApprovalRequest(early, early.Version));
        await CreateAsync(store, New("q4", "event-4"));

        var approved = new[] { ApprovalRequestState.Approved };
        var withoutOperation = await store.ListApprovalRequests(new ApprovalRequestQuery { States = approved, EndpointIds = [Endpoint], HasOperation = false });
        var withOperation = await store.ListApprovalRequests(new ApprovalRequestQuery { States = approved, EndpointIds = [Endpoint], HasOperation = true });
        var decidedLately = await store.ListApprovalRequests(new ApprovalRequestQuery
        {
            States = approved, EndpointIds = [Endpoint], HasOperation = true, DecidedFromUtc = T0.AddHours(1),
        });
        var decidedEver = await store.ListApprovalRequests(new ApprovalRequestQuery { EndpointIds = [Endpoint], DecidedFromUtc = T0.AddMinutes(-30) });

        CollectionAssert.AreEqual(new[] { Id("q1") }, Ids(withoutOperation));
        CollectionAssert.AreEquivalent(new[] { Id("q2"), Id("q3") }, Ids(withOperation));
        // DecideAsync decides at T0 + 1 hour; the bound is inclusive, and a pending request has no decision.
        CollectionAssert.AreEqual(new[] { Id("q2") }, Ids(decidedLately));
        CollectionAssert.AreEquivalent(new[] { Id("q1"), Id("q2"), Id("q3") }, Ids(decidedEver));
    }

    [TestMethod]
    public async Task List_pages_through_every_request_once_from_the_last_of_the_page_before()
    {
        var store = CreateStore();
        // Two requests share a creation time, so a page boundary falls inside a tie.
        var times = new[] { 0, 1, 1, 1, 2, 3, 3 };
        for (var i = 0; i < times.Length; i++)
            await CreateAsync(store, New("r" + i, "event-" + i, r => r.CreatedAtUtc = T0.AddMinutes(times[i])));

        var seen = new List<string>();
        ApprovalRequest? last = null;
        for (var page = 0; page < 10; page++)
        {
            var listed = await store.ListApprovalRequests(new ApprovalRequestQuery
            {
                EndpointIds = [Endpoint],
                Limit = 3,
                AfterCreatedAtUtc = last?.CreatedAtUtc,
                AfterRequestId = last?.RequestId,
            });
            if (listed.Count == 0)
                break;
            seen.AddRange(Ids(listed));
            last = listed[^1];
        }

        CollectionAssert.AreEqual(Enumerable.Range(0, times.Length).Select(i => Id("r" + i)).ToList(), seen);
    }

    [TestMethod]
    public async Task Delete_removes_a_request_and_frees_its_message()
    {
        var store = CreateStore();
        await CreateAsync(store, New("o1"));

        Assert.IsTrue(await store.DeleteApprovalRequest(Id("o1")));
        Assert.IsFalse(await store.DeleteApprovalRequest(Id("o1")));

        Assert.IsNull(await store.GetApprovalRequest(Id("o1")));
        Assert.AreEqual(ApprovalRequestCreateOutcome.Created, (await store.TryCreateApprovalRequest(New("o2"))).Outcome);
    }

    [TestMethod]
    public async Task Purge_removes_only_requests_past_their_purge_time()
    {
        var store = CreateStore();
        var now = DateTime.UtcNow;
        var expired = New("p1", "event-1", r => r.PurgeAtUtc = now.AddDays(-1));
        var live = New("p2", "event-2", r => r.PurgeAtUtc = now.AddDays(1));
        await CreateAsync(store, expired);
        await CreateAsync(store, live);

        await store.PurgeExpiredApprovalRequests(now, 1000);

        Assert.IsNull(await store.GetApprovalRequest(expired.RequestId));
        Assert.IsNotNull(await store.GetApprovalRequest(live.RequestId));
        // The purged request was pending: its message takes another.
        Assert.AreEqual(ApprovalRequestCreateOutcome.Created, (await store.TryCreateApprovalRequest(New("p3", "event-1"))).Outcome);
    }

    private static List<string> Ids(IEnumerable<ApprovalRequest> requests) => requests.Select(r => r.RequestId).ToList();
}
