#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore.States;
using NimBus.WebApp.Mcp.Access;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Walks every routed WebApp endpoint without credentials and expects each to refuse the caller,
/// except an explicit, reviewed allowlist (T4 in docs/plan/2026-11-27-codebase-review-follow-ups.md).
/// The host is the real <see cref="Startup"/> (ConfigureServices and Configure) in Production with
/// dual sign-in (Entra ID and NimBus Identity) and the operator MCP endpoint enabled, so it routes
/// the widest surface. Only infrastructure is substituted; see <see cref="SubstituteInfrastructure"/>.
/// A new action, controller, mapped endpoint or <c>[AllowAnonymous]</c> that answers anonymously
/// fails this test until it is added to <see cref="AnonymousAllowlist"/> with a reason. Every other
/// endpoint must answer 401 or 403, except the few protected pages in <see cref="SignInChallengeList"/>
/// whose challenge production sends as a sign-in redirect.
/// </summary>
[TestClass]
public class AuthorizationSweepTests
{
    private const string SweepIdHeader = "X-NimBus-Authorization-Sweep";
    private const string EntraAuthorizeEndpoint =
        "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000002/oauth2/v2.0/authorize";

    /// <summary>
    /// The endpoints that are anonymous by design. Each entry is an HTTP method (<c>*</c> for every
    /// method the endpoint accepts) and a route pattern as <c>RoutePattern.RawText</c> reports it.
    /// The list is exact in both directions: a new anonymous endpoint fails the sweep until it is
    /// added here, and an entry that matches no routed endpoint fails it until it is removed.
    /// </summary>
    private static readonly IReadOnlyList<AllowlistEntry> AnonymousAllowlist =
    [
        // Health probes and status monitors poll this without a session; the body is trimmed for
        // anonymous callers (GH#93). Exempted by AllowAnonymousActionsConvention.
        new("GET", "api/app/stats"),
        new("GET", "api/v1/app/stats"),

        // Called by the Resolver / Change Feed, not a person, and gated by its own webhook key
        // (StorageHookApiController.Anonymous.cs, StorageHookWebhookKeyTests).
        new("POST", "api/storagehook/cosmos/{endpointId}"),
        new("POST", "api/v1/storagehook/cosmos/{endpointId}"),

        // Liveness and readiness probes (Startup.Configure MapHealthChecks): load balancers and
        // orchestrators call them without credentials. They report a status only.
        new("*", "/health"),
        new("*", "/alive"),
        new("*", "/ready"),

        // An unknown /api route answers a 404 problem instead of the SPA (MapNimBusApiNotFound).
        // It routes nowhere, so there is nothing behind it to protect.
        new("*", "/api/{**path}"),

        // The SPA shell (MapFallbackToFile): static, holds no data, and its OnPrepareResponse
        // redirects anonymous callers to the login page. Every API call it makes is authorized.
        new("*", "{*path:nonfile}"),

        // The Monitor wall's shell: a wall display authenticates its API calls with a dashboard
        // token carried in the URL fragment, which the server never sees (Startup.Configure).
        new("*", "Monitor"),

        // NimBus Identity's sign-in pages: a person must reach them before having a session.
        // AccountController carries a class-level [AllowAnonymous].
        new("GET", "account/login"),
        new("POST", "account/login"),
        new("GET", "account/register"),
        new("POST", "account/register"),
        new("GET", "account/confirm-email"),
        new("GET", "account/forgot-password"),
        new("POST", "account/forgot-password"),
        new("GET", "account/reset-password"),
        new("POST", "account/reset-password"),
        new("POST", "account/logout"),

        // The SPA asks who is signed in before it knows whether anyone is; an anonymous caller
        // gets an unauthenticated answer. Logging out without a session is a no-op.
        // AuthApiController marks both [AllowAnonymous].
        new("GET", "api/auth/me"),
        new("GET", "api/v1/auth/me"),
        new("POST", "api/auth/logout"),
        new("POST", "api/v1/auth/logout"),

        // Microsoft Identity UI (AddMicrosoftIdentityUI, Entra and dual modes): the actions that
        // start an Entra sign-in, sign-out, password reset or profile edit. The library's
        // AccountController carries a class-level [AllowAnonymous]; each action only redirects to Entra.
        new("GET", "MicrosoftIdentity/Account/SignIn/{scheme?}"),
        new("GET", "MicrosoftIdentity/Account/Challenge/{scheme?}"),
        new("GET", "MicrosoftIdentity/Account/SignOut/{scheme?}"),
        new("GET", "MicrosoftIdentity/Account/ResetPassword/{scheme?}"),
        new("GET", "MicrosoftIdentity/Account/EditProfile/{scheme?}"),
    ];

