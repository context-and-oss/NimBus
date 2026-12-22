#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol;
using NimBus.MessageStore;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Mcp;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.RateLimiting;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// Who may set an endpoint up over MCP: A person's delegated token with
/// <c>nimbus.setup</c>, Owner on the endpoint (or site Owner) by the current access-control
/// lists, and a policy that turned <c>SetupEndpoints</c> on. Never a workload or an agent key.
/// </summary>
[TestClass]
public class EndpointSetupAccessTests
{
    private const string Endpoint = "CrmEndpoint";
    private const string SetupScopes = "nimbus.observe nimbus.setup";

    private static readonly OperatorAction[] SetupActions =
        [OperatorAction.SetEndpointOwnership, OperatorAction.ManageAlertSubscriptions, OperatorAction.ManageAlertRules];

    private static readonly string[] SetupTools =
    [
        "nimbus_set_endpoint_ownership", "nimbus_subscribe_endpoint_alerts", "nimbus_unsubscribe_endpoint_alerts",
        "nimbus_list_endpoint_alert_subscriptions",
        "nimbus_create_endpoint_alert_rule", "nimbus_update_endpoint_alert_rule", "nimbus_delete_endpoint_alert_rule",
    ];

    // ── Policy model, scope and tool visibility ───────────────────────────

    [TestMethod]
    public void Setup_endpoints_is_off_by_default_and_in_a_policy_saved_before_it_existed()
    {
        Assert.IsFalse(new McpAccessSettings().Capabilities.SetupEndpoints);
        var saved = Newtonsoft.Json.JsonConvert.DeserializeObject<McpAccessSettings>(
            """{"Enabled":true,"Capabilities":{"Payloads":true,"Report":true,"Classify":true,"Resubmit":true,"Skip":true,"EditPayloads":true}}""")!;
        Assert.IsFalse(saved.Capabilities.SetupEndpoints);

        var policy = McpAccessPolicy.From(saved, new RateLimitOptions());
        foreach (var action in SetupActions)
            Assert.IsFalse(policy.AllowsAction(action), action.ToString());
    }

    [TestMethod]
    public void The_setup_actions_need_the_setup_scope_and_have_their_own_names()
    {
        foreach (var action in SetupActions)
            Assert.AreEqual(McpOperatorPermissions.SetupScope, OperatorActionAccess.ScopeOf(action));
        Assert.AreEqual("nimbus.setup", McpOperatorPermissions.SetupScope);
        Assert.AreEqual("set_endpoint_ownership", OperatorActionAccess.NameOf(OperatorAction.SetEndpointOwnership));
        Assert.AreEqual("manage_alert_subscriptions", OperatorActionAccess.NameOf(OperatorAction.ManageAlertSubscriptions));
        Assert.AreEqual("manage_alert_rules", OperatorActionAccess.NameOf(OperatorAction.ManageAlertRules));
    }

    [TestMethod]
    public void The_setup_scope_is_advertised_and_no_workload_role_or_key_grant_stands_for_it()
    {
        CollectionAssert.Contains(McpOperatorPermissions.AllScopes.ToList(), McpOperatorPermissions.SetupScope);
        Assert.IsFalse(McpOperatorPermissions.AllRoles.Any(role => role.Contains("setup", StringComparison.OrdinalIgnoreCase)));

        var key = McpAgentKeyGovernanceTests.KeyPrincipal("sre-agent", "abcdefghijkl", "observe", "classify", "annotate", "resubmit", "setup");
        Assert.IsFalse(McpOperatorPermissions.HasDelegatedScope(key, McpOperatorPermissions.SetupScope));
        Assert.IsFalse(McpOperatorPermissions.IsWorkloadWithRole(key, McpOperatorPermissions.SetupScope));
    }

