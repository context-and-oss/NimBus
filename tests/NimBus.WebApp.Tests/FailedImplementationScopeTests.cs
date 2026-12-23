#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.Core.Messages.PII;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Insights;
using StoreResolutionStatus = NimBus.MessageStore.ResolutionStatus;
using MessageContent = NimBus.Core.Messages.MessageContent;
using ErrorContent = NimBus.Core.Messages.ErrorContent;
using EventContent = NimBus.Core.Messages.EventContent;

namespace NimBus.WebApp.Tests;

/// <summary>
/// The scope, paging and store-failure branches of <see cref="FailedImplementation"/> (review
/// follow-up T10). The class has no not-found or store-failure handling: an unknown endpoint is a
/// 400 and store exceptions propagate. These tests pin that.
/// </summary>
public sealed partial class FailedImplementationTests
{
    private const string PayloadJson = "{\"Email\":\"someone@example.com\"}";

    // ── Scope refusals on the histogram and error groups ───────────────────

    [TestMethod]
    public async Task Histogram_naming_an_unknown_endpoint_is_a_bad_request()
    {
        var harness = await CreateScopedHarness(readable: ["Crm"]);

        var result = await harness.Controller.PostFailedHistogramAsync(new FailedHistogramRequest { Filter = Named("Nope") });

        AssertUnknownEndpoint(result.Result, "Nope");
        Assert.IsEmpty(harness.Store.Scopes, "The store is not queried.");
    }

    [TestMethod]
    public async Task ErrorGroups_naming_an_unknown_endpoint_is_a_bad_request()
    {
        var harness = await CreateScopedHarness(readable: ["Crm"]);

        var result = await harness.Controller.PostFailedErrorGroupsAsync(new FailedErrorGroupsRequest { Filter = Named("Crm", "Nope") });

        AssertUnknownEndpoint(result.Result, "Nope");
        Assert.IsEmpty(harness.Store.Scopes);
    }

    [TestMethod]
    public async Task Histogram_naming_an_unreadable_endpoint_is_forbidden_and_audited()
    {
        var harness = await CreateScopedHarness(readable: ["Crm"]);

        var result = await harness.Controller.PostFailedHistogramAsync(new FailedHistogramRequest { Filter = Named("Crm", "erp") });

        Assert.IsInstanceOfType<ForbidResult>(result.Result);
        await AssertDeniedAudit(harness.Inner, "Erp");
        Assert.IsEmpty(harness.Store.Scopes);
    }

    [TestMethod]
    public async Task ErrorGroups_naming_an_unreadable_endpoint_is_forbidden_and_audited()
    {
        var harness = await CreateScopedHarness(readable: ["Crm"]);

        var result = await harness.Controller.PostFailedErrorGroupsAsync(new FailedErrorGroupsRequest { Filter = Named("Billing") });

        Assert.IsInstanceOfType<ForbidResult>(result.Result);
        await AssertDeniedAudit(harness.Inner, "Billing");
        Assert.IsEmpty(harness.Store.Scopes);
    }

    [TestMethod]
    public async Task Blank_endpoint_ids_are_ignored_and_the_scope_falls_back_to_every_readable_endpoint()
    {
        var harness = await CreateScopedHarness(readable: ["Crm", "Erp"]);

        var result = await harness.Controller.PostFailedSearchAsync(new FailedSearchRequest
        {
            Filter = new FailedSearchFilter { EndpointIds = ["", "   ", null!] },
        });

        Assert.IsNotNull(result.Value);
        CollectionAssert.AreEqual(new[] { "Crm", "Erp" }, harness.Store.Scopes.Single().ToArray());
    }

    [TestMethod]
    public async Task Endpoint_ids_match_ignoring_case_and_duplicates_collapse_to_one_scope_entry()
    {
        var harness = await CreateScopedHarness(readable: ["Crm", "Erp"]);

        var result = await harness.Controller.PostFailedSearchAsync(new FailedSearchRequest
        {
            Filter = new FailedSearchFilter { EndpointIds = ["crm", "CRM", "Crm", "ERP"] },
        });

        Assert.IsNotNull(result.Value);
        CollectionAssert.AreEqual(new[] { "Crm", "Erp" }, harness.Store.Scopes.Single().ToArray(), "Canonical ids, each once.");
    }

    // ── Paging ─────────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(0, FailedImplementation.DefaultPageSize, DisplayName = "0 uses the default")]
    [DataRow(-5, FailedImplementation.DefaultPageSize, DisplayName = "negative uses the default")]
    [DataRow(250, 250, DisplayName = "within range is kept")]
    [DataRow(FailedImplementation.MaxPageSize + 1, FailedImplementation.MaxPageSize, DisplayName = "above the maximum is clamped")]
    [DataRow(int.MaxValue, FailedImplementation.MaxPageSize, DisplayName = "int.MaxValue is clamped")]
    public async Task Search_page_size_defaults_and_clamps(int requested, int expected)
    {
        var harness = await CreateScopedHarness(readable: ["Crm"]);

        await harness.Controller.PostFailedSearchAsync(new FailedSearchRequest { MaxSearchItemsCount = requested });

        Assert.AreEqual(expected, harness.Store.PageSizes.Single());
    }

