#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using ResubmitWithChanges = NimBus.WebApp.ManagementApi.ResubmitWithChanges;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Operations;

namespace NimBus.WebApp.Tests;

/// <summary>
/// GH#88 and GH#402: a failed Contributor role check on the privileged event
/// operations returns HTTP 403 (<see cref="ForbidResult"/>), as every other
/// authorization check in the WebApp does, after writing the denial audit row.
/// Covers resubmit, skip, resubmit with changes (the controller's cached check
/// and the coordinator's fresh check) and deferred reprocess (audited since
/// GH#401). Compose is covered by <see cref="ComposeNewEventTests"/>, and the
/// shared handoff-settlement denial path by
/// <see cref="HandoffOperatorImplementationTests"/>.
/// </summary>
[TestClass]
public sealed class EventImplementationAuthorizationDenialTests
{
    private const string EndpointId = "SubscriberEp";
    private const string EventId = "evt-denied-1";
    private const string TerminalMessageId = "term-1";

    [TestMethod]
    public async Task Resubmit_denied_returns_Forbid_and_writes_accessDenied_audit()
    {
        var harness = await CreateHarness();

        var result = await harness.Controller.PostResubmitEventIdsAsync(EventId, TerminalMessageId);

        Assert.IsInstanceOfType<ForbidResult>(result);
        Assert.AreEqual(0, harness.Manager.ResubmitCount);
        var audit = AssertSingleAudit(await harness.Store.GetMessageAudits(EventId));
        Assert.AreEqual(MessageAuditType.Resubmit, audit.AuditType);
        Assert.IsTrue(audit.AccessDenied);
        Assert.AreEqual(EndpointId, audit.EndpointId);
    }

    [TestMethod]
    public async Task Skip_denied_returns_Forbid_and_writes_accessDenied_audit()
    {
        var harness = await CreateHarness();

        var result = await harness.Controller.PostSkipEventIdsAsync(EventId, TerminalMessageId);

        Assert.IsInstanceOfType<ForbidResult>(result);
        Assert.AreEqual(0, harness.Manager.SkipCount);
        var audit = AssertSingleAudit(await harness.Store.GetMessageAudits(EventId));
        Assert.AreEqual(MessageAuditType.Skip, audit.AuditType);
        Assert.IsTrue(audit.AccessDenied);
        Assert.AreEqual(EndpointId, audit.EndpointId);
    }

    [TestMethod]
    public async Task ResubmitWithChanges_denied_returns_Forbid_and_writes_accessDenied_audit()
    {
        var harness = await CreateHarness();

        var result = await harness.Controller.PostResubmitWithChangesEventIdsAsync(
            ChangedPayload(), EventId, TerminalMessageId);

        Assert.IsInstanceOfType<ForbidResult>(result);
        Assert.AreEqual(0, harness.Manager.ResubmitCount);
        var audit = AssertSingleAudit(await harness.Store.GetMessageAudits(EventId));
        Assert.AreEqual(MessageAuditType.ResubmitWithChanges, audit.AuditType);
        Assert.IsTrue(audit.AccessDenied);
        Assert.AreEqual(EndpointId, audit.EndpointId);
    }

    [TestMethod]
    public async Task ResubmitWithChanges_denied_by_fresh_check_returns_Forbid_and_writes_accessDenied_audit()
    {
        // The cached role passes; the role was revoked since, so the fresh check denies.
        var harness = await CreateHarness(new RevokedSinceCachedAuthorizationService());

        var result = await harness.Controller.PostResubmitWithChangesEventIdsAsync(
            ChangedPayload(), EventId, TerminalMessageId);

        Assert.IsInstanceOfType<ForbidResult>(result);
        Assert.AreEqual(0, harness.Manager.ResubmitCount);
        var audit = AssertSingleAudit(await harness.Store.GetMessageAudits(EventId));
        Assert.AreEqual(MessageAuditType.ResubmitWithChanges, audit.AuditType);
        Assert.IsTrue(audit.AccessDenied);
        Assert.AreEqual(EndpointId, audit.EndpointId);
    }

