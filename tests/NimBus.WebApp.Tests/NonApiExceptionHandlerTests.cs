#pragma warning disable CA1707, CA2007
using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.WebApp.Problems;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Outside Development an unhandled exception on a non-<c>/api</c> path ends as a generic 500
/// that discloses nothing, while <c>/api</c> exceptions remain RFC 7807 problems.
/// </summary>
[TestClass]
public class NonApiExceptionHandlerTests
{
    private const string SecretMessage = "secret connection string Password=hunter2";

    [TestMethod]
    public async Task A_non_api_exception_is_a_generic_500_without_message_or_stack_trace()
    {
        using var host = await StartProductionHostAsync();
        using var client = host.GetTestServer().CreateClient();

        using var response = await client.GetAsync("/some/page");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode, body);
        Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType, body);
        Assert.IsFalse(string.IsNullOrWhiteSpace(body));
        Assert.IsFalse(body.Contains("hunter2", StringComparison.Ordinal), body);
        Assert.IsFalse(body.Contains(nameof(InvalidOperationException), StringComparison.Ordinal), body);
        Assert.IsFalse(body.Contains(" at ", StringComparison.Ordinal), body);
    }

    [TestMethod]
    public async Task An_api_exception_is_still_a_500_problem()
    {
        using var host = await StartProductionHostAsync();
        using var client = host.GetTestServer().CreateClient();

        using var response = await client.GetAsync("/api/anything");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode, body);
        Assert.AreEqual(ApiProblems.ContentType, response.Content.Headers.ContentType?.MediaType, body);
        Assert.IsFalse(body.Contains("hunter2", StringComparison.Ordinal), body);
    }

    private static Task<IHost> StartProductionHostAsync() =>
        new HostBuilder()
            .UseEnvironment(Environments.Production)
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services => services.AddLogging(b => b.SetMinimumLevel(LogLevel.Critical)));
                web.Configure(app =>
                {
                    Startup.UseNonApiExceptionHandler(app);
                    app.UseNimBusApiProblemDetails();
                    app.Run(_ => throw new InvalidOperationException(SecretMessage));
                });
            })
            .StartAsync();
}