    [TestMethod]
    public void The_setup_tools_are_listed_only_while_the_switch_is_on_for_a_person_whose_client_may_change()
    {
        var off = McpAccessPolicy.From(new McpAccessSettings(), new RateLimitOptions());
        var onSettings = new McpAccessSettings();
        onSettings.Capabilities.SetupEndpoints = true;
        var on = McpAccessPolicy.From(onSettings, new RateLimitOptions());
        var readOnlySettings = onSettings.Clone();
        readOnlySettings.Clients.Mode = McpClientMode.Approved;
        readOnlySettings.Clients.Approved.Add(new McpApprovedClient { ClientId = McpTestHost.AgentClientId, Name = "Agent", MayChange = false });
        var readOnly = McpAccessPolicy.From(readOnlySettings, new RateLimitOptions());

        var person = McpCaller.From(Delegated(SetupScopes), McpAuthenticationMode.Entra);
        var workload = McpCaller.From(Workload(), McpAuthenticationMode.Entra);
        var key = McpCaller.From(McpAgentKeyGovernanceTests.KeyPrincipal("sre-agent", "abcdefghijkl", "observe"), McpAuthenticationMode.Entra);

        foreach (var tool in SetupTools)
        {
            Assert.IsTrue(McpToolAccess.IsAvailable(tool, on, person), tool);
            Assert.IsFalse(McpToolAccess.IsAvailable(tool, off, person), tool);
            Assert.IsFalse(McpToolAccess.IsAvailable(tool, readOnly, person), tool);
            Assert.IsFalse(McpToolAccess.IsAvailable(tool, on, workload), tool);
            Assert.IsFalse(McpToolAccess.IsAvailable(tool, on, key), tool);
        }

        // The list tool shows webhook addresses only Owners see, but it changes nothing.
        Assert.IsFalse(McpToolAccess.ChangeTools.ContainsKey("nimbus_list_endpoint_alert_subscriptions"));
        Assert.AreEqual(OperatorAction.SetEndpointOwnership, McpToolAccess.ChangeTools["nimbus_set_endpoint_ownership"]);
        Assert.AreEqual(OperatorAction.ManageAlertSubscriptions, McpToolAccess.ChangeTools["nimbus_subscribe_endpoint_alerts"]);
        Assert.AreEqual(OperatorAction.ManageAlertSubscriptions, McpToolAccess.ChangeTools["nimbus_unsubscribe_endpoint_alerts"]);
        Assert.AreEqual(OperatorAction.ManageAlertRules, McpToolAccess.ChangeTools["nimbus_create_endpoint_alert_rule"]);
        Assert.AreEqual(OperatorAction.ManageAlertRules, McpToolAccess.ChangeTools["nimbus_update_endpoint_alert_rule"]);
        Assert.AreEqual(OperatorAction.ManageAlertRules, McpToolAccess.ChangeTools["nimbus_delete_endpoint_alert_rule"]);
    }

    // ── Enforcement ───────────────────────────────────────────────────────

