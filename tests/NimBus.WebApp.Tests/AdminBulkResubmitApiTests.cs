#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.MessageStore;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests;

/// <summary>
/// The bulk-resubmit endpoint: one run per endpoint at a time in the process (409 otherwise), the
/// request's cancellation token handed to the run, and the summary audit row written with the
/// run's counts whatever the token says.
/// </summary>
[TestClass]
public sealed class AdminBulkResubmitApiTests
{
    private const string EndpointA = "endpoint-a";
    private const string EndpointB = "endpoint-b";

    // Bounds every wait on a request, so a missing guard fails the test instead of hanging it.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task A_second_run_for_the_same_endpoint_gets_409_and_processes_nothing()
    {
        var harness = new Harness();
        var first = harness.Admin.Block(EndpointA);

        var running = harness.Create().PostAdminBulkResubmitAsync(EndpointA);
        await harness.Admin.Started(EndpointA).WaitAsync(Patience);

        var second = await harness.Create().PostAdminBulkResubmitAsync("ENDPOINT-A").WaitAsync(Patience);

        var conflict = second.Result as ObjectResult;
        Assert.IsNotNull(conflict);
        Assert.AreEqual(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.IsInstanceOfType<NimBus.WebApp.ManagementApi.ProblemDetails>(conflict.Value);
        CollectionAssert.Contains(conflict.ContentTypes.ToList(), "application/problem+json");
        Assert.AreEqual(1, harness.Admin.Calls.Count, "The rejected request never reaches the run.");
        Assert.AreEqual(0, harness.Audit.Logged.Count);

        first.SetResult(new BulkOperationResult { Processed = 1, Succeeded = 1, Failed = 0 });
        Assert.IsInstanceOfType<OkObjectResult>((await running).Result);
    }

    [TestMethod]
    public async Task A_run_for_another_endpoint_is_not_rejected()
    {
        var harness = new Harness();
        var first = harness.Admin.Block(EndpointA);
        var running = harness.Create().PostAdminBulkResubmitAsync(EndpointA);
        await harness.Admin.Started(EndpointA).WaitAsync(Patience);

        var other = await harness.Create().PostAdminBulkResubmitAsync(EndpointB).WaitAsync(Patience);

        Assert.IsInstanceOfType<OkObjectResult>(other.Result);
        first.SetResult(new BulkOperationResult());
        await running;
    }

    [TestMethod]
    public async Task The_guard_is_held_until_the_summary_audit_row_is_written()
    {
        var harness = new Harness();
        var auditGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Audit.Gate = auditGate.Task;

        var running = harness.Create().PostAdminBulkResubmitAsync(EndpointA);
        await harness.Audit.Entered.Task.WaitAsync(Patience);

        var second = await harness.Create().PostAdminBulkResubmitAsync(EndpointA).WaitAsync(Patience);
        Assert.AreEqual(StatusCodes.Status409Conflict, ((ObjectResult)second.Result!).StatusCode);

        auditGate.SetResult();
        await running.WaitAsync(Patience);
        harness.Audit.Gate = null;

        var third = await harness.Create().PostAdminBulkResubmitAsync(EndpointA);
        Assert.IsInstanceOfType<OkObjectResult>(third.Result, "A run after the first one ended is accepted.");
    }

    [TestMethod]
    public async Task A_run_that_fails_releases_the_guard()
    {
        var harness = new Harness();
        harness.Admin.Block(EndpointA).SetException(new InvalidOperationException("store down"));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => harness.Create().PostAdminBulkResubmitAsync(EndpointA));

        var next = await harness.Create().PostAdminBulkResubmitAsync(EndpointA);
        Assert.IsInstanceOfType<OkObjectResult>(next.Result);
    }

    [TestMethod]
    public async Task The_run_gets_the_request_token_and_a_cancelled_run_audits_its_partial_counts()
    {
        var harness = new Harness();
        using var aborted = new CancellationTokenSource();
        harness.Admin.OnRun = (_, token) =>
        {
            aborted.Cancel();
            return Task.FromResult(new BulkOperationResult { Processed = 3, Succeeded = 2, Failed = 1, Errors = new List<string>() });
        };

        var response = await harness.Create(aborted.Token).PostAdminBulkResubmitAsync(EndpointA);

        Assert.AreEqual(aborted.Token, harness.Admin.Calls.Single().Token, "The run observes HttpContext.RequestAborted.");
        Assert.IsInstanceOfType<OkObjectResult>(response.Result);
        var audit = harness.Audit.Logged.Single();
        Assert.AreEqual(MessageAuditType.Resubmit, audit.Type);
        Assert.AreEqual(EndpointA, audit.EndpointId);
        Assert.IsFalse(audit.Token.CanBeCanceled, "The summary audit row is written without the request token.");
        Assert.IsTrue(JToken.DeepEquals(
            new JObject { ["action"] = "bulk-resubmit-failed", ["processed"] = 3, ["succeeded"] = 2, ["failed"] = 1 },
            JObject.Parse(audit.Data!)));
    }

