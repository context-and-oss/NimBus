#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Mcp;
using NimBus.WebApp.RateLimiting;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Operations;
using CoreEndpoint = NimBus.Core.Endpoints.Endpoint;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// Hosts the production MCP registration (<c>AddNimBusOperatorMcp</c>, the request guard and
/// <c>MapNimBusOperatorMcp</c>) on a TestServer, in the same pipeline order as
/// <c>Startup.Pipeline</c>, with a stub catalog and stub endpoint authorization.
/// </summary>
internal sealed class McpTestHost : IAsyncDisposable
{
    public const string TenantId = "22222222-2222-2222-2222-222222222222";
    public const string ClientId = "11111111-1111-1111-1111-111111111111";
    public const string RemoteAddressHeader = "X-Test-Remote-Address";

    /// <summary>The client application test tokens are issued to (<c>azp</c>).</summary>
    public const string AgentClientId = "44444444-4444-4444-4444-444444444444";

    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("nimbus-mcp-test-signing-key-0123456789abcdef"));

    private readonly IHost _host;

    private McpTestHost(IHost host)
    {
        _host = host;
        Server = host.GetTestServer();
    }

    public TestServer Server { get; }

    /// <summary>A service from the host, for seeding state and asserting side effects.</summary>
    public T Get<T>() where T : notnull => _host.Services.GetRequiredService<T>();

    /// <summary>A service from the host, or null when it is not registered.</summary>
    public T? Find<T>() where T : class => _host.Services.GetService<T>();

    public static string Issuer => $"https://login.microsoftonline.com/{TenantId}/v2.0";

    /// <summary>Endpoints the stub authorization grants Reader on.</summary>
    public static readonly string[] ReadableEndpoints = ["CrmEndpoint", "ErpEndpoint"];

    public static Task<McpTestHost> StartDisabledAsync()
        => StartAsync("Production", new Dictionary<string, string?> { ["NimBus:Mcp:Enabled"] = "false" });

    public static Task<McpTestHost> StartLocalDevelopmentAsync(Action<IServiceCollection>? configureServices = null)
        => StartAsync("Development", new Dictionary<string, string?>
        {
            ["NimBus:Mcp:Enabled"] = "true",
            ["EnableLocalDevAuthentication"] = "true",
        }, configureServices);

    public static Task<McpTestHost> StartEntraAsync(Action<IServiceCollection>? configureServices = null)
        => StartEntraAsync(new Dictionary<string, string?>(), configureServices);

    /// <summary>Entra mode with extra settings, such as <c>NimBus:Mcp:Entra:Scopes:0</c>.</summary>
    public static Task<McpTestHost> StartEntraAsync(IReadOnlyDictionary<string, string?> extraSettings, Action<IServiceCollection>? configureServices = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["NimBus:Mcp:Enabled"] = "true",
            ["NimBus:Mcp:Entra:TenantId"] = TenantId,
            ["NimBus:Mcp:Entra:ClientId"] = ClientId,
            ["NimBus:Mcp:AllowedOrigins:0"] = "https://agents.example",
        };
        foreach (var (key, value) in extraSettings)
            settings[key] = value;
        return StartAsync("Production", settings, configureServices);
    }

    /// <summary>The setting the Aspire AppHost passes, with or without the local-dev bypass.</summary>
    public static Task<McpTestHost> StartAspireAsync(bool localDevBypass)
        => StartAsync("Development", new Dictionary<string, string?>
        {
            ["NimBus:Mcp:EnableForLocalDevelopment"] = "true",
            ["EnableLocalDevAuthentication"] = localDevBypass ? "true" : "false",
        });

    private static async Task<McpTestHost> StartAsync(string environment, Dictionary<string, string?> settings, Action<IServiceCollection>? configureServices = null)
    {
        settings["Environment"] = "test";

        var builder = new HostBuilder()
            .UseEnvironment(environment)
            .ConfigureAppConfiguration(config => config.AddInMemoryCollection(settings))
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices((context, services) =>
                {
                    services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
                    services.AddRouting();
                    services.AddHttpContextAccessor();
                    services.AddSingleton<IPlatform>(new TestCatalog());
                    services.AddSingleton(new StubAccess());
                    services.AddScoped<IEndpointAuthorizationService, StubAuthorization>();

                    // The shared operator-command path the write tools (and get_message's
                    // version) run through, over an in-memory store with recording sinks.
                    var store = new InMemoryMessageStore();
                    services.AddSingleton(store);
                    services.AddSingleton<IMessageTrackingStore>(store);
                    services.AddSingleton<IEndpointMetadataStore>(store);
                    // The operation journal, so the write tools run journaled.
                    services.AddSingleton<IOperatorOperationStore>(store);
                    // Approval requests.
                    services.AddSingleton<IApprovalRequestStore>(store);
                    // Alert subscriptions, for the endpoint setup tools.
                    services.AddSingleton<ISubscriptionStore>(store);
                    // Alert rules, for endpoint configuration and worklist tests.
                    services.AddSingleton<IAlertRuleStore>(store);
                    services.AddSingleton<RecordingManagerClient>();
                    services.AddSingleton<IManagerClient>(sp => sp.GetRequiredService<RecordingManagerClient>());
                    services.AddSingleton<RecordingAuditLog>();
                    services.AddSingleton<IAuditLogService>(sp => sp.GetRequiredService<RecordingAuditLog>());
                    services.AddScoped<IOperatorCommands, OperatorCommandCoordinator>();

                    // The recovery commands, over recording handoff clients, a
                    // recording admin service and a fake broker that holds no messages.
                    services.AddSingleton<RecordingHandoffClients>();
                    services.AddSingleton<NimBus.SDK.IHandoffClientFactory>(sp => sp.GetRequiredService<RecordingHandoffClients>());
                    services.AddSingleton<RecordingReprocess>();
                    services.AddSingleton(sp => sp.GetRequiredService<RecordingReprocess>().Admin);
                    services.AddSingleton(new HandoffSettlementTracker(TimeProvider.System));
                    // An instance, so the container never disposes the fake (its base DisposeAsync needs a connection).
                    services.AddSingleton(new DeferredMessageInspectorTests.FakeClient());
                    services.AddScoped(sp => new DeferredTrackingRecovery(
                        sp.GetRequiredService<IMessageTrackingStore>(),
                        sp.GetRequiredService<DeferredMessageInspectorTests.FakeClient>(),
                        null,
                        NullLogger.Instance));
                    services.AddScoped<IOperatorRecoveryCommands, OperatorRecoveryCommands>();
                    services.AddSingleton<NimBus.Core.Messages.PII.IEventJsonMasker>(NimBus.Core.Messages.PII.NullEventJsonMasker.Instance);
                    services.AddSingleton<PayloadRedaction>();

                    // The REST implementations the read tools delegate to. Unconfigured
                    // fakes by default; tests replace them through configureServices.
                    services.AddSingleton(InterfaceFake<NimBus.WebApp.ManagementApi.IEndpointApiController>.Create().Instance);
                    services.AddSingleton(InterfaceFake<NimBus.WebApp.ManagementApi.IEventApiController>.Create().Instance);
                    services.AddSingleton(InterfaceFake<NimBus.WebApp.ManagementApi.IMonitorApiController>.Create().Instance);
                    services.AddSingleton(InterfaceFake<NimBus.WebApp.ManagementApi.IMessageApiController>.Create().Instance);
                    services.AddSingleton(InterfaceFake<NimBus.WebApp.ManagementApi.IMetricsApiController>.Create().Instance);
                    services.AddSingleton(InterfaceFake<NimBus.WebApp.Services.Insights.IFailedInsightsQuery>.Create().Instance);

                    // Mirrors the local-dev branch of Startup.AddAuthenticationStack.
                    var authentication = services.AddAuthentication();
                    if (context.HostingEnvironment.IsDevelopment())
                    {
                        authentication.AddScheme<AuthenticationSchemeOptions, LocalDevAuthHandler>(
                            LocalDevAuthHandler.SchemeName, null);
                    }

                    services.AddAuthorization();
                    services.AddNimBusRateLimiting(context.Configuration);
                    services.AddNimBusOperatorMcp(context.Configuration, context.HostingEnvironment);

                    // Validate test tokens offline: no metadata download.
                    services.PostConfigure<JwtBearerOptions>(McpAuthenticationSchemes.Bearer, options =>
                    {
                        options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                            new OpenIdConnectConfiguration { Issuer = Issuer });
                        options.TokenValidationParameters.IssuerSigningKey = SigningKey;
                    });

                    configureServices?.Invoke(services);
                });
                web.Configure(app =>
                {
                    // Test seam: lets a test present a non-loopback caller.
                    app.Use((ctx, next) =>
                    {
                        if (ctx.Request.Headers.TryGetValue(RemoteAddressHeader, out var address))
                            ctx.Connection.RemoteIpAddress = IPAddress.Parse(address!);
                        return next(ctx);
                    });
                    app.UseRouting();
                    app.UseNimBusOperatorMcpGuard();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseRateLimiter();
                    app.UseEndpoints(endpoints => endpoints.MapNimBusOperatorMcp());
                });
            });

        return new McpTestHost(await builder.StartAsync());
    }

    /// <summary>Creates an MCP client over the TestServer, optionally with a bearer token and Origin.</summary>
    public async Task<McpClient> CreateClientAsync(string? bearerToken = null, string? origin = null)
    {
        var http = Server.CreateClient();
        if (bearerToken is not null)
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
        if (origin is not null)
            http.DefaultRequestHeaders.Add("Origin", origin);

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(Server.BaseAddress, "/mcp") },
            http,
            NullLoggerFactory.Instance,
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    /// <summary>Sends a raw MCP tools/list POST, for asserting status codes the client would hide.</summary>
    public async Task<HttpResponseMessage> PostToolsListAsync(Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        configure?.Invoke(request);
        return await Server.CreateClient().SendAsync(request);
    }

    public static string CreateToken(
        string audience = ClientId,
        string? scopes = "nimbus.observe",
        string? roles = null,
        string issuer = "",
        string oid = "33333333-3333-3333-3333-333333333333",
        string azp = AgentClientId,
        string? name = "Agent Operator")
    {
        var claims = new Dictionary<string, object>
        {
            ["oid"] = oid,
            ["tid"] = TenantId,
            ["azp"] = azp,
        };
        // Entra app-only tokens carry no name claim; pass null to model one.
        if (name is not null) claims["name"] = name;
        if (scopes is not null) claims["scp"] = scopes;
        // Space-separated, like scp: a workload can hold several app roles.
        if (roles is not null) claims["roles"] = roles.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer.Length == 0 ? Issuer : issuer,
            Audience = audience,
            Claims = claims,
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private sealed class TestCatalog : Platform
    {
        public TestCatalog()
        {
            AddEndpoint(new CrmEndpoint());
            AddEndpoint(new ErpEndpoint());
            AddEndpoint(new BillingEndpoint());
        }
    }

    private sealed class CustomerChanged : Event
    {
        public Dictionary<string, CustomerContact>? Contacts { get; set; }
    }

    private sealed class CustomerContact
    {
        [NimBus.Core.Messages.PII.Sensitive]
        public string? Email { get; set; }
    }

    private sealed class CrmEndpoint : CoreEndpoint
    {
        public CrmEndpoint() => Produces<CustomerChanged>();
    }

    private sealed class ErpEndpoint : CoreEndpoint
    {
        public ErpEndpoint() => Consumes<CustomerChanged>();
    }

    private sealed class BillingEndpoint : CoreEndpoint { }

    private sealed class StubAuthorization(StubAccess access, IHttpContextAccessor http) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null)
            => Task.FromResult(Grants(required, endpointId, access.Contributor, access.Owners));

        public Task<bool> HasRoleFreshAsync(AccessRole required, string endpointId)
            => Task.FromResult(Grants(required, endpointId, access.ContributorFresh ?? access.Contributor, access.OwnersFresh ?? access.Owners));

        private bool Grants(AccessRole required, string? endpointId, bool contributor, IReadOnlyCollection<string> owners)
        {
            // A site Owner holds every role everywhere.
            if (access.SiteOwner)
                return true;

            if (endpointId is null)
                return required <= AccessRole.Reader && access.SiteReader;

            if (owners.Contains(endpointId, StringComparer.OrdinalIgnoreCase))
                return true;

            var readable = ReadableEndpoints.Contains(endpointId, StringComparer.OrdinalIgnoreCase);
            return readable && (required <= AccessRole.Reader || (contributor && required <= AccessRole.Contributor));
        }

        public Task<bool> CanReadPiiAsync() => Task.FromResult(access.PiiReader);

        public Task<CurrentUserAccess> GetCurrentUserAccessAsync()
        {
            var roles = ReadableEndpoints.ToDictionary(
                id => id, _ => access.Contributor ? AccessRole.Contributor : AccessRole.Reader, StringComparer.OrdinalIgnoreCase);
            foreach (var owned in access.Owners)
                roles[owned] = AccessRole.Owner;

            return Task.FromResult(new CurrentUserAccess
            {
                ObjectId = "33333333-3333-3333-3333-333333333333",
                SiteRole = access.SiteOwner ? AccessRole.Owner : access.SiteReader ? AccessRole.Reader : AccessRole.None,
                IsPiiReader = access.PiiReader,
                EndpointRoles = roles,
            });
        }

        // The real name resolution, so a token without a name claim is named as in production.
        public string? GetCurrentUserName() => PrincipalNames.Resolve(http.HttpContext?.User) ?? "Agent Operator";
    }

    /// <summary>What the stub authorization grants beyond Reader on <see cref="ReadableEndpoints"/>.</summary>
    public sealed class StubAccess
    {
        /// <summary>Site-wide Reader, the floor for cross-endpoint search and metrics.</summary>
        public bool SiteReader { get; init; }

        /// <summary>Site Owner: every role on every endpoint.</summary>
        public bool SiteOwner { get; init; }

        /// <summary>PiiReader: may see raw payloads.</summary>
        public bool PiiReader { get; init; }

        /// <summary>Contributor on <see cref="ReadableEndpoints"/>: may change messages there.</summary>
        public bool Contributor { get; init; }

        /// <summary>The fresh access-control answer, when it differs from the cached grant.</summary>
        public bool? ContributorFresh { get; init; }

        /// <summary>Endpoints the caller is Owner on, which implies every lower role there.</summary>
        public IReadOnlyCollection<string> Owners { get; init; } = [];

        /// <summary>The fresh access-control answer for <see cref="Owners"/>, when it differs from the cached grant.</summary>
        public IReadOnlyCollection<string>? OwnersFresh { get; init; }
    }

    /// <summary>
    /// Registers <paramref name="store"/> as every store the MCP tools use, alert subscriptions
    /// included, and <paramref name="webhooks"/> when given, for the endpoint setup tools.
    /// </summary>
    public static void UseStore(IServiceCollection services, InMemoryMessageStore store, NimBus.Alerts.AlertWebhookOptions? webhooks = null)
    {
        services.AddSingleton(store);
        services.AddSingleton<IMessageTrackingStore>(store);
        services.AddSingleton<IEndpointMetadataStore>(store);
        services.AddSingleton<IOperatorOperationStore>(store);
        services.AddSingleton<IApprovalRequestStore>(store);
        services.AddSingleton<ISubscriptionStore>(store);
        if (webhooks is not null)
            services.AddSingleton(webhooks);
    }

    /// <summary>Records the commands the coordinator publishes.</summary>
    public sealed class RecordingManagerClient : IManagerClient, IManagerCommandClient
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _sent = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _commandIds = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _payloads = new();

        public IReadOnlyList<string> Sent => _sent.ToList();

        /// <summary>The payload of each resubmit, in order.</summary>
        public IReadOnlyList<string> Payloads => _payloads.ToList();

        /// <summary>The message ids journaled commands were published under, in order.</summary>
        public IReadOnlyList<string> CommandIds => _commandIds.ToList();

        /// <summary>When set, the next send throws it (once).</summary>
        public Exception? FailNextSend { get; set; }

        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson, string commandMessageId)
        {
            ThrowIfFailing();
            _commandIds.Enqueue(commandMessageId);
            return Resubmit(errorResponse, endpoint, eventTypeId, eventJson);
        }

        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId, string commandMessageId)
        {
            ThrowIfFailing();
            _commandIds.Enqueue(commandMessageId);
            return Skip(errorResponse, endpoint, eventTypeId);
        }

        private void ThrowIfFailing()
        {
            var failure = FailNextSend;
            if (failure is null)
                return;
            FailNextSend = null;
            throw failure;
        }

        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson)
        {
            _sent.Enqueue($"resubmit:{endpoint}:{errorResponse.EventId}");
            _payloads.Enqueue(eventJson);
            return Task.CompletedTask;
        }

        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId)
        {
            _sent.Enqueue($"skip:{endpoint}:{errorResponse.EventId}");
            return Task.CompletedTask;
        }
    }

    /// <summary>One handoff settlement the recovery commands sent.</summary>
    public sealed record SentSettlement(string EndpointId, bool Completed, NimBus.SDK.HandoffSettlement Coordinates, string? Details, string? ErrorText, string? ErrorType);

    /// <summary>Records the handoff settlements the recovery commands send.</summary>
    public sealed class RecordingHandoffClients : NimBus.SDK.IHandoffClientFactory
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<SentSettlement> _sent = new();

        public IReadOnlyList<SentSettlement> Sent => _sent.ToList();

        /// <summary>When set, the next send throws it (once).</summary>
        public Exception? FailNextSend { get; set; }

        public NimBus.SDK.IHandoffClient ForEndpoint(string endpointId) => new Client(this, endpointId);

        private sealed class Client(RecordingHandoffClients owner, string endpointId) : NimBus.SDK.IHandoffClient
        {
            public Task CompleteAsync(NimBus.SDK.HandoffSettlement coords, object? result = null, System.Threading.CancellationToken cancellationToken = default)
                => Send(new SentSettlement(endpointId, true, coords, result as string, null, null));

            public Task FailAsync(NimBus.SDK.HandoffSettlement coords, string errorText, string? errorType = null, System.Threading.CancellationToken cancellationToken = default)
                => Send(new SentSettlement(endpointId, false, coords, null, errorText, errorType));

            private Task Send(SentSettlement settlement)
            {
                if (owner.FailNextSend is { } failure)
                {
                    owner.FailNextSend = null;
                    return Task.FromException(failure);
                }

                owner._sent.Enqueue(settlement);
                return Task.CompletedTask;
            }
        }
    }

    /// <summary>Records the deferred reprocess requests the recovery commands make.</summary>
    public sealed class RecordingReprocess
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _requests = new();

        public RecordingReprocess()
        {
            Admin = InterfaceFake<IAdminService>.Create().On("ReprocessDeferredAsync", args =>
            {
                _requests.Enqueue($"{args[0]}/{args[1]}");
                return Task.FromResult(new NimBus.WebApp.ManagementApi.DeferredReprocessResult
                {
                    SessionId = (string)args[1]!, SessionStateCleared = true, ProcessRequestSent = true, Errors = new List<string>(),
                });
            }).Instance;
        }

        public IAdminService Admin { get; }

        /// <summary>The endpoint/session pairs reprocessed, in order.</summary>
        public IReadOnlyList<string> Requests => _requests.ToList();
    }

    /// <summary>One recorded audit row.</summary>
    public sealed record AuditRow(MessageAuditType Type, bool Denied, string? Data, bool Required)
    {
        /// <summary>Who the row is recorded under: the override, else the request's principal.</summary>
        public string? Auditor { get; init; }

        public string? EndpointId { get; init; }

        public string? EventId { get; init; }
    }

    /// <summary>Records audit rows, marking the required ones.</summary>
    public sealed class RecordingAuditLog : IAuditLogService
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<AuditRow> _rows = new();

        public IReadOnlyList<AuditRow> Rows => _rows.ToList();

        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            System.Threading.CancellationToken cancellationToken = default)
        {
            _rows.Enqueue(new AuditRow(type, accessDenied, data, false) { Auditor = Auditor(context, auditorNameOverride), EndpointId = endpointId, EventId = eventId });
            return Task.CompletedTask;
        }

        public Task LogRequiredAuditAsync(MessageAuditType type, HttpContext context, string? data = null, string? eventId = null,
            string? endpointId = null, string? eventTypeId = null, System.Threading.CancellationToken cancellationToken = default)
        {
            _rows.Enqueue(new AuditRow(type, false, data, true) { Auditor = Auditor(context, null), EndpointId = endpointId, EventId = eventId });
            return Task.CompletedTask;
        }

        public Task LogRequiredAuditForAsync(string auditorName, MessageAuditType type, HttpContext context, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, System.Threading.CancellationToken cancellationToken = default)
        {
            _rows.Enqueue(new AuditRow(type, false, data, true) { Auditor = auditorName, EndpointId = endpointId, EventId = eventId });
            return Task.CompletedTask;
        }

        private static string? Auditor(HttpContext? context, string? overrideName)
            => string.IsNullOrWhiteSpace(overrideName) ? PrincipalNames.Resolve(context?.User) : overrideName;
    }
}
