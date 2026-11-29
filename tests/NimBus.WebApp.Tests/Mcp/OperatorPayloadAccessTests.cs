#pragma warning disable CA1707, CA2007
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore.States;
using NimBus.WebApp.Mcp;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.RateLimiting;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// Direct tests for <see cref="OperatorPayloadAccess"/>: the policy switch, PiiReader and, outside
/// local development, the delegated payload scope must all allow raw payloads.
/// </summary>
[TestClass]
public class OperatorPayloadAccessTests
{
    [TestMethod]
    [DataRow(McpAuthenticationMode.LocalDevelopment)]
    [DataRow(McpAuthenticationMode.Entra)]
    public async Task A_null_policy_refuses_payloads_even_for_a_pii_reader(McpAuthenticationMode mode)
    {
        var access = Create(policy: null, pii: true, mode, Delegated(McpOperatorPermissions.PayloadReadScope));

        Assert.IsFalse(access.PolicyAllowsPayloads);
        Assert.IsFalse(await access.CanReadPayloadsAsync());
    }

    [TestMethod]
    [DataRow(McpAuthenticationMode.LocalDevelopment)]
    [DataRow(McpAuthenticationMode.Entra)]
    public async Task A_policy_that_disallows_payloads_refuses_them_even_for_a_pii_reader(McpAuthenticationMode mode)
    {
        var access = Create(Policy(payloads: false), pii: true, mode, Delegated(McpOperatorPermissions.PayloadReadScope));

        Assert.IsFalse(access.PolicyAllowsPayloads);
        Assert.IsFalse(await access.CanReadPayloadsAsync());
    }

    [TestMethod]
    [DataRow(McpAuthenticationMode.LocalDevelopment)]
    [DataRow(McpAuthenticationMode.Entra)]
    public async Task A_caller_without_pii_read_is_refused(McpAuthenticationMode mode)
    {
        var access = Create(Policy(payloads: true), pii: false, mode, Delegated(McpOperatorPermissions.PayloadReadScope));

        Assert.IsTrue(access.PolicyAllowsPayloads);
        Assert.IsFalse(await access.CanReadPayloadsAsync());
    }

    [TestMethod]
    public async Task Local_development_allows_a_pii_reader_without_any_scope()
    {
        var access = Create(Policy(payloads: true), pii: true, McpAuthenticationMode.LocalDevelopment, context: null);

        Assert.IsTrue(await access.CanReadPayloadsAsync());
    }

    [TestMethod]
    public async Task Entra_allows_a_pii_reader_holding_the_payload_scope()
    {
        var access = Create(Policy(payloads: true), pii: true, McpAuthenticationMode.Entra,
            Delegated("nimbus.observe " + McpOperatorPermissions.PayloadReadScope));

        Assert.IsTrue(await access.CanReadPayloadsAsync());
    }

    [TestMethod]
    public async Task Entra_refuses_a_pii_reader_without_the_payload_scope()
    {
        var access = Create(Policy(payloads: true), pii: true, McpAuthenticationMode.Entra, Delegated("nimbus.observe"));

        Assert.IsFalse(await access.CanReadPayloadsAsync());
    }

    [TestMethod]
    public async Task Entra_refuses_when_there_is_no_http_context()
    {
        var access = Create(Policy(payloads: true), pii: true, McpAuthenticationMode.Entra, context: null);

        Assert.IsFalse(await access.CanReadPayloadsAsync());
    }

    [TestMethod]
    public async Task Entra_refuses_a_workload_token()
    {
        // App-only tokens carry roles and no scp claim, so they never hold the delegated scope.
        var workload = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("oid", "workload"), new Claim("roles", McpOperatorPermissions.PayloadReadScope)], "Bearer")),
        };
        var access = Create(Policy(payloads: true), pii: true, McpAuthenticationMode.Entra, workload);

        Assert.IsFalse(await access.CanReadPayloadsAsync());
    }

    private static McpAccessPolicy Policy(bool payloads)
    {
        var settings = new McpAccessSettings();
        settings.Capabilities.Payloads = payloads;
        return McpAccessPolicy.From(settings, new RateLimitOptions());
    }

    private static DefaultHttpContext Delegated(string scopes)
        => new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "alice"), new Claim("scp", scopes)], "Bearer")),
        };

    private static OperatorPayloadAccess Create(McpAccessPolicy? policy, bool pii, McpAuthenticationMode mode, HttpContext? context)
        => new(
            new PiiAuthorization(pii),
            new HttpContextAccessor { HttpContext = context },
            new McpOperatorRuntime(mode, new McpOperatorOptions { Enabled = true }),
            new Policies(policy));

    private sealed class PiiAuthorization(bool pii) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(true);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(pii);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());
        public string? GetCurrentUserName() => "alice";
    }

    private sealed class Policies(McpAccessPolicy? current) : IMcpAccessPolicyProvider
    {
        public McpAccessPolicy? Current => current;
        public Task<McpAccessPolicy?> GetAsync() => Task.FromResult(current);
        public void Accept(McpAccessSettings settings) => throw new NotSupportedException();
    }
}