    internal sealed record RunCall(string EndpointId, CancellationToken Token);

    private sealed record AuditCall(MessageAuditType Type, string? EndpointId, string? Data, CancellationToken Token);

    private sealed class Harness
    {
        private readonly IPlatform _platform = new FakePlatform(EndpointA, EndpointB);
        private readonly BulkResubmitGuard _guard = new();

        public Harness() => Admin = BulkAdmin.Create();

        public BulkAdmin Admin { get; }

        public RecordingAudit Audit { get; } = new();

        public AdminImplementation Create(CancellationToken requestAborted = default)
        {
            var accessor = new HttpContextAccessor
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("groups", "EIP_Management") }, authenticationType: "Test")),
                    RequestAborted = requestAborted,
                },
            };
            var configuration = new ConfigurationBuilder().Build();
            var authorization = new EndpointAuthorizationService(
                accessor,
                _platform,
                NullLogger<EndpointAuthorizationService>.Instance,
                configuration,
                new AccessControlSnapshotProvider(new InMemoryMessageStore(), NullLogger<AccessControlSnapshotProvider>.Instance));

            return new AdminImplementation(
                accessor,
                (IAdminService)(object)Admin,
                subscriptionAdminService: null!,
                _platform,
                configuration,
                Audit,
                authorization,
                heartbeatService: null!,
                bulkResubmitGuard: _guard);
        }
    }

    /// <summary>An <see cref="IAdminService"/> that answers only bulk resubmit.</summary>
#pragma warning disable CA1852 // DispatchProxy needs a non-sealed type.
    internal class BulkAdmin : DispatchProxy
#pragma warning restore CA1852
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<BulkOperationResult>> _blocked = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _started = new(StringComparer.Ordinal);

        public ConcurrentQueue<RunCall> Calls { get; } = new();

        public Func<string, CancellationToken, Task<BulkOperationResult>>? OnRun { get; set; }

        public static BulkAdmin Create() => (BulkAdmin)(object)DispatchProxy.Create<IAdminService, BulkAdmin>();

        public TaskCompletionSource<BulkOperationResult> Block(string endpointId) =>
            _blocked.GetOrAdd(endpointId, _ => new TaskCompletionSource<BulkOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously));

        public Task Started(string endpointId) => StartedSource(endpointId).Task;

        private TaskCompletionSource StartedSource(string endpointId) =>
            _started.GetOrAdd(endpointId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IAdminService.BulkResubmitFailedAsync))
                throw new AssertFailedException($"Unexpected call to {targetMethod?.Name}.");

            var endpointId = (string)args![0]!;
            var token = (CancellationToken)args[1]!;
            Calls.Enqueue(new RunCall(endpointId, token));
            StartedSource(endpointId).TrySetResult();
            if (OnRun != null)
                return OnRun(endpointId, token);
            return _blocked.TryRemove(endpointId, out var blocked)
                ? blocked.Task
                : Task.FromResult(new BulkOperationResult { Processed = 0, Succeeded = 0, Failed = 0, Errors = new List<string>() });
        }
    }

    private sealed class RecordingAudit : IAuditLogService
    {
        private readonly ConcurrentQueue<AuditCall> _logged = new();

        public IReadOnlyList<AuditCall> Logged => _logged.ToList();

        public Task? Gate { get; set; }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            if (Gate is { } gate)
                await gate;
            _logged.Enqueue(new AuditCall(type, endpointId, data, cancellationToken));
        }
    }

    private sealed class FakePlatform(params string[] endpointIds) : IPlatform
    {
        public IEnumerable<IEndpoint> Endpoints { get; } = endpointIds.Select(id => (IEndpoint)new FakeEndpoint(id)).ToList();
        public IEnumerable<IEventType> EventTypes => Enumerable.Empty<IEventType>();
        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => Enumerable.Empty<IEndpoint>();
        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => Enumerable.Empty<IEndpoint>();
    }

    private sealed class FakeEndpoint(string id) : IEndpoint
    {
        public string Id { get; } = id;
        public string Name => Id;
        public string Description => string.Empty;
        public string Namespace => string.Empty;
        public string SecurityGroupName => string.Empty;
        public ISystem System => null!;
        public IEnumerable<IEventType> EventTypesProduced => Enumerable.Empty<IEventType>();
        public IEnumerable<IEventType> EventTypesConsumed => Enumerable.Empty<IEventType>();
        public IEnumerable<IRoleAssignment> RoleAssignments => Enumerable.Empty<IRoleAssignment>();
    }
}