    [TestMethod]
    public async Task ResubmitWithChanges_denied_by_coordinator_final_fresh_check_returns_Forbid_and_writes_accessDenied_audit()
    {
        // Role holds through lookup and the controller's early check, then is revoked before the
        // coordinator's final fresh check just before claiming and publishing.
        var auth = new RevokedBeforeCoordinatorAuthorizationService();
        var harness = await CreateHarness(auth);

        var result = await harness.Controller.PostResubmitWithChangesEventIdsAsync(
            ChangedPayload(), EventId, TerminalMessageId);

        Assert.IsInstanceOfType<ForbidResult>(result);
        Assert.AreEqual(0, harness.Manager.ResubmitCount);
        Assert.AreEqual(2, auth.ContributorFreshChecks, "Must reach both controller and coordinator fresh Contributor checks.");
        var audit = AssertSingleAudit(await harness.Store.GetMessageAudits(EventId));
        Assert.AreEqual(MessageAuditType.ResubmitWithChanges, audit.AuditType);
        Assert.IsTrue(audit.AccessDenied);
        Assert.AreEqual(EndpointId, audit.EndpointId);
    }

    [TestMethod]
    public async Task Site_owner_reaches_retained_event_for_endpoint_no_longer_in_catalog_while_others_get_not_found()
    {
        const string retiredEndpoint = "RetiredEp";
        const string retiredEvent = "evt-retired-1";
        const string retiredMessage = "term-retired-1";

        async Task<Harness> CreateRetiredHarness(IEndpointAuthorizationService auth)
        {
            var harness = await CreateHarness(auth);
            await harness.Store.StoreMessage(new MessageEntity
            {
                EventId = retiredEvent,
                MessageId = retiredMessage,
                SessionId = "sess-retired",
                MessageType = MessageType.ErrorResponse,
                EnqueuedTimeUtc = DateTime.Parse("2026-06-01T10:00:05Z", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                EventTypeId = "Demo.Type",
                From = retiredEndpoint,
                To = "Resolver",
                OriginatingMessageId = "req-retired",
                MessageContent = new MessageContent
                {
                    EventContent = new EventContent { EventJson = "{\"v\":1}", EventTypeId = "Demo.Type" },
                },
            });
            await OperatorCommandTestRows.SeedFailedRowAsync(harness.Store, retiredEndpoint, retiredEvent, "sess-retired", retiredMessage);
            return harness;
        }

        // Site Owner reaches the retained row by direct message lookup even though RetiredEp left the catalog.
        var ownerHarness = await CreateRetiredHarness(new ContributorAuthorizationService());
        var ownerResult = await ownerHarness.Controller.PostResubmitEventIdsAsync(retiredEvent, retiredMessage);
        Assert.IsInstanceOfType<OkResult>(ownerResult);
        Assert.AreEqual(1, ownerHarness.Manager.ResubmitCount);

        // A caller without Reader on RetiredEp gets the same 404 as for a missing event.
        var noRoleHarness = await CreateRetiredHarness(new NoRolesAuthorizationService());
        var deniedResult = await noRoleHarness.Controller.PostResubmitEventIdsAsync(retiredEvent, retiredMessage);
        var missingResult = await noRoleHarness.Controller.PostResubmitEventIdsAsync("evt-missing", "msg-missing");
        AssertSameNotFound(missingResult, deniedResult);
        Assert.AreEqual(0, noRoleHarness.Manager.ResubmitCount);
    }

    [TestMethod]
    public async Task ReprocessDeferred_denied_returns_Forbid_and_writes_accessDenied_audit()
    {
        var harness = await CreateHarness();

        // adminService is null! — a NullReferenceException instead of a
        // ForbidResult would itself prove the authorization guard was bypassed.
        var result = await harness.Controller.PostReprocessDeferredAsync(EndpointId, "session-1");

        Assert.IsInstanceOfType<ForbidResult>(result.Result);

        // GH#88 added no audit write here; GH#401 audits the denial as
        // resubmit and skip denials are. The route carries no event id, so the
        // row is filed under the endpoint with the session in its data.
        var audits = await harness.Store.SearchAudits(new AuditFilter(), continuationToken: null, maxItemCount: 50);
        var audit = audits.Audits.Single().Audit;
        Assert.AreEqual(MessageAuditType.ReprocessDeferred, audit.AuditType);
        Assert.IsTrue(audit.AccessDenied);
        Assert.AreEqual(EndpointId, audit.EndpointId);
        Assert.AreEqual("operator-mallory", audit.AuditorName);
        StringAssert.Contains(audit.Data, "\"channel\":\"WebApp\"", StringComparison.Ordinal);
        StringAssert.Contains(audit.Data, "\"sessionId\":\"session-1\"", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("resubmit")]
    [DataRow("skip")]
    [DataRow("change")]
    public async Task Caller_without_read_access_gets_same_not_found_as_missing_without_probing_unreadable_endpoint(string command)
    {
        var harness = await CreateHarness(new NoRolesAuthorizationService());

        var unreadable = await InvokeAsync(harness.Controller, command, EventId, TerminalMessageId);
        var unreadableStale = await InvokeAsync(harness.Controller, command, EventId, "stale-msg");
        var missing = await InvokeAsync(harness.Controller, command, "evt-does-not-exist", "missing-msg");

        AssertSameNotFound(missing, unreadable);
        AssertSameNotFound(missing, unreadableStale);
        Assert.AreEqual(0, harness.Manager.ResubmitCount + harness.Manager.SkipCount);
        Assert.AreEqual(0, (await harness.Store.GetMessageAudits(EventId)).Count());
        Assert.AreEqual(0, harness.Store.GetEventCallsFor(EndpointId), "Unreadable endpoint must not be probed.");
    }

    [TestMethod]
    [DataRow("resubmit")]
    [DataRow("skip")]
    [DataRow("change")]
    public async Task Reader_on_stale_or_completed_message_gets_forbid_with_one_denial_audit(string command)
    {
        // Stale message (row moved to term-2): Reader gets 403 + 1 denial audit, not 409 Stale.
        var staleHarness = await CreateHarness(new ReaderOnlyAuthorizationService(), rowLastMessageId: "term-2");
        var staleResult = await InvokeAsync(staleHarness.Controller, command, EventId, TerminalMessageId);
        Assert.IsInstanceOfType<ForbidResult>(staleResult);
        Assert.AreEqual(0, staleHarness.Manager.ResubmitCount + staleHarness.Manager.SkipCount);
        var staleAudit = AssertSingleAudit(await staleHarness.Store.GetMessageAudits(EventId));
        Assert.IsTrue(staleAudit.AccessDenied);
        Assert.AreEqual(EndpointId, staleAudit.EndpointId);

        // Completed message: Reader gets 403 + 1 denial audit, not 409 NotAllowed.
        var completedHarness = await CreateHarness(new ReaderOnlyAuthorizationService(), rowStatus: ResolutionStatus.Completed);
        var completedResult = await InvokeAsync(completedHarness.Controller, command, EventId, TerminalMessageId);
        Assert.IsInstanceOfType<ForbidResult>(completedResult);
        Assert.AreEqual(0, completedHarness.Manager.ResubmitCount + completedHarness.Manager.SkipCount);
        var completedAudit = AssertSingleAudit(await completedHarness.Store.GetMessageAudits(EventId));
        Assert.IsTrue(completedAudit.AccessDenied);
        Assert.AreEqual(EndpointId, completedAudit.EndpointId);
    }

    [TestMethod]
    [DataRow("resubmit")]
    [DataRow("skip")]
    [DataRow("change")]
    public async Task Revoked_reader_gets_not_found_and_no_audit_while_contributor_keeps_stale_conflict(string command)
    {
        var revokedReader = await CreateHarness(new RevokedReaderAuthorizationService());
        var result = await InvokeAsync(revokedReader.Controller, command, EventId, TerminalMessageId);
        Assert.IsInstanceOfType<NotFoundObjectResult>(result);
        Assert.AreEqual("Message not found", ((NotFoundObjectResult)result).Value);
        Assert.AreEqual(0, (await revokedReader.Store.GetMessageAudits(EventId)).Count());

        var contributor = await CreateHarness(new ContributorAuthorizationService(), rowLastMessageId: "term-2");
        var stale = await InvokeAsync(contributor.Controller, command, EventId, TerminalMessageId);
        Assert.IsInstanceOfType<ConflictObjectResult>(stale);
    }

    private static Task<IActionResult> InvokeAsync(EventImplementation controller, string command, string eventId, string messageId) =>
        command switch
        {
            "resubmit" => controller.PostResubmitEventIdsAsync(eventId, messageId),
            "skip" => controller.PostSkipEventIdsAsync(eventId, messageId),
            _ => controller.PostResubmitWithChangesEventIdsAsync(ChangedPayload(), eventId, messageId),
        };

    private static void AssertSameNotFound(IActionResult expected, IActionResult actual)
    {
        var exp = expected as NotFoundObjectResult;
        var act = actual as NotFoundObjectResult;
        Assert.IsNotNull(exp, $"Expected NotFoundObjectResult, got {expected?.GetType().Name}");
        Assert.IsNotNull(act, $"Expected NotFoundObjectResult, got {actual?.GetType().Name}");
        Assert.AreEqual(exp.Value, act.Value);
    }

    private static ResubmitWithChanges ChangedPayload() => new()
    {
        EventTypeId = "Demo.Type",
        EventContent = "{\"v\":2}",
    };

    private static MessageAuditEntity AssertSingleAudit(IEnumerable<MessageAuditEntity> audits)
    {
        var rows = audits.ToList();
        Assert.AreEqual(1, rows.Count);
        return rows[0];
    }

    private static async Task<Harness> CreateHarness(
        IEndpointAuthorizationService? authorization = null,
        string rowLastMessageId = TerminalMessageId,
        ResolutionStatus rowStatus = ResolutionStatus.Failed)
    {
        // Terminal ErrorResponse carrying its own event type and payload, so
        // the resubmit/skip paths reach the role check without extra lookups.
        // From = the failing endpoint (not self-originating), so the denial is
        // attributed to SubscriberEp.
        var store = new TrackingStore();
        await store.StoreMessage(new MessageEntity
        {
            EventId = EventId,
            MessageId = TerminalMessageId,
            SessionId = "sess-1",
            MessageType = MessageType.ErrorResponse,
            EnqueuedTimeUtc = DateTime.Parse("2026-06-01T10:00:05Z", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
            EventTypeId = "Demo.Type",
            From = EndpointId,
            To = "Resolver",
            OriginatingMessageId = "req-1",
            MessageContent = new MessageContent
            {
                EventContent = new EventContent { EventJson = "{\"v\":1}", EventTypeId = "Demo.Type" },
            },
        });

        await OperatorCommandTestRows.SeedFailedRowAsync(store, EndpointId, EventId, "sess-1", rowLastMessageId, rowStatus);
        store.ResetGetEventCounts();

        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim("name", "operator-mallory") },
                authenticationType: "Test")),
        };
        var manager = new CountingManagerClient();
        var controller = new EventImplementation(
            applicationInsightsService: null!,
            new FakePlatform(EndpointId),
            manager,
            handoffClientFactory: null!,
            NullLogger<EventImplementation>.Instance,
            store,
            authorization ?? new ReaderOnlyAuthorizationService(),
            adminService: null!,
            serviceBusClient: null!,
            new AuditLogService(NullLogger<AuditLogService>.Instance, store),
            handoffSettlement: null!,
            new StubHttpContextAccessor { HttpContext = context },
            PayloadRedactionTests.NewRedaction(),
            NimBus.Core.Messages.PII.NullEventJsonMasker.Instance);