    [TestMethod]
    public async Task Search_with_a_null_body_throws_NullReferenceException_today()
    {
        // Pins current behavior: the scope resolves without a filter, then the page size reads body!.
        var harness = await CreateScopedHarness(readable: ["Crm"]);

        await Assert.ThrowsExactlyAsync<NullReferenceException>(() => harness.Controller.PostFailedSearchAsync(null!));
        Assert.IsEmpty(harness.Store.Scopes);
        Assert.IsEmpty(await AllAudits(harness.Inner));
    }

    // ── Error groups ───────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(FailedImplementation.ErrorGroupCap - 1, false)]
    [DataRow(FailedImplementation.ErrorGroupCap, false)]
    [DataRow(FailedImplementation.ErrorGroupCap + 1, true)]
    public async Task ErrorGroups_read_the_failures_once_and_report_when_there_are_more(int failures, bool truncated)
    {
        var harness = await CreateScopedHarness(readable: ["Billing"]);
        for (var i = 0; i < failures; i++)
            await Upload(harness.Inner, "Billing", $"b-{i}", StoreResolutionStatus.Failed, $"TimeoutException: attempt {i}");

        var result = (await harness.Controller.PostFailedErrorGroupsAsync(new FailedErrorGroupsRequest { Filter = new FailedSearchFilter() })).Value!;

        Assert.AreEqual(truncated, result.Truncated);
        Assert.AreEqual(Math.Min(failures, FailedImplementation.ErrorGroupCap), result.Total);
        Assert.AreEqual(result.Total, result.Groups.Single().SubGroups.Sum(g => g.Events.Count));
        CollectionAssert.AreEqual(new[] { "Billing" }, harness.Store.Scopes.Single().ToArray(), "One read, scoped to the readable endpoints.");
        Assert.IsEmpty(harness.Store.PageSizes, "The full rows of the failure search are not read.");
    }

    // ── Store failure ──────────────────────────────────────────────────────

    [TestMethod]
    public async Task A_failing_search_store_propagates_its_exception_and_audits_nothing()
    {
        var failure = new InvalidOperationException("store down");
        var harness = await CreateScopedHarness(readable: ["Crm"], throwOn: (nameof(IMessageTrackingStore.GetFailedEventsAcrossEndpoints), failure));

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => harness.Controller.PostFailedSearchAsync(new FailedSearchRequest { Filter = new FailedSearchFilter() }));

