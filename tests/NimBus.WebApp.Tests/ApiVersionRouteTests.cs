#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Extensions.Identity.Controllers;
using NimBus.Extensions.IntegrationIntelligence.Controllers;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.RateLimiting;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Every API controller, generated or hand-written, in the WebApp or in an extension, declares
/// its routes under <c>/api/v1/…</c> and is served nowhere else. What a caller of a removed
/// unversioned route gets is in <see cref="AuthorizationSweepTests"/>, on the real pipeline.
/// </summary>
[TestClass]
public class ApiVersionRouteTests
{
    private static IHost _host = null!;
    private static List<RouteEndpoint> _endpoints = null!;

    [ClassInitialize]
    public static async Task ClassInit(TestContext _)
    {
        _host = await BuildHostAsync();
        _endpoints = _host.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(IsProductionEndpoint)
            .ToList();
    }

    [ClassCleanup]
    public static async Task ClassCleanup()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [TestMethod]
    public void Every_api_route_is_served_only_under_v1()
    {
        var api = _endpoints.Select(Route).Where(r => r.StartsWith("api/", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.IsTrue(api.Count > 100, "The API endpoints were not discovered.");

        var unversioned = api.Where(r => !r.StartsWith("api/v1/", StringComparison.Ordinal)).Distinct().ToList();
        Assert.AreEqual(0, unversioned.Count, "Declare these under api/v1: " + string.Join(", ", unversioned));
    }

    [TestMethod]
    public void Hand_written_api_controllers_are_served_under_v1()
    {
        foreach (var route in new[]
                 {
                     "api/v1/auth/me",
                     "api/v1/auth/logout",
                     "api/v1/admin/failure-intelligence",
                     "api/v1/integration-intelligence/status",
                     "api/v1/integration-intelligence/failures/{eventId}/{messageId}/classification",
                     "api/v1/integration-intelligence/failures/{eventId}/{messageId}/classification/history",
                 })
        {
            Assert.IsTrue(_endpoints.Any(e => Route(e) == route), $"{route} is missing.");
        }
    }

    [TestMethod]
    public void The_v1_routes_carry_their_rate_limiting_policy()
    {
        foreach (var (route, policy) in new[]
                 {
                     ("api/v1/agent/receive", RateLimitPolicyNames.AgentReceive),
                     ("api/v1/messages/search", RateLimitPolicyNames.Search),
                     ("api/v1/admin/endpoint/{endpointId}/purge", RateLimitPolicyNames.Admin),
                     ("api/v1/admin/failure-intelligence", RateLimitPolicyNames.Admin),
                 })
        {
            Assert.AreEqual(policy, Policy(route), route);
        }
    }

    [TestMethod]
    public void Non_api_routes_are_left_alone()
    {
        Assert.IsTrue(_endpoints.Any(e => Route(e) == "account/login"));
        Assert.IsFalse(_endpoints.Any(e => Route(e).Contains("v1/account", StringComparison.OrdinalIgnoreCase)));
    }

    private static string Route(RouteEndpoint endpoint) => endpoint.RoutePattern.RawText?.TrimStart('/') ?? string.Empty;

    private static string? Policy(string route)
    {
        var policies = _endpoints.Where(e => Route(e) == route)
            .Select(e => e.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName)
            .Where(p => p is not null)
            .Distinct()
            .ToList();
        return policies.SingleOrDefault();
    }

    // Controllers of this test assembly are an application part of the test host, not of the WebApp.
    private static bool IsProductionEndpoint(RouteEndpoint endpoint) =>
        endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo.Assembly != typeof(ApiVersionRouteTests).Assembly;

    // The real registrations with both extensions switched on: a disabled extension removes its
    // controllers, and an empty configuration would leave nothing of it to check.
    private static Task<IHost> BuildHostAsync()
    {
        var settings = new Dictionary<string, string?>
        {
            ["NimBus:StorageProvider"] = "sqlserver",
            ["SqlConnection"] = "Server=localhost;Database=unused;Integrated Security=true;TrustServerCertificate=true",
            ["ServiceBusNamespace"] = "unit-test",
            ["NimBusIdentity:ConnectionString"] = "Server=localhost;Database=unused;Integrated Security=true",
            ["NimBus:IntegrationIntelligence:Enabled"] = "true",
        };

        return new HostBuilder()
            .UseEnvironment("Production")
            .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(settings))
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Critical))
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices((context, services) =>
                {
                    new Startup(context.Configuration, context.HostingEnvironment).ConfigureServices(services);
                    // The background workers would reach Service Bus and SQL Server.
                    services.RemoveAll<IHostedService>();
                    services.AddControllers()
                        .AddApplicationPart(typeof(ApplicationApiController).Assembly)
                        .AddApplicationPart(typeof(AccountController).Assembly)
                        .AddApplicationPart(typeof(IntegrationIntelligenceReadController).Assembly);
                });
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapControllers());
                });
            })
            .StartAsync();
    }
}