    /// <summary>
    /// The protected (non-<c>[AllowAnonymous]</c>) endpoints whose challenge is a sign-in redirect
    /// rather than a bare 401/403. Production answers a 401 only for <c>/api</c> and hub paths
    /// (<c>NimBusCookieAuthenticationEvents.IsApiOrHubPath</c>, used by the cookie
    /// <c>OnRedirectToLogin</c> and the OIDC <c>OnRedirectToIdentityProvider</c> override in
    /// Startup.Security); a browser navigation to any other protected page is redirected to sign in.
    /// Each entry must answer an anonymous request with a 302 to the NimBus Identity login or the
    /// Entra authorize endpoint, and must declare no <c>[AllowAnonymous]</c>. The list is exact in
    /// both directions, like <see cref="AnonymousAllowlist"/>: any other 302 is a violation, and an
    /// entry that matches no endpoint or no longer redirects fails until it is removed.
    /// </summary>
    private static readonly IReadOnlyList<AllowlistEntry> SignInChallengeList =
    [
        // The browser sign-in entry point: LoginController.Index carries [Authorize], so an anonymous
        // navigation is challenged, which starts the sign-in, then lands back on the SPA.
        new("GET", "login"),
    ];

    private static IHost _host = null!;
    private static readonly ConcurrentDictionary<string, Endpoint?> MatchedEndpoints = new();
    private static int _clientAddress;

