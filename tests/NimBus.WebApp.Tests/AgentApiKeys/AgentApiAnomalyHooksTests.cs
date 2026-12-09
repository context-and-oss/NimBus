#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.SDK;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.RateLimiting;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.AgentApiKeys;

namespace NimBus.WebApp.Tests.AgentApiKeys;

/// <summary>
/// End-to-end verification of all four anomaly hook points (authentication 401s,
/// X-Agent-Id binding 403s, rate-limiter 429s, and tight empty-receive 204 spin loops).
/// </summary>
[TestClass]
public class AgentApiAnomalyHooksTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task Authentication_handler_records_malformed_unknown_revoked_and_expired_keys()
    {
        var store = new InMemoryMessageStore();
        var time = new FakeTimeProvider(Now);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IEndpointMetadataStore>(store);
        services.AddSingleton<IAgentApiKeyProvider, AgentApiKeyProvider>();
        services.AddSingleton<IAgentApiKeyUsageRecorder, AgentApiKeyUsageRecorder>();
        services.AddSingleton<IAgentApiAnomalyTracker, AgentApiAnomalyTracker>();
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, AgentApiKeyAuthenticationHandler>(AgentApiKeyDefaults.SchemeName, null);

        await using var sp = services.BuildServiceProvider();
        var provider = sp.GetRequiredService<IAgentApiKeyProvider>();
        var tracker = sp.GetRequiredService<IAgentApiAnomalyTracker>();

        var revoked = AgentApiKeyFormat.Generate();
        var expired = AgentApiKeyFormat.Generate();
        var settings = new AgentApiKeySettings
        {
            Revision = "r1",
            Keys =
            {
                new AgentApiKey
                {
                    KeyId = revoked.KeyId,
                    AgentId = "revoked-agent",
                    SecretHash = revoked.SecretHash,
                    CreatedAtUtc = Now.UtcDateTime.AddDays(-10),
                    RevokedAtUtc = Now.UtcDateTime.AddMinutes(-5),
                },
                new AgentApiKey
                {
                    KeyId = expired.KeyId,
                    AgentId = "expired-agent",
                    SecretHash = expired.SecretHash,
                    CreatedAtUtc = Now.UtcDateTime.AddDays(-10),
                    ExpiresAtUtc = Now.UtcDateTime.AddMinutes(-1),
                },
            },
        };
        provider.Accept(settings);

        async Task AuthAsync(string key)
        {
            await using var scope = sp.CreateAsyncScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            http.Request.Headers[AgentApiKeyDefaults.HeaderName] = key;
            var res = await http.AuthenticateAsync(AgentApiKeyDefaults.SchemeName);
            Assert.IsNotNull(res.Failure);
        }

        for (int i = 0; i < 3; i++) await AuthAsync(revoked.Key);
        for (int i = 0; i < 3; i++) await AuthAsync(expired.Key);
        for (int i = 0; i < 10; i++) await AuthAsync("not-a-valid-key");
        // Random unknown keys must aggregate into a single unknown_key storm bucket.
        for (int i = 0; i < 10; i++) await AuthAsync(AgentApiKeyFormat.Generate().Key);

        var anomalies = tracker.GetSnapshot().Anomalies;
        Assert.AreEqual(4, anomalies.Count);

        var revEntry = anomalies.Single(a => a.Reason == AgentApiAnomalyReasons.RevokedKey);
        Assert.AreEqual(revoked.KeyId, revEntry.KeyId);
        Assert.AreEqual("revoked-agent", revEntry.AgentId);
        Assert.AreEqual(401, revEntry.HttpStatus);

        var expEntry = anomalies.Single(a => a.Reason == AgentApiAnomalyReasons.ExpiredKey);
        Assert.AreEqual(expired.KeyId, expEntry.KeyId);
        Assert.AreEqual("expired-agent", expEntry.AgentId);

        var malEntry = anomalies.Single(a => a.Reason == AgentApiAnomalyReasons.MalformedKey);
        Assert.IsNull(malEntry.KeyId);
        Assert.AreEqual(10, malEntry.CountInWindow);

        var unkEntry = anomalies.Single(a => a.Reason == AgentApiAnomalyReasons.UnknownKey);
        Assert.IsNull(unkEntry.KeyId);
        Assert.AreEqual(10, unkEntry.CountInWindow);
    }

    [TestMethod]
    public async Task Agent_id_binding_filter_records_403_mismatch_with_key_and_claimed_header()
    {
        var tracker = new AgentApiAnomalyTracker(new FakeTimeProvider(Now), NullLogger<AgentApiAnomalyTracker>.Instance);
        var services = new ServiceCollection()
            .AddSingleton<IAgentApiAnomalyTracker>(tracker)
            .BuildServiceProvider();

        await using (services)
        {
            var identity = new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Name, "agent:enrichment-agent"),
                    new Claim(AgentApiKeyDefaults.AgentIdClaim, "enrichment-agent"),
                    new Claim(AgentApiKeyDefaults.KeyIdClaim, "abcdefghijkl"),
                ],
                AgentApiKeyDefaults.SchemeName);

            for (int i = 0; i < 3; i++)
            {
                var http = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(identity),
                    RequestServices = services,
                };
                http.Request.Headers[AgentIdBindingFilter.HeaderName] = "wrong-agent";
                var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
                var ctx = new ActionExecutingContext(action, [], new Dictionary<string, object?>(), new object());
                await new AgentIdBindingFilter().OnActionExecutionAsync(ctx, () =>
                    Task.FromResult(new ActionExecutedContext(action, [], new object())));
                Assert.AreEqual(StatusCodes.Status403Forbidden, (ctx.Result as ObjectResult)?.StatusCode);
            }
        }

        var anomaly = tracker.GetSnapshot().Anomalies.Single();
        Assert.AreEqual("abcdefghijkl", anomaly.KeyId);
        Assert.AreEqual("enrichment-agent", anomaly.AgentId);
        Assert.AreEqual("wrong-agent", anomaly.ClaimedAgentId);
        Assert.AreEqual(AgentApiAnomalyReasons.AgentIdMismatch, anomaly.Reason);
        Assert.AreEqual(403, anomaly.HttpStatus);
        Assert.AreEqual(AgentApiAnomalySeverity.Warning, anomaly.Severity);
    }

    [TestMethod]
    public async Task Rate_limiter_rejection_records_429_anomaly_for_agent_key_caller()
    {
        var store = new InMemoryMessageStore();
        var time = new FakeTimeProvider(Now);
        var generated = AgentApiKeyFormat.Generate();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimiting:Global:PermitLimit"] = "1",
            ["RateLimiting:Global:WindowSeconds"] = "60",
        }).Build();

        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services =>
        {
            services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
            services.AddRouting();
            services.AddAuthorization();
            services.AddSingleton<TimeProvider>(time);
            services.AddSingleton<IEndpointMetadataStore>(store);
            services.AddNimBusAgentApiKeys();
            services.AddNimBusRateLimiting(config);
        }).Configure(app =>
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseNimBusRateLimitCallers();
            app.UseAuthorization();
            app.UseRateLimiter();
            app.UseEndpoints(e => e.MapGet("/api/v1/agent/catalog", () => Results.Ok()));
        })).StartAsync();

        var provider = host.Services.GetRequiredService<IAgentApiKeyProvider>();
        provider.Accept(new AgentApiKeySettings
        {
            Revision = "r1",
            Keys =
            {
                new AgentApiKey
                {
                    KeyId = generated.KeyId,
                    AgentId = "enrichment-agent",
                    SecretHash = generated.SecretHash,
                    CreatedAtUtc = Now.UtcDateTime.AddDays(-1),
                },
            },
        });

        using var client = host.GetTestClient();
        // 1 permitted + 5 rejected = 6 calls
        for (int i = 0; i < 6; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/catalog");
            req.Headers.Add(AgentApiKeyDefaults.HeaderName, generated.Key);
            using var resp = await client.SendAsync(req);
            Assert.AreEqual(i == 0 ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests, resp.StatusCode);
        }

        var snapshot = host.Services.GetRequiredService<IAgentApiAnomalyTracker>().GetSnapshot();
        Assert.IsTrue(snapshot.HasCritical);
        var entry = snapshot.Anomalies.Single();
        Assert.AreEqual(generated.KeyId, entry.KeyId);
        Assert.AreEqual("enrichment-agent", entry.AgentId);
        Assert.AreEqual(AgentApiAnomalyReasons.RateLimited, entry.Reason);
        Assert.AreEqual(429, entry.HttpStatus);
        Assert.AreEqual(5, entry.CountInWindow);
        Assert.AreEqual(AgentApiAnomalySeverity.Critical, entry.Severity);
    }

    [TestMethod]
    public async Task Agent_receive_records_rapid_empty_polls_when_wait_seconds_is_zero()
    {
        var store = new InMemoryMessageStore();
        var tracker = new AgentApiAnomalyTracker(new FakeTimeProvider(Now), NullLogger<AgentApiAnomalyTracker>.Instance);
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "agent:enrichment-agent"),
                new Claim(AgentApiKeyDefaults.AgentIdClaim, "enrichment-agent"),
                new Claim(AgentApiKeyDefaults.KeyIdClaim, "abcdefghijkl"),
            ],
            AgentApiKeyDefaults.SchemeName);
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
        };

        var impl = new AgentImplementation(
            store,
            new EmptyPlatform(),
            new NoOpPublisher(),
            store,
            new NoOpHandoffFactory(),
            new NoOpSettlementService(),
            new AgentSubscriptionRegistry(),
            new ConfigurationBuilder().Build(),
            accessor,
            new AllowAllAuthorization(),
            new NoOpMasker(),
            new NoOpAudit(),
            NullLogger<AgentImplementation>.Instance,
            tracker);

        for (int i = 0; i < 10; i++)
        {
            var result = await impl.GetAgentReceiveAsync(string.Empty, waitSeconds: 0);
            Assert.IsInstanceOfType<NoContentResult>(result.Result);
        }

        var anomaly = tracker.GetSnapshot().Anomalies.Single();
        Assert.AreEqual("abcdefghijkl", anomaly.KeyId);
        Assert.AreEqual("enrichment-agent", anomaly.AgentId);
        Assert.AreEqual(AgentApiAnomalyReasons.RapidEmptyPolls, anomaly.Reason);
        Assert.AreEqual(204, anomaly.HttpStatus);
        Assert.AreEqual(10, anomaly.CountInWindow);
    }

    private sealed class EmptyPlatform : IPlatform
    {
        public IEnumerable<IEndpoint> Endpoints => [];
        public IEnumerable<IEventType> EventTypes => [];
        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => [];
        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => [];
    }

    private sealed class NoOpPublisher : IAgentEventPublisher
    {
        public Task PublishAsync(NimBus.Core.Messages.IMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoOpHandoffFactory : IHandoffClientFactory
    {
        public IHandoffClient ForEndpoint(string endpointId) => throw new NotImplementedException();
    }

    private sealed class NoOpSettlementService : IHandoffSettlementService
    {
        public bool IsSettlementInFlight(string endpointId, NimBus.MessageStore.UnresolvedEvent parked) => false;

        public Task<IActionResult> SettleAsync(
            string endpointId, string eventId, string messageId,
            NimBus.MessageStore.MessageAuditType auditType, string? auditData,
            string auditorName, HttpContext? httpContext,
            Func<NimBus.MessageStore.MessageEntity, string, Task> settle,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class AllowAllAuthorization : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(true);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(true);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());
        public string? GetCurrentUserName() => "test";
    }

    private sealed class NoOpMasker : IEventJsonMasker
    {
        public string Mask(string eventTypeId, string eventJson) => eventJson;
        public bool ContainsRedactPlaceholder(string eventTypeId, string eventJson) => false;
        public string StripMaskedMarker(string eventJson) => eventJson;
        public bool TryCollectSensitiveValues(string eventTypeId, string eventJson, [NotNullWhen(true)] out IReadOnlyCollection<string>? values)
        {
            values = null;
            return false;
        }
    }

    private sealed class NoOpAudit : IAuditLogService
    {
        public Task LogAuditAsync(NimBus.MessageStore.MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