        Assert.AreSame(failure, thrown);
        Assert.IsEmpty(await AllAudits(harness.Inner), "No success audit is written.");
    }

    [TestMethod]
    public async Task A_failing_histogram_store_propagates_its_exception()
    {
        var failure = new InvalidOperationException("store down");
        var harness = await CreateScopedHarness(readable: ["Crm"], throwOn: (nameof(IMessageTrackingStore.GetFailedEventHistogram), failure));

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => harness.Controller.PostFailedHistogramAsync(new FailedHistogramRequest { Filter = new FailedSearchFilter() }));

        Assert.AreSame(failure, thrown);
    }

    // ── Payload redaction ──────────────────────────────────────────────────

    [TestMethod]
    public async Task Search_redacts_payloads_for_a_caller_without_pii_read()
    {
        var harness = await CreateScopedHarness(readable: ["Crm"], pii: false, withPayloadInPage: true);

        var events = (await harness.Controller.PostFailedSearchAsync(new FailedSearchRequest())).Value!.Events;

        var payload = events.Single(e => e.EventId == "crm-pii").MessageContent.EventContent.EventJson;
        Assert.AreEqual(EventJsonMasker.UnknownTypeMarker, payload);
    }

    [TestMethod]
    public async Task Search_returns_payloads_unredacted_for_a_pii_reader()
    {
        var harness = await CreateScopedHarness(readable: ["Crm"], pii: true, withPayloadInPage: true);

        var events = (await harness.Controller.PostFailedSearchAsync(new FailedSearchRequest())).Value!.Events;

        Assert.AreEqual(PayloadJson, events.Single(e => e.EventId == "crm-pii").MessageContent.EventContent.EventJson);
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    private static FailedSearchFilter Named(params string[] endpointIds) => new() { EndpointIds = endpointIds.ToList() };

    private static void AssertUnknownEndpoint(ActionResult? result, string id)
    {
        var badRequest = result as BadRequestObjectResult;
        Assert.IsNotNull(badRequest, $"Expected 400, got {result?.GetType().Name}");
        Assert.AreEqual($"Unknown endpoint '{id}'.", badRequest.Value);
    }

    private static async Task AssertDeniedAudit(InMemoryMessageStore store, string endpointId)
    {
        var audit = (await AllAudits(store)).Single();
        Assert.AreEqual(MessageAuditType.SearchEvents, audit.Audit.AuditType);
        Assert.IsTrue(audit.Audit.AccessDenied);
        Assert.AreEqual(endpointId, audit.EndpointId);
    }

    private static async Task<ScopedHarness> CreateScopedHarness(
        string[] readable, bool pii = false, (string Method, Exception Exception)? throwOn = null, bool withPayloadInPage = false)
    {
        var inner = new InMemoryMessageStore();
        await Upload(inner, "Crm", "crm-1", StoreResolutionStatus.Failed, "HttpRequestException: 503");
        await Upload(inner, "Erp", "erp-1", StoreResolutionStatus.DeadLettered, "MaxDeliveryCount exceeded");
        var withPayload = new UnresolvedEvent
        {
            EndpointId = "Crm",
            EventId = "crm-pii",
            SessionId = "s-crm-pii",
            EventTypeId = "NotAKnownType",
            LastMessageId = "m-crm-pii",
            MessageContent = new MessageContent
            {
                EventContent = new EventContent { EventTypeId = "NotAKnownType", EventJson = PayloadJson },
                ErrorContent = new ErrorContent { ErrorText = "boom" },
            },
        };
        await inner.UploadFailedMessage("crm-pii", "s-crm-pii", "Crm", withPayload);

        var store = RecordingStore.Wrap(inner, throwOn);
        // The in-memory store drops EventJson from list pages; a provider may return it, and the
        // redaction branch only has something to mask when it does.
        if (withPayloadInPage)
            store.FailedEventsPage = new NimBus.MessageStore.States.SearchResponse { Events = [withPayload] };
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("name", "operator") }, authenticationType: "Test")),
        };
        var controller = new FailedImplementation(
            new FakePlatform("Crm", "Erp", "Billing"),
            (IMessageTrackingStore)(object)store,
            new PiiAwareAuthorization(readable, pii),
            new AuditLogService(NullLogger<AuditLogService>.Instance, inner),
            new StubHttpContextAccessor { HttpContext = context },
            PayloadRedactionTests.NewRedaction(),
            NullLogger<FailedImplementation>.Instance,
            new FailedInsightsServiceTests.FakeEnrichment { IsEnabled = false },
            FailedInsightsServiceTests.NewCache(),
            Options.Create(new FailedInsightsOptions()));
        return new ScopedHarness(controller, inner, store);
    }

    private sealed record ScopedHarness(FailedImplementation Controller, InMemoryMessageStore Inner, RecordingStore Store);

    private sealed class PiiAwareAuthorization(IEnumerable<string> readable, bool pii) : IEndpointAuthorizationService
    {
        private readonly HashSet<string> _readable = new(readable, StringComparer.Ordinal);

        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) =>
            Task.FromResult(required == AccessRole.Reader && endpointId != null && _readable.Contains(endpointId));

        public Task<bool> CanReadPiiAsync() => Task.FromResult(pii);

        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());

        public string? GetCurrentUserName() => "operator";
    }

    /// <summary>
    /// Forwards every <see cref="IMessageTrackingStore"/> call to the in-memory store, records the
    /// scope and page size of the failed-event queries, and can throw from one method.
    /// </summary>
    public class RecordingStore : DispatchProxy
    {
        private IMessageTrackingStore _inner = null!;
        private (string Method, Exception Exception)? _throwOn;

        public List<IReadOnlyCollection<string>> Scopes { get; } = [];

        public List<int> PageSizes { get; } = [];

        /// <summary>Every call to the store.</summary>
        public int Calls { get; private set; }

        /// <summary>The filter of each failed-event query.</summary>
        public List<NimBus.MessageStore.EventFilter> Filters { get; } = [];

        /// <summary>When set, returned by <c>GetFailedEventsAcrossEndpoints</c> instead of the in-memory page.</summary>
        public NimBus.MessageStore.States.SearchResponse? FailedEventsPage { get; set; }

        internal static RecordingStore Wrap(IMessageTrackingStore inner, (string Method, Exception Exception)? throwOn)
        {
            var proxy = (RecordingStore)(object)Create<IMessageTrackingStore, RecordingStore>();
            proxy._inner = inner;
            proxy._throwOn = throwOn;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            Calls++;
            if (targetMethod.Name is nameof(IMessageTrackingStore.GetFailedEventsAcrossEndpoints) or nameof(IMessageTrackingStore.GetFailedEventHistogram)
                or nameof(IMessageTrackingStore.GetFailedEventErrors))
            {
                Scopes.Add(((IReadOnlyCollection<string>)args![1]!).ToList());
                Filters.Add((NimBus.MessageStore.EventFilter)args[0]!);
                if (targetMethod.Name == nameof(IMessageTrackingStore.GetFailedEventsAcrossEndpoints))
                    PageSizes.Add((int)args[3]!);
            }

            if (_throwOn is { } failure && failure.Method == targetMethod.Name)
                throw failure.Exception;

            if (FailedEventsPage is { } page && targetMethod.Name == nameof(IMessageTrackingStore.GetFailedEventsAcrossEndpoints))
                return Task.FromResult(page);

            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