        return new Harness(controller, store, manager);
    }

    private sealed record Harness(
        EventImplementation Controller,
        TrackingStore Store,
        CountingManagerClient Manager);

    private sealed class TrackingStore : InMemoryMessageStore
    {
        private readonly Dictionary<string, int> _getEventCalls = new(StringComparer.OrdinalIgnoreCase);

        public void ResetGetEventCounts() => _getEventCalls.Clear();

        public int GetEventCallsFor(string endpointId)
            => _getEventCalls.TryGetValue(endpointId, out var count) ? count : 0;

        public override Task<UnresolvedEvent?> GetEvent(string endpointId, string eventId)
        {
            _getEventCalls[endpointId] = GetEventCallsFor(endpointId) + 1;
            return base.GetEvent(endpointId, eventId);
        }
    }

    // HttpContextAccessor stores its value in AsyncLocal. Assigning it inside
    // the async factory would be unwound when the factory returns, so use a
    // direct test double whose value remains stable for the controller call.
    private sealed class StubHttpContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class ReaderOnlyAuthorizationService : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(required <= AccessRole.Reader);

        public Task<bool> CanReadPiiAsync() => Task.FromResult(false);

        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() =>
            Task.FromResult(new CurrentUserAccess { SiteRole = AccessRole.Reader });

        public string? GetCurrentUserName() => "operator-mallory";
    }

    private sealed class NoRolesAuthorizationService : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(false);

        public Task<bool> CanReadPiiAsync() => Task.FromResult(false);

        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() =>
            Task.FromResult(new CurrentUserAccess());

        public string? GetCurrentUserName() => "operator-mallory";
    }

    private sealed class RevokedReaderAuthorizationService : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(required <= AccessRole.Reader);

        public Task<bool> HasRoleFreshAsync(AccessRole required, string endpointId) => Task.FromResult(false);

        public Task<bool> CanReadPiiAsync() => Task.FromResult(false);

        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() =>
            Task.FromResult(new CurrentUserAccess { SiteRole = AccessRole.Reader });

        public string? GetCurrentUserName() => "operator-mallory";
    }

    private sealed class ContributorAuthorizationService : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(required <= AccessRole.Contributor);

        public Task<bool> CanReadPiiAsync() => Task.FromResult(true);

        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() =>
            Task.FromResult(new CurrentUserAccess { SiteRole = AccessRole.Contributor, IsPiiReader = true });

        public string? GetCurrentUserName() => "operator-mallory";
    }

    private sealed class RevokedSinceCachedAuthorizationService : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(true);

        public Task<bool> HasRoleFreshAsync(AccessRole required, string endpointId) => Task.FromResult(required <= AccessRole.Reader);

        public Task<bool> CanReadPiiAsync() => Task.FromResult(true);

        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() =>
            Task.FromResult(new CurrentUserAccess());

        public string? GetCurrentUserName() => "operator-mallory";
    }

    private sealed class RevokedBeforeCoordinatorAuthorizationService : IEndpointAuthorizationService
    {
        public int ContributorFreshChecks { get; private set; }

        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(true);

        public Task<bool> HasRoleFreshAsync(AccessRole required, string endpointId)
        {
            if (required == AccessRole.Contributor)
            {
                ContributorFreshChecks++;
                return Task.FromResult(ContributorFreshChecks == 1);
            }

            return Task.FromResult(true);
        }

        public Task<bool> CanReadPiiAsync() => Task.FromResult(true);

        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() =>
            Task.FromResult(new CurrentUserAccess { SiteRole = AccessRole.Contributor, IsPiiReader = true });

        public string? GetCurrentUserName() => "operator-mallory";
    }

    private sealed class CountingManagerClient : IManagerClient
    {
        public int ResubmitCount { get; private set; }
        public int SkipCount { get; private set; }

        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson)
        {
            ResubmitCount++;
            return Task.CompletedTask;
        }

        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId)
        {
            SkipCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakePlatform : IPlatform
    {
        private readonly IEndpoint[] _endpoints;

        public FakePlatform(params string[] endpointIds)
        {
            _endpoints = endpointIds.Select(id => (IEndpoint)new FakeEndpoint(id)).ToArray();
        }

        public IEnumerable<IEndpoint> Endpoints => _endpoints;
        public IEnumerable<IEventType> EventTypes => Array.Empty<IEventType>();
        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => Array.Empty<IEndpoint>();
        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => Array.Empty<IEndpoint>();
    }

    private sealed class FakeEndpoint : IEndpoint
    {
        public FakeEndpoint(string id)
        {
            Id = id;
        }

        public string Id { get; }
        public string Name => Id;
        public string Description => string.Empty;
        public string Namespace => "Tests";
        public string SecurityGroupName => string.Empty;
        public ISystem System => null!;
        public IEnumerable<IEventType> EventTypesConsumed => Array.Empty<IEventType>();
        public IEnumerable<IEventType> EventTypesProduced => Array.Empty<IEventType>();
        public IEnumerable<IRoleAssignment> RoleAssignments => Array.Empty<IRoleAssignment>();
    }
}
