#pragma warning disable CA1707, CA2007
using System;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.WebApp.Constants;
using NimBus.WebApp.Hubs;

namespace NimBus.WebApp.Tests;

[TestClass]
public sealed class GridEventsHubAuthorizationTests
{
    // Verify the [Authorize] attribute is applied at the
    // class level with the named AnyRole policy (authenticated + at least one readable role).
    [TestMethod]
    public void GridEventsHub_HasClassLevelAuthorizeAttribute()
    {
        var attr = typeof(GridEventsHub).GetCustomAttribute<AuthorizeAttribute>(inherit: false);
        Assert.IsNotNull(attr, "GridEventsHub must carry a class-level [Authorize] attribute.");
        Assert.AreEqual(GridEventsHubPolicies.AnyRole, attr!.Policy,
            "GridEventsHub must require the named AnyRole policy so signed-in users without a NimBus role are refused.");
        Assert.IsNull(attr.Roles, "Role authorization is evaluated via the policy handler, not static ASP.NET roles.");
    }

    // Anonymous POST to the SignalR negotiate endpoint returns 401.
    // This is the headline contract: an attacker / unauthenticated
    // browser cannot open the hub WebSocket.
    [TestMethod]
    public async Task Anonymous_NegotiatePost_Returns401()
    {
        await using var harness = await HubAuthorizationTestServer.CreateAsync();
        using var client = harness.CreateAnonymousClient();

        var url = AppEndpoints.GridEventHub + "/negotiate?negotiateVersion=1";
        using var content = new StringContent(string.Empty);
        var response = await client.PostAsync(url, content);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode,
            "Anonymous negotiate must return 401 — cookie events convert the 302 redirect.");
    }

    // An authenticated client (LocalDevAuthHandler stand-in) must
    // successfully negotiate and complete the long-polling handshake to the hub.
    [TestMethod]
    public async Task Authenticated_NegotiatePost_ReturnsConnectionToken()
    {
        await using var harness = await HubAuthorizationTestServer.CreateAsync();
        using var client = harness.CreateAuthenticatedClient();

        var url = AppEndpoints.GridEventHub + "/negotiate?negotiateVersion=1";
        using var content = new StringContent(string.Empty);
        var response = await client.PostAsync(url, content);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode,
            "Authenticated client must reach the negotiate endpoint successfully.");
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "connectionToken",
            "Negotiate response must include a connectionToken — proves the hub responded, not the auth middleware.");
    }

    // An authenticated client opens a full HubConnection and
    // receives a broadcast invocation. This exercises the SignalR pipeline
    // beyond the negotiate step.
    [TestMethod]
    public async Task Authenticated_HubConnection_ReceivesEndpointUpdate()
    {
        await using var harness = await HubAuthorizationTestServer.CreateAsync();

        await using var connection = harness.BuildHubConnection(authenticated: true);
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<string>(EventSignalNames.EndpointUpdate, payload => received.TrySetResult(payload));

        await connection.StartAsync();
        Assert.AreEqual(HubConnectionState.Connected, connection.State,
            "Authenticated SignalR connection must reach Connected.");

        // Wait briefly for server-side OnConnectedAsync registration to finish after handshake.
        var connectDeadline = DateTime.UtcNow.AddSeconds(5);
        while (!harness.ConnectionTracker.HasConnectedClients && DateTime.UtcNow < connectDeadline)
            await Task.Delay(25);

        Assert.IsTrue(harness.ConnectionTracker.HasConnectedClients,
            "Connecting to GridEventsHub must register the active connection.");
        Assert.AreEqual(1, harness.ConnectionTracker.ConnectedCount);

        // Broadcast through the real IHubContext using the authorized recipients list — proves
        // end-to-end scoped delivery to the authenticated authorized client.
        var recipients = harness.ConnectionTracker.GetConnectionIdsForEndpoint("endpoint-1");
        Assert.AreEqual(1, recipients.Count);
        await harness.HubContext.Clients.Clients(recipients).SendAsync(EventSignalNames.EndpointUpdate, "endpoint-1");

        var completed = await Task.WhenAny(received.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.AreSame(received.Task, completed,
            "Authenticated hub client must receive the EndpointUpdate broadcast within 5s.");
        Assert.AreEqual("endpoint-1", await received.Task);

        await connection.StopAsync();

        // Wait briefly for server-side OnDisconnectedAsync to finish after StopAsync.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (harness.ConnectionTracker.HasConnectedClients && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.IsFalse(harness.ConnectionTracker.HasConnectedClients,
            "Disconnecting from GridEventsHub must clear the tracked connection.");
        Assert.AreEqual(0, harness.ConnectionTracker.ConnectedCount);
    }

    // The anonymous HubConnection.StartAsync() call must fail with an
    // HTTP 401, NOT a transport-level "negotiate failed: unexpected response"
    // (which is what happens without the cookie events override).
    [TestMethod]
    public async Task Anonymous_HubConnectionStart_FailsWith401()
    {
        await using var harness = await HubAuthorizationTestServer.CreateAsync();
        await using var connection = harness.BuildHubConnection(authenticated: false);

        var ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(
            () => connection.StartAsync(),
            "Anonymous Start() must throw — the connection cannot proceed past the negotiate POST.");

        // SignalR client surfaces the 401 via HttpRequestException.StatusCode
        // (set on .NET 5+). The message includes the status code as a fallback.
        Assert.IsTrue(
            ex.StatusCode == HttpStatusCode.Unauthorized
            || ex.Message.Contains("401", StringComparison.Ordinal),
            $"Expected a 401-flavoured failure; got: {ex.Message}");
    }
}