    [ClassInitialize]
    public static async Task ClassInit(TestContext _)
    {
        var settings = new Dictionary<string, string?>
        {
            ["NimBus:StorageProvider"] = "sqlserver",
            ["SqlConnection"] = "Server=localhost;Database=unused;Integrated Security=true;TrustServerCertificate=true",
            ["ServiceBusNamespace"] = "unit-test",
            // Dual sign-in: Entra ID and NimBus Identity, so both the Identity and the
            // Microsoft Identity UI controllers are routed.
            ["AzureAd:Instance"] = "https://login.microsoftonline.com/",
            ["AzureAd:TenantId"] = "00000000-0000-0000-0000-000000000002",
            ["AzureAd:ClientId"] = "00000000-0000-0000-0000-000000000001",
            ["NimBusIdentity:ConnectionString"] = "Server=localhost;Database=unused;Integrated Security=true",
            // The operator MCP endpoint, behind its own Entra registration.
            ["NimBus:Mcp:Enabled"] = "true",
            ["NimBus:Mcp:Entra:TenantId"] = "00000000-0000-0000-0000-000000000003",
            ["NimBus:Mcp:Entra:ClientId"] = "00000000-0000-0000-0000-000000000004",
        };

        _host = await new HostBuilder()
            .UseEnvironment("Production")
            .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(settings))
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Critical))
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices((context, services) =>
                {
                    new Startup(context.Configuration, context.HostingEnvironment).ConfigureServices(services);
                    SubstituteInfrastructure(services);
                });
                web.Configure((context, app) =>
                    new Startup(context.Configuration, context.HostingEnvironment).Configure(app, context.HostingEnvironment));
            })
            .StartAsync();
    }

    [ClassCleanup]
    public static async Task ClassCleanup()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [TestMethod]
    public void The_approval_requests_resolve_from_the_real_container()
    {
        // Spec 051 §3: the inbox's API, the service behind it and the MCP tools are wired by two
        // registrations (the API and the MCP server); a missing dependency would only show on
        // the first signed-in call.
        using var scope = _host.Services.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext =
            new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services };

        Assert.IsNotNull(services.GetRequiredService<NimBus.WebApp.ManagementApi.IApprovalsApiController>());
        Assert.IsNotNull(services.GetRequiredService<NimBus.WebApp.Services.Approvals.ApprovalRequestService>());
        Assert.IsNotNull(ActivatorUtilities.CreateInstance<NimBus.WebApp.Mcp.Tools.OperatorApprovalTools>(services));
        Assert.IsNotNull(_host.Services.GetRequiredService<NimBus.WebApp.Services.Approvals.IApprovalNotifier>());
        // Registered once, though both registrations ask for it.
        Assert.IsNotNull(_host.Services.GetRequiredService<NimBus.WebApp.Services.Approvals.ApprovalRequestWorker>());
    }

    [TestMethod]
    public async Task Every_endpoint_requires_authentication_except_allowlist()
    {
        var violations = await SweepAsync(AnonymousAllowlist, SignInChallengeList);

        if (violations.Count > 0)
        {
            Assert.Fail(
                $"{violations.Count} authorization sweep violation(s). Protect the endpoint so it answers 401 or 403, " +
                $"or add it to {nameof(AnonymousAllowlist)} (or, for a protected page challenged with a sign-in " +
                $"redirect, {nameof(SignInChallengeList)}) with a comment saying why:{Environment.NewLine}" +
                string.Join(Environment.NewLine, violations));
        }
    }

    [TestMethod]
    public async Task The_sweep_reports_every_unlisted_anonymous_endpoint_and_every_stale_entry()
    {
        // Drop two anonymous endpoints from the allowlist and add one that routes nowhere: one run
        // must name all three, not stop at the first.
        var allowlist = AnonymousAllowlist
            .Where(e => e.Pattern is not ("api/auth/me" or "account/forgot-password"))
            .Append(new AllowlistEntry("GET", "api/no-such-endpoint"))
            .ToList();

        var violations = await SweepAsync(allowlist, SignInChallengeList);

        Assert.IsTrue(violations.Any(v => v.StartsWith("GET api/auth/me ", StringComparison.Ordinal) && v.Contains("→ 200", StringComparison.Ordinal)), string.Join(Environment.NewLine, violations));
        Assert.IsTrue(violations.Any(v => v.StartsWith("GET account/forgot-password ", StringComparison.Ordinal)), string.Join(Environment.NewLine, violations));
        Assert.IsTrue(violations.Any(v => v.StartsWith("POST account/forgot-password ", StringComparison.Ordinal)), string.Join(Environment.NewLine, violations));
        Assert.IsTrue(violations.Contains("Allowlist entry GET api/no-such-endpoint matches no routed endpoint; remove it"), string.Join(Environment.NewLine, violations));
        Assert.HasCount(4, violations, string.Join(Environment.NewLine, violations));
    }

    [TestMethod]
    public async Task The_sweep_holds_the_sign_in_challenge_list_exact()
    {
        // A sign-in redirect is accepted only from an endpoint on the list. Dropping GET login must
        // report its 302; an entry for an endpoint that answers 401, one for an [AllowAnonymous]
        // action and one that routes nowhere must each be reported as an entry to remove.
        var anonymous = AnonymousAllowlist.Where(e => e.Pattern != "api/auth/logout").ToList();
        var challenge = new List<AllowlistEntry>
        {
            new("GET", "api/v1/event-types"),
            new("POST", "api/auth/logout"),
            new("GET", "no-such-page"),
        };

        var violations = await SweepAsync(anonymous, challenge);
        var report = string.Join(Environment.NewLine, violations);

        Assert.IsTrue(violations.Any(v => v.StartsWith("GET login ", StringComparison.Ordinal) && v.Contains("→ 302", StringComparison.Ordinal)), report);
        Assert.IsTrue(violations.Any(v => v.StartsWith("Sign-in challenge entry GET api/v1/event-types ", StringComparison.Ordinal) && v.Contains("answered 401", StringComparison.Ordinal)), report);
        Assert.IsTrue(violations.Any(v => v.StartsWith("Sign-in challenge entry POST api/auth/logout ", StringComparison.Ordinal) && v.Contains("[AllowAnonymous]", StringComparison.Ordinal)), report);
        Assert.IsTrue(violations.Contains("Sign-in challenge entry GET no-such-page matches no routed endpoint; remove it"), report);
    }

    // Sends one anonymous request per endpoint and HTTP method and returns every violation: a
    // non-allowlisted endpoint that does not refuse the caller, a request that routing did not match
    // to the endpoint it was built for, and an allowlist entry that matches no endpoint.
    // A sign-in challenge entry is accepted only when the endpoint is protected and answers with a
    // sign-in redirect; any other answer from it is a violation.
    private static async Task<IReadOnlyList<string>> SweepAsync(
        IReadOnlyList<AllowlistEntry> allowlist, IReadOnlyList<AllowlistEntry> challengeList)
    {
        var endpoints = _host.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(IsProductionEndpoint)
            .ToList();
        AssertSweepCoversEverySurface(endpoints);

        // The site Owner's MCP access policy is read from storage; hand the production provider an
        // enabled policy the way a save through the Admin API does, so /mcp reaches authorization
        // instead of answering 503 for an unreadable policy.
        _host.Services.GetRequiredService<IMcpAccessPolicyProvider>().Accept(new McpAccessSettings { Enabled = true });

        var violations = new List<string>();
        var usedEntries = new HashSet<AllowlistEntry>();
        var usedChallengeEntries = new HashSet<AllowlistEntry>();
        using var client = _host.GetTestServer().CreateClient();
        client.BaseAddress = new Uri("https://localhost/");

        foreach (var endpoint in endpoints)
        {
            var path = BuildPath(endpoint.RoutePattern);
            foreach (var method in MethodsOf(endpoint))
            {
                var entry = allowlist.FirstOrDefault(e => e.Matches(method, endpoint));
                if (entry is not null)
                {
                    usedEntries.Add(entry);
                    if (IsControllerAction(endpoint) && !DeclaresAnonymous(endpoint))
                    {
                        violations.Add($"Allowlist entry {entry} names {Describe(endpoint)}, which declares no [AllowAnonymous]; remove the entry");
                    }
                }

                var challengeEntry = entry is null ? challengeList.FirstOrDefault(e => e.Matches(method, endpoint)) : null;
                if (challengeEntry is not null)
                {
                    usedChallengeEntries.Add(challengeEntry);
                }

                var outcome = await SendAnonymousAsync(client, method, path);
                if (outcome.Matched is null || !SameEndpoint(outcome.Matched, endpoint))
                {
                    violations.Add($"{method} {Describe(endpoint)} → request {path} matched {outcome.Matched?.DisplayName ?? "no endpoint"} (status {outcome.Status}); fix the sweep's path builder");
                }
                else if (challengeEntry is not null)
                {
                    if (IsControllerAction(endpoint) && DeclaresAnonymous(endpoint))
                    {
                        violations.Add($"Sign-in challenge entry {challengeEntry} names {Describe(endpoint)}, which declares [AllowAnonymous]; remove the entry");
                    }
                    else if (!outcome.SignInRedirect)
                    {
                        violations.Add($"Sign-in challenge entry {challengeEntry} names {Describe(endpoint)}, which answered {outcome.Status} rather than a sign-in redirect; remove the entry");
                    }
                }
                else if (entry is null && !outcome.Refused)
                {
                    violations.Add($"{method} {Describe(endpoint)} → {outcome.Status} for an anonymous request to {path}");
                }
            }
        }

        foreach (var stale in allowlist.Except(usedEntries))
        {
            violations.Add($"Allowlist entry {stale} matches no routed endpoint; remove it");
        }

        foreach (var stale in challengeList.Except(usedChallengeEntries))
        {
            violations.Add($"Sign-in challenge entry {stale} matches no routed endpoint; remove it");
        }

        return violations;
    }

    private static async Task<SweepOutcome> SendAnonymousAsync(HttpClient client, string method, string path)
    {
        var sweepId = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add(SweepIdHeader, sweepId);
        try
        {
            using var response = await client.SendAsync(request);
            MatchedEndpoints.TryRemove(sweepId, out var matched);
            return new SweepOutcome(
                matched,
                ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture),
                Refused: response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                SignInRedirect: IsSignInRedirect(response));
        }
        catch (Exception ex)
        {
            // An endpoint that runs far enough to throw was not refused by authorization.
            MatchedEndpoints.TryRemove(sweepId, out var matched);
            return new SweepOutcome(matched, "threw " + ex.GetBaseException().GetType().Name, Refused: false, SignInRedirect: false);
        }
    }

    // The challenge a browser navigation to a protected non-API page receives: a 302 to the NimBus
    // Identity login or the Entra authorize endpoint. Accepted only for SignInChallengeList entries.
    private static bool IsSignInRedirect(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.Redirect || response.Headers.Location is not { } location)
            return false;

        var absolute = location.IsAbsoluteUri ? location : new Uri(new Uri("https://localhost/"), location);
        return absolute.GetLeftPart(UriPartial.Path) == EntraAuthorizeEndpoint
            || (absolute.Host == "localhost" && absolute.AbsolutePath == "/account/login");
    }

    private static bool IsControllerAction(RouteEndpoint endpoint) =>
        endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is not null;

    // An action is anonymous by intent when it carries [AllowAnonymous] or the
    // AllowAnonymousFilter that AllowAnonymousActionsConvention adds.
    private static bool DeclaresAnonymous(RouteEndpoint endpoint) =>
        endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null
        || endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()!.FilterDescriptors.Any(f => f.Filter is IAllowAnonymousFilter);

    // Controllers defined in this test assembly are picked up as an application part of the test
    // host; they are not part of the WebApp's surface.
    private static bool IsProductionEndpoint(RouteEndpoint endpoint) =>
        endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo.Assembly != typeof(AuthorizationSweepTests).Assembly;

    // The swept set must reach every kind of endpoint the WebApp maps, so a change to the host
    // that drops one (MCP off, say) is noticed rather than silently narrowing the sweep.
    private static void AssertSweepCoversEverySurface(IReadOnlyList<RouteEndpoint> endpoints)
    {
        Assert.IsTrue(endpoints.Any(e => e.Metadata.GetMetadata<ControllerActionDescriptor>() is not null), "no MVC controller actions were swept");
        Assert.IsTrue(endpoints.Any(e => e.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo.Assembly == typeof(Microsoft.Identity.Web.UI.Areas.MicrosoftIdentity.Controllers.AccountController).Assembly), "the Microsoft Identity UI actions were not swept");
        Assert.IsTrue(endpoints.Any(e => e.RoutePattern.RawText == "/health"), "the health checks were not swept");
        Assert.IsTrue(endpoints.Any(e => e.RoutePattern.RawText?.StartsWith(Constants.AppEndpoints.GridEventHub, StringComparison.OrdinalIgnoreCase) == true), "the GridEventsHub endpoints were not swept");
        Assert.IsTrue(endpoints.Any(e => e.DisplayName?.StartsWith("Fallback", StringComparison.Ordinal) == true), "the fallback endpoints were not swept");
        Assert.IsTrue(endpoints.Any(e => e.RoutePattern.RawText?.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase) == true), "the MCP endpoint was not swept");
    }

    // Removes or replaces only what would reach real infrastructure. Authentication schemes,
    // authorization policies, the global AuthorizeFilter, AllowAnonymousActionsConvention and the
    // endpoint mappings all stay exactly as Startup registered them.
    private static void SubstituteInfrastructure(IServiceCollection services)
    {
        // Background work (heartbeats, simulation, reconcilers, Identity bootstrap) would reach
        // Service Bus and SQL Server; it plays no part in authorization.
        foreach (var hosted in services.Where(s => s.ServiceType == typeof(IHostedService)).ToList())
        {
            services.Remove(hosted);
        }

        // The checks behind /health, /alive and /ready probe live dependencies. The endpoints stay
        // mapped by Startup.Configure; only the checks they run are removed.
        services.PostConfigure<HealthCheckServiceOptions>(options => options.Registrations.Clear());

        // An Entra challenge downloads the tenant's OpenID Connect metadata. Supply it statically;
        // the handler, its events and the scheme selection stay as Startup registered them.
        var metadata = new OpenIdConnectConfiguration
        {
            Issuer = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000002/v2.0",
            AuthorizationEndpoint = EntraAuthorizeEndpoint,
            TokenEndpoint = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000002/oauth2/v2.0/token",
            EndSessionEndpoint = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000002/oauth2/v2.0/logout",
        };
        services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
        {
            options.Configuration = metadata;
            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
        });

        services.AddSingleton<IStartupFilter, SweepRequestRecorder>();
    }

    private static IEnumerable<string> MethodsOf(RouteEndpoint endpoint)
    {
        var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
        return methods is { Count: > 0 } ? methods : ["GET"];
    }

    // Endpoint instances are not stable across data-source reads, so compare what identifies one.
    private static bool SameEndpoint(Endpoint matched, RouteEndpoint expected) =>
        matched is RouteEndpoint route
        && route.RoutePattern.RawText == expected.RoutePattern.RawText
        && route.DisplayName == expected.DisplayName;

    private static string Describe(RouteEndpoint endpoint) =>
        $"{endpoint.RoutePattern.RawText} ({endpoint.DisplayName})";

    // Builds a concrete path that the route pattern matches: literals as written, parameters
    // filled with a placeholder satisfying their constraints, and catch-alls given a sample segment.
    private static string BuildPath(RoutePattern pattern)
    {
        var builder = new StringBuilder();
        foreach (var segment in pattern.PathSegments)
        {
            builder.Append('/');
            foreach (var part in segment.Parts)
            {
                builder.Append(part switch
                {
                    RoutePatternLiteralPart literal => literal.Content,
                    RoutePatternSeparatorPart separator => separator.Content,
                    RoutePatternParameterPart parameter => PlaceholderFor(parameter),
                    _ => string.Empty,
                });
            }
        }

        return builder.Length == 0 ? "/" : builder.ToString();
    }

    private static string PlaceholderFor(RoutePatternParameterPart parameter)
    {
        var constraints = parameter.ParameterPolicies
            .Select(p => p.Content?.Split('(')[0].ToLowerInvariant())
            .ToList();

        if (constraints.Contains("guid")) return "00000000-0000-0000-0000-000000000001";
        if (constraints.Any(c => c is "int" or "long" or "min" or "max" or "range" or "decimal" or "double" or "float")) return "1";
        if (constraints.Contains("bool")) return "true";
        if (constraints.Contains("datetime")) return "2026-01-01";
        if (constraints.Contains("alpha")) return "sample";
        // Microsoft Identity UI's {scheme?} names an authentication scheme; a made-up one throws.
        if (parameter.Name == "scheme") return OpenIdConnectDefaults.AuthenticationScheme;
        return parameter.IsCatchAll ? "sample/segment" : "sample-" + parameter.Name.ToLower(CultureInfo.InvariantCulture);
    }

    private sealed record AllowlistEntry(string Method, string Pattern)
    {
        public bool Matches(string method, RouteEndpoint endpoint) =>
            (Method == "*" || string.Equals(Method, method, StringComparison.OrdinalIgnoreCase))
            && string.Equals(Pattern, endpoint.RoutePattern.RawText, StringComparison.OrdinalIgnoreCase);

        public override string ToString() => $"{Method} {Pattern}";
    }

    private sealed record SweepOutcome(Endpoint? Matched, string Status, bool Refused, bool SignInRedirect);

    // Ahead of the WebApp's pipeline: gives every sweep request its own client address, so the
    // rate limiter's anonymous per-IP partitions never answer 429 in place of the auth result, and
    // records which endpoint routing matched, so a request that misses its endpoint is reported
    // rather than counted as refused. The match is read from routing's EndpointMatched diagnostic
    // event because the file fallbacks clear the endpoint before they serve index.html.
    private sealed class SweepRequestRecorder : IStartupFilter, IObserver<KeyValuePair<string, object?>>
    {
        private const string EndpointMatchedEvent = "Microsoft.AspNetCore.Routing.EndpointMatched";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.ApplicationServices.GetRequiredService<DiagnosticListener>()
                .Subscribe(this, name => name == EndpointMatchedEvent);

            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Headers.ContainsKey(SweepIdHeader))
                {
                    var address = Interlocked.Increment(ref _clientAddress);
                    context.Connection.RemoteIpAddress = new IPAddress(BitConverter.GetBytes(0x0A000000 + address).Reverse().ToArray());
                }

                await nextMiddleware(context);
            });
            next(app);
        };

        public void OnNext(KeyValuePair<string, object?> value)
        {
            // First match only: an exception-handler re-execution matches again for its error path.
            if (value.Key == EndpointMatchedEvent
                && value.Value is HttpContext context
                && context.Request.Headers.TryGetValue(SweepIdHeader, out var id))
            {
                MatchedEndpoints.TryAdd(id.ToString(), context.GetEndpoint());
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