    [TestMethod]
    public async Task An_endpoint_owner_may_set_the_endpoint_up()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });

        foreach (var action in SetupActions)
            await RunAsync(host, Delegated(SetupScopes), access => access.RequireSetupAsync(action, Endpoint));
        Assert.IsEmpty(Refusals(host));
    }

    [TestMethod]
    public async Task A_site_owner_may_set_any_endpoint_up()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { SiteOwner = true });

        await RunAsync(host, Delegated(SetupScopes), access => access.RequireSetupAsync(OperatorAction.SetEndpointOwnership, "BillingEndpoint"));
    }

    [TestMethod]
    public async Task A_contributor_is_refused_and_the_refusal_is_audited()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true });

        var error = await RefusedAsync(host, Delegated(SetupScopes), OperatorAction.SetEndpointOwnership);

        StringAssert.StartsWith(error, "[PermissionDenied]", StringComparison.Ordinal);
        StringAssert.Contains(error, "Owner", StringComparison.Ordinal);
        StringAssert.Contains(Refusals(host).Single().Data, "\"reason\":\"role\"", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Owner_is_checked_against_the_current_access_control_lists()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Owners = [Endpoint], OwnersFresh = [] });

        var error = await RefusedAsync(host, Delegated(SetupScopes), OperatorAction.ManageAlertSubscriptions);

        StringAssert.StartsWith(error, "[PermissionDenied]", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task A_workload_token_is_refused_even_as_owner()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { SiteOwner = true, Owners = [Endpoint] });

        var error = await RefusedAsync(host, Workload(), OperatorAction.SetEndpointOwnership);

        StringAssert.StartsWith(error, "[PermissionDenied]", StringComparison.Ordinal);
        StringAssert.Contains(Refusals(host).Single().Data, "\"reason\":\"workload\"", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task An_agent_key_is_refused_even_as_owner()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { SiteOwner = true, Owners = [Endpoint] },
            p => { p.AllowAgentKeys = true; });

        var key = McpAgentKeyGovernanceTests.KeyPrincipal("sre-agent", "abcdefghijkl", "observe", "classify", "annotate", "resubmit");
        var error = await RefusedAsync(host, key, OperatorAction.ManageAlertSubscriptions);

        StringAssert.StartsWith(error, "[PermissionDenied]", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task A_token_without_the_setup_scope_is_refused()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });

        var error = await RefusedAsync(host, Delegated("nimbus.observe nimbus.resubmit nimbus.edit"), OperatorAction.SetEndpointOwnership);

        StringAssert.StartsWith(error, "[PermissionDenied]", StringComparison.Ordinal);
        StringAssert.Contains(error, "nimbus.setup", StringComparison.Ordinal);
        StringAssert.Contains(Refusals(host).Single().Data, "\"reason\":\"scope\"", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Local_development_needs_no_scope_but_still_needs_owner()
    {
        await using var owner = await StartAsync(new McpTestHost.StubAccess { Owners = [Endpoint] }, local: true);
        await RunAsync(owner, new ClaimsPrincipal(new ClaimsIdentity()), access => access.RequireSetupAsync(OperatorAction.SetEndpointOwnership, Endpoint));

        await using var contributor = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, local: true);
        var error = await RefusedAsync(contributor, new ClaimsPrincipal(new ClaimsIdentity()), OperatorAction.SetEndpointOwnership);
        StringAssert.StartsWith(error, "[PermissionDenied]", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task The_switch_off_refuses()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { SiteOwner = true }, p => p.Capabilities.SetupEndpoints = false);

        var error = await RefusedAsync(host, Delegated(SetupScopes), OperatorAction.SetEndpointOwnership);

        StringAssert.Contains(error, "[PermissionDenied]", StringComparison.Ordinal);
        StringAssert.Contains(error, "turned off by an administrator", StringComparison.Ordinal);
        StringAssert.Contains(Refusals(host).Single().Data, "\"reason\":\"tool\"", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task A_hidden_endpoint_is_not_found()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { SiteOwner = true }, p =>
        {
            p.Endpoints.Visibility = McpEndpointVisibility.AllExcept;
            p.Endpoints.Hidden = [Endpoint];
        });

        var error = await RefusedAsync(host, Delegated(SetupScopes), OperatorAction.SetEndpointOwnership);

        StringAssert.StartsWith(error, "[EndpointNotFound]", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task An_endpoint_outside_change_only_on_is_refused()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { SiteOwner = true }, p =>
        {
            p.Endpoints.Changes = McpChangeScope.Listed;
            p.Endpoints.ChangeOn = ["ErpEndpoint"];
        });

        var error = await RefusedAsync(host, Delegated(SetupScopes), OperatorAction.SetEndpointOwnership);

        StringAssert.StartsWith(error, "[PermissionDenied]", StringComparison.Ordinal);
        StringAssert.Contains(Refusals(host).Single().Data, "\"reason\":\"endpoint\"", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task A_read_only_approved_client_is_refused()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { SiteOwner = true }, p =>
        {
            p.Clients.Mode = McpClientMode.Approved;
            p.Clients.Approved = [new McpApprovedClient { ClientId = McpTestHost.AgentClientId, Name = "Agent", MayChange = false }];
        });

        var error = await RefusedAsync(host, Delegated(SetupScopes), OperatorAction.ManageAlertSubscriptions);

        StringAssert.StartsWith(error, "[PermissionDenied]", StringComparison.Ordinal);
    }

    // ── Capabilities ──────────────────────────────────────────────────────

    [TestMethod]
    public async Task Permitted_actions_name_setup_only_while_the_caller_may_set_an_endpoint_up()
    {
        static async Task<IReadOnlyList<string>> PermittedAsync(McpTestHost host, ClaimsPrincipal user)
        {
            IReadOnlyList<string> permitted = [];
            await RunAsync(host, user, async access => permitted = await access.PermittedActionsAsync(classificationAvailable: false));
            return permitted;
        }

        string[] setup = ["set_endpoint_ownership", "manage_alert_subscriptions"];

        await using (var owner = await StartAsync(new McpTestHost.StubAccess { Owners = [Endpoint] }))
        {
            CollectionAssert.IsSubsetOf(setup, (await PermittedAsync(owner, Delegated(SetupScopes))).ToList());
            Assert.IsFalse((await PermittedAsync(owner, Delegated("nimbus.observe nimbus.resubmit"))).Intersect(setup).Any(), "No setup scope.");
            Assert.IsFalse((await PermittedAsync(owner, Workload())).Intersect(setup).Any(), "A workload.");
        }

        await using (var siteOwner = await StartAsync(new McpTestHost.StubAccess { SiteOwner = true }))
            CollectionAssert.IsSubsetOf(setup, (await PermittedAsync(siteOwner, Delegated(SetupScopes))).ToList());

        await using (var contributor = await StartAsync(new McpTestHost.StubAccess { Contributor = true }))
        {
            var permitted = await PermittedAsync(contributor, Delegated(SetupScopes + " nimbus.resubmit"));
            Assert.IsFalse(permitted.Intersect(setup).Any(), "Contributor only.");
            CollectionAssert.Contains(permitted.ToList(), "resubmit");
        }

        await using (var off = await StartAsync(new McpTestHost.StubAccess { Owners = [Endpoint] }, p => p.Capabilities.SetupEndpoints = false))
            Assert.IsFalse((await PermittedAsync(off, Delegated(SetupScopes))).Intersect(setup).Any(), "Switch off.");

        // The only endpoint the caller owns is one agents may not change.
        await using (var elsewhere = await StartAsync(new McpTestHost.StubAccess { Owners = [Endpoint] }, p =>
        {
            p.Endpoints.Changes = McpChangeScope.Listed;
            p.Endpoints.ChangeOn = ["ErpEndpoint"];
        }))
        {
            Assert.IsFalse((await PermittedAsync(elsewhere, Delegated(SetupScopes))).Intersect(setup).Any(), "Owned endpoint not allowed.");
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static ClaimsPrincipal Delegated(string scopes) => new(new ClaimsIdentity(
    [
        new Claim("oid", "33333333-3333-3333-3333-333333333333"),
        new Claim("tid", McpTestHost.TenantId),
        new Claim("azp", McpTestHost.AgentClientId),
        new Claim("scp", scopes),
    ], "Bearer"));

    private static ClaimsPrincipal Workload() => new(new ClaimsIdentity(
    [
        new Claim("oid", "55555555-5555-5555-5555-555555555555"),
        new Claim("tid", McpTestHost.TenantId),
        new Claim("azp", McpTestHost.AgentClientId),
        new Claim("roles", McpOperatorPermissions.ObserveRole),
        new Claim("roles", McpOperatorPermissions.ResubmitRole),
    ], "Bearer"));

    private static async Task<McpTestHost> StartAsync(McpTestHost.StubAccess access, Action<McpAccessSettings>? policy = null, bool local = false)
    {
        var store = new InMemoryMessageStore();
        var settings = new McpAccessSettings { Revision = Guid.NewGuid().ToString() };
        settings.Capabilities.SetupEndpoints = true;
        policy?.Invoke(settings);
        Assert.IsTrue(await store.TrySetMcpAccessSettings(settings, null));

        void Configure(IServiceCollection services)
        {
            services.AddSingleton(access);
            McpTestHost.UseStore(services, store, new NimBus.Alerts.AlertWebhookOptions());
        }

        return local ? await McpTestHost.StartLocalDevelopmentAsync(Configure) : await McpTestHost.StartEntraAsync(Configure);
    }

    private static async Task RunAsync(McpTestHost host, ClaimsPrincipal user, Func<OperatorActionAccess, Task> act)
    {
        await using var scope = host.Get<IServiceScopeFactory>().CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext { User = user, RequestServices = services };
        Assert.IsNotNull(await services.GetRequiredService<IMcpAccessPolicyProvider>().GetAsync());
        await act(services.GetRequiredService<OperatorActionAccess>());
    }

    private static async Task<string> RefusedAsync(McpTestHost host, ClaimsPrincipal user, OperatorAction action)
    {
        string? message = null;
        await RunAsync(host, user, async access =>
        {
            try
            {
                await access.RequireSetupAsync(action, Endpoint);
            }
            catch (McpException ex)
            {
                message = ex.Message;
            }
        });

        Assert.IsNotNull(message, "The call was not refused.");
        return message;
    }

    private static List<McpTestHost.AuditRow> Refusals(McpTestHost host)
        => host.Get<McpTestHost.RecordingAuditLog>().Rows.Where(r => r.Type == MessageAuditType.McpAccessRefused && r.Denied).ToList();
}
