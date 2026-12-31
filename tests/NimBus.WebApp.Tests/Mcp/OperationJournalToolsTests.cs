#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Services.Operations;
using Event = NimBus.WebApp.ManagementApi.Event;
using EventDetails = NimBus.WebApp.ManagementApi.EventDetails;
using IEndpointApiController = NimBus.WebApp.ManagementApi.IEndpointApiController;
using IEventApiController = NimBus.WebApp.ManagementApi.IEventApiController;
using SearchResponse = NimBus.WebApp.ManagementApi.SearchResponse;
using SessionStatus = NimBus.WebApp.ManagementApi.SessionStatus;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// The operation journal over the real MCP pipeline: resubmit and skip are journaled operations, a
/// retry with the same idempotency key runs nothing again, <c>nimbus_get_operation</c> reads the
/// outcome from the Resolver's history, and workloads with the <c>Nimbus.Workload.Resubmit</c> role
/// resubmit unattended within a budget and a per-message cap.
/// </summary>
[TestClass]
public class OperationJournalToolsTests
{
    private const string Endpoint = "CrmEndpoint";
    private const string EventId = "evt-journal-1";
    private const string Session = "sess-1";
    private const string Attempt = "err-1";
    private const string WorkloadRoles = "Nimbus.Workload.Observe Nimbus.Workload.Resubmit";

    [TestMethod]
    public async Task A_resubmit_is_an_operation_whose_outcome_comes_from_the_resolver_history()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true });
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();

        var executed = await CallAsync(client, "nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), Guid.NewGuid()));
        var operationId = executed.GetProperty("operationId").GetString()!;

        // Published under the operation id, so the response can be correlated.
        CollectionAssert.AreEqual(new[] { operationId }, host.Get<McpTestHost.RecordingManagerClient>().CommandIds.ToArray());
        Assert.AreEqual("Dispatched", executed.GetProperty("operationStatus").GetString());
        Assert.AreEqual("Dispatched", (await GetOperationAsync(client, operationId)).GetProperty("status").GetString());

        // The endpoint answers the command: the Resolver stores a response parented to it.
        await StoreResponseAsync(host, operationId, MessageType.ResolutionResponse);

        var after = await GetOperationAsync(client, operationId);
        Assert.AreEqual("Succeeded", after.GetProperty("status").GetString());
        Assert.AreEqual("ResolutionResponse", after.GetProperty("observedResponse").GetString());
        Assert.IsTrue(after.GetProperty("terminal").GetBoolean());
    }

    [TestMethod]
    public async Task An_error_response_marks_the_operation_failed()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true });
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();
        var executed = await CallAsync(client, "nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), Guid.NewGuid()));
        var operationId = executed.GetProperty("operationId").GetString()!;

        await StoreResponseAsync(host, operationId, MessageType.ErrorResponse);

        Assert.AreEqual("Failed", (await GetOperationAsync(client, operationId)).GetProperty("status").GetString());
    }

    [TestMethod]
    public async Task Repeating_the_idempotency_key_returns_the_operation_and_sends_nothing_again()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true });
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();
        var key = Guid.NewGuid();
        var token = await PrepareAsync(client, "resubmit");

        var first = await CallAsync(client, "nimbus_resubmit_message", Execute(token, key));
        // The message has moved on and the token's state is gone; the journal still recognizes the retry.
        var retry = await CallAsync(client, "nimbus_resubmit_message", Execute("not-a-token", key));

        Assert.AreEqual(first.GetProperty("operationId").GetString(), retry.GetProperty("operationId").GetString());
        Assert.IsTrue(retry.GetProperty("replayed").GetBoolean());
        Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
    }

    [TestMethod]
    public async Task A_key_used_for_a_resubmit_cannot_be_reused_for_a_skip()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true });
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();
        var key = Guid.NewGuid();
        await CallAsync(client, "nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), key));

        var reused = await client.CallToolAsync("nimbus_skip_message", Execute("any", key));

        AssertError(reused, "InvalidArgument");
        Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
    }

    [TestMethod]
    public async Task A_failed_send_is_outcome_unknown_and_a_retry_never_publishes_again()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true });
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();
        var key = Guid.NewGuid();
        var manager = host.Get<McpTestHost.RecordingManagerClient>();
        manager.FailNextSend = new TimeoutException("broker did not answer");

        var failed = await client.CallToolAsync("nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), key));
        AssertError(failed, "OutcomeUnknown");

        var retry = await CallAsync(client, "nimbus_resubmit_message", Execute("not-a-token", key));
        Assert.AreEqual("OutcomeUnknown", retry.GetProperty("operationStatus").GetString());
        Assert.AreEqual(0, manager.Sent.Count);
        var operation = await GetOperationAsync(client, retry.GetProperty("operationId").GetString()!);
        Assert.IsFalse(operation.GetProperty("safeToResubmitAutomatically").GetBoolean());
    }

    [TestMethod]
    public async Task A_command_the_coordinator_refuses_is_journaled_as_refused()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true, ContributorFresh = false });
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();
        var key = Guid.NewGuid();

        // The fresh role check fails inside the coordinator, after the operation was created.
        var refused = await client.CallToolAsync("nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), key));
        AssertError(refused, "PermissionDenied");

        var refusedOperations = await host.Get<InMemoryMessageStore>().CountOperatorOperations(new OperatorOperationQuery
        {
            EventId = EventId,
            ExcludedStatuses = Enum.GetValues<OperatorOperationStatus>().Where(s => s != OperatorOperationStatus.Refused).ToList(),
        });
        Assert.AreEqual(1, refusedOperations);
    }

    [TestMethod]
    public async Task Another_tenants_operation_cannot_be_read()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true);
        var store = host.Get<InMemoryMessageStore>();
        await store.TryCreateOperatorOperation(Operation("other-tenant-op".PadRight(32, '0'), o => o.TenantId = "another-tenant"));
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: "nimbus.observe"));

        var result = await client.CallToolAsync("nimbus_get_operation", new Dictionary<string, object?> { ["operationId"] = "other-tenant-op".PadRight(32, '0') });

        AssertError(result, "InvalidArgument");
    }

    [TestMethod]
    [DataRow(WorkloadRoles, true, true, DisplayName = "workload role, switch on")]
    [DataRow(WorkloadRoles, false, false, DisplayName = "workload role, switch off")]
    [DataRow("Nimbus.Workload.Observe", true, false, DisplayName = "workload without the role")]
    public async Task A_workload_resubmits_only_with_the_role_and_the_switch(string roles, bool workloadSwitch, bool allowed)
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true,
            policy: p => p.AllowWorkloadResubmit = workloadSwitch);
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: roles));

        var prepared = await client.CallToolAsync("nimbus_prepare_action", PrepareArguments(await VersionAsync(client), "resubmit"));

        if (!allowed)
        {
            AssertError(prepared, "PermissionDenied");
            Assert.AreEqual(0, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
            return;
        }

        var token = JsonSerializer.SerializeToElement(prepared.StructuredContent).GetProperty("actionToken").GetString();
        var executed = await CallAsync(client, "nimbus_resubmit_message", Execute(token, Guid.NewGuid()));
        var operation = await host.Get<InMemoryMessageStore>().GetOperatorOperation(executed.GetProperty("operationId").GetString()!);
        Assert.IsTrue(operation!.IsWorkload);
        Assert.AreEqual(McpTestHost.AgentClientId, operation.ClientId);
        Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
    }

    [TestMethod]
    public async Task A_workload_can_never_skip()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true,
            policy: p => p.AllowWorkloadResubmit = true);
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: WorkloadRoles + " Nimbus.Skip"));

        var prepared = await client.CallToolAsync("nimbus_prepare_action", PrepareArguments(await VersionAsync(client), "skip"));

        AssertError(prepared, "PermissionDenied");
    }

    [TestMethod]
    public async Task A_workload_over_its_budget_is_refused_and_nothing_is_sent()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true,
            policy: p => { p.AllowWorkloadResubmit = true; p.WorkloadResubmitsPerDay = 1; });
        await SeedFailureAsync(host);
        // One earlier unattended resubmit by the same client today, on another message.
        await host.Get<InMemoryMessageStore>().TryCreateOperatorOperation(Operation("earlier-op".PadRight(32, '0'), o => o.EventId = "evt-other"));
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: WorkloadRoles));

        var result = await client.CallToolAsync("nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), Guid.NewGuid()));

        AssertError(result, "ActionNotAllowed");
        StringAssert.Contains(ErrorText(result), "budget", StringComparison.Ordinal);
        Assert.AreEqual(0, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
    }

    [TestMethod]
    [DataRow(OperatorOperationStatus.Failed, false, DisplayName = "two failed agent resubmits: refused")]
    [DataRow(OperatorOperationStatus.Succeeded, true, DisplayName = "earlier ones succeeded: allowed")]
    public async Task The_per_message_cap_counts_unsuccessful_agent_resubmits_across_agents(OperatorOperationStatus earlier, bool allowed)
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true,
            policy: p => { p.AllowWorkloadResubmit = true; p.WorkloadResubmitsPerMessage = 2; });
        await SeedFailureAsync(host);
        var store = host.Get<InMemoryMessageStore>();
        // By other agents, on this message, outside the budget window so only the cap applies.
        foreach (var n in new[] { "1", "2" })
        {
            await store.TryCreateOperatorOperation(Operation($"cap-op-{n}".PadRight(32, '0'), o =>
            {
                o.ClientId = "another-agent-" + n;
                o.Status = earlier;
                o.CreatedAtUtc = DateTime.UtcNow.AddDays(-2);
            }));
        }

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: WorkloadRoles));
        var result = await client.CallToolAsync("nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), Guid.NewGuid()));

        if (allowed)
        {
            Assert.IsFalse(result.IsError == true, ErrorText(result));
        }
        else
        {
            AssertError(result, "ActionNotAllowed");
            StringAssert.Contains(ErrorText(result), "Hand it to a person", StringComparison.Ordinal);
            Assert.AreEqual(0, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
        }
    }

    [TestMethod]
    public async Task Capabilities_report_the_budget_to_a_workload_and_nothing_to_a_person()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true,
            policy: p => { p.AllowWorkloadResubmit = true; p.WorkloadResubmitsPerDay = 7; p.WorkloadResubmitsPerMessage = 3; });
        await host.Get<InMemoryMessageStore>().TryCreateOperatorOperation(Operation("used-op".PadRight(32, '0')));

        await using var workload = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: WorkloadRoles));
        var unattended = (await CallAsync(workload, "nimbus_get_capabilities", new())).GetProperty("unattended");
        Assert.AreEqual(7, unattended.GetProperty("resubmitsPerWindow").GetInt32());
        Assert.AreEqual(1, unattended.GetProperty("resubmitsUsed").GetInt32());
        Assert.AreEqual(3, unattended.GetProperty("unsuccessfulResubmitsPerMessage").GetInt32());

        await using var person = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: "nimbus.observe nimbus.resubmit"));
        var capabilities = await CallAsync(person, "nimbus_get_capabilities", new());
        Assert.IsFalse(capabilities.TryGetProperty("unattended", out var none) && none.ValueKind != JsonValueKind.Null);
        Assert.IsFalse(capabilities.GetProperty("caller").GetProperty("isWorkload").GetBoolean());
    }

    [TestMethod]
    public void Turning_on_unattended_resubmits_is_a_widening_change()
    {
        var on = NimBus.WebApp.Mcp.Access.McpAccessRules.Changes(new McpAccessSettings(), new McpAccessSettings { AllowWorkloadResubmit = true });
        var raised = NimBus.WebApp.Mcp.Access.McpAccessRules.Changes(new McpAccessSettings(), new McpAccessSettings { WorkloadResubmitsPerDay = 50 });
        var lowered = NimBus.WebApp.Mcp.Access.McpAccessRules.Changes(new McpAccessSettings(), new McpAccessSettings { WorkloadResubmitsPerMessage = 1 });

        Assert.IsTrue(on.Single().Widens);
        Assert.IsTrue(raised.Single().Widens);
        Assert.IsFalse(lowered.Single().Widens);
        Assert.IsFalse(new McpAccessSettings().AllowWorkloadResubmit);
    }

    private static OperatorOperation Operation(string id, Action<OperatorOperation>? configure = null)
    {
        var now = DateTime.UtcNow;
        var operation = new OperatorOperation
        {
            OperationId = id,
            TenantId = McpTestHost.TenantId,
            Caller = "agent-" + id,
            ClientId = McpTestHost.AgentClientId,
            IsWorkload = true,
            IdempotencyKey = Guid.NewGuid().ToString(),
            Action = OperatorOperationAction.Resubmit,
            EndpointId = Endpoint,
            EventId = EventId,
            Status = OperatorOperationStatus.Dispatched,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            ExpiresAtUtc = now.AddDays(30),
        };
        configure?.Invoke(operation);
        return operation;
    }

    // ---- MCP agent keys resubmit as workloads, budgeted per agent ----------------------

    [TestMethod]
    [DataRow(true, true, true, DisplayName = "grant and switch")]
    [DataRow(true, false, false, DisplayName = "grant, switch off")]
    [DataRow(false, true, false, DisplayName = "switch, no grant")]
    public async Task An_mcp_key_resubmits_only_with_its_grant_and_the_owner_switch(bool grant, bool ownerSwitch, bool allowed)
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true,
            policy: p => { p.AllowAgentKeys = true; p.AllowWorkloadResubmit = ownerSwitch; }, agentKeys: true);
        await SeedFailureAsync(host);
        var key = await McpAgentKeyAuthenticationTests.IssueAsync(host, "sre-agent", new AgentApiKeyMcpGrant { Resubmit = grant });
        await using var client = await host.CreateClientAsync(key);

        var prepared = await client.CallToolAsync("nimbus_prepare_action", PrepareArguments(await VersionAsync(client), "resubmit"));

        if (!allowed)
        {
            AssertError(prepared, "PermissionDenied");
            Assert.AreEqual(0, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
            return;
        }

        var token = JsonSerializer.SerializeToElement(prepared.StructuredContent).GetProperty("actionToken").GetString();
        var executed = await CallAsync(client, "nimbus_resubmit_message", Execute(token, Guid.NewGuid()));
        var operation = await host.Get<InMemoryMessageStore>().GetOperatorOperation(executed.GetProperty("operationId").GetString()!);
        Assert.IsTrue(operation!.IsWorkload);
        Assert.AreEqual("agent:sre-agent", operation.ClientId);
        Assert.AreEqual("agent:sre-agent", operation.Caller);
        Assert.AreEqual(string.Empty, operation.TenantId);

        // The command's audit row names the key.
        var row = host.Get<McpTestHost.RecordingAuditLog>().Rows.Single(r => r.Type == NimBus.MessageStore.MessageAuditType.Resubmit);
        StringAssert.Contains(row.Data, $"\"agentKeyId\":\"{McpAgentKeyGovernanceTests.KeyIdOf(key)}\"", StringComparison.Ordinal);
        StringAssert.Contains(row.Data, "\"clientId\":\"agent:sre-agent\"", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task An_mcp_key_can_never_skip()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true,
            policy: p => { p.AllowAgentKeys = true; p.AllowWorkloadResubmit = true; }, agentKeys: true);
        await SeedFailureAsync(host);
        var key = await McpAgentKeyAuthenticationTests.IssueAsync(host, "sre-agent", new AgentApiKeyMcpGrant { Classify = true, Annotate = true, Resubmit = true });
        await using var client = await host.CreateClientAsync(key);

        AssertError(await client.CallToolAsync("nimbus_prepare_action", PrepareArguments(await VersionAsync(client), "skip")), "PermissionDenied");
    }

    [TestMethod]
    public async Task Keys_of_one_agent_share_its_budget_and_another_agent_has_its_own()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true,
            policy: p => { p.AllowAgentKeys = true; p.AllowWorkloadResubmit = true; p.WorkloadResubmitsPerDay = 1; }, agentKeys: true);
        await SeedFailureAsync(host);
        // One unattended resubmit today by the sre-agent's earlier key, on another message.
        await host.Get<InMemoryMessageStore>().TryCreateOperatorOperation(Operation("earlier-op".PadRight(32, '0'), o =>
        {
            o.EventId = "evt-other";
            o.TenantId = string.Empty;
            o.Caller = "agent:sre-agent";
            o.ClientId = "agent:sre-agent";
        }));
        var rotated = await McpAgentKeyAuthenticationTests.IssueAsync(host, "sre-agent", new AgentApiKeyMcpGrant { Resubmit = true });
        var other = await McpAgentKeyAuthenticationTests.IssueAsync(host, "triage-agent", new AgentApiKeyMcpGrant { Resubmit = true });

        await using (var client = await host.CreateClientAsync(rotated))
        {
            var refused = await client.CallToolAsync("nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), Guid.NewGuid()));
            AssertError(refused, "ActionNotAllowed");
            StringAssert.Contains(ErrorText(refused), "budget", StringComparison.Ordinal);
        }

        await using (var client = await host.CreateClientAsync(other))
            await CallAsync(client, "nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), Guid.NewGuid()));

        Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
    }

    [TestMethod]
    public async Task A_token_prepared_under_one_key_is_accepted_under_a_sibling_key()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true,
            policy: p => { p.AllowAgentKeys = true; p.AllowWorkloadResubmit = true; }, agentKeys: true);
        await SeedFailureAsync(host);
        var first = await McpAgentKeyAuthenticationTests.IssueAsync(host, "sre-agent", new AgentApiKeyMcpGrant { Resubmit = true });
        var sibling = await McpAgentKeyAuthenticationTests.IssueAsync(host, "sre-agent", new AgentApiKeyMcpGrant { Resubmit = true });

        string? token;
        await using (var client = await host.CreateClientAsync(first))
            token = await PrepareAsync(client, "resubmit");
        await using (var client = await host.CreateClientAsync(sibling))
            await CallAsync(client, "nimbus_resubmit_message", Execute(token, Guid.NewGuid()));

        Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
    }

    [TestMethod]
    public async Task Capabilities_name_the_key_and_when_it_expires()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true,
            policy: p => p.AllowAgentKeys = true, agentKeys: true);
        var expires = DateTime.UtcNow.Date.AddDays(20);
        var key = await McpAgentKeyAuthenticationTests.IssueAsync(host, "sre-agent", customize: k => k.ExpiresAtUtc = expires);
        await using var client = await host.CreateClientAsync(key);

        var caller = (await CallAsync(client, "nimbus_get_capabilities", new())).GetProperty("caller");

        Assert.IsTrue(caller.GetProperty("isWorkload").GetBoolean());
        Assert.AreEqual("sre-agent", caller.GetProperty("agentId").GetString());
        Assert.AreEqual(McpAgentKeyGovernanceTests.KeyIdOf(key), caller.GetProperty("agentKeyId").GetString());
        Assert.AreEqual(expires, caller.GetProperty("credentialExpiresAtUtc").GetDateTime().ToUniversalTime());
    }

    [TestMethod]
    public async Task Replay_requires_read_access_and_matches_unknown_key_without_reconciling_or_sending()
    {
        var auth = new SwitchableAuth();
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true },
            configureServices: services => services.AddSingleton<NimBus.WebApp.Services.IEndpointAuthorizationService>(auth));
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();

        // 1. Resubmit once, then revoke Contributor while keeping Reader: expired retry still works.
        var key1 = Guid.NewGuid();
        var first = await CallAsync(client, "nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), key1));
        var opId1 = first.GetProperty("operationId").GetString()!;
        await StoreResponseAsync(host, opId1, MessageType.ResolutionResponse);
        auth.ContributorFresh = false;
        auth.ContributorCached = false;

        var readerRetry = await CallAsync(client, "nimbus_resubmit_message", Execute("not-a-token", key1));
        Assert.IsTrue(readerRetry.GetProperty("replayed").GetBoolean());
        Assert.AreEqual("Succeeded", readerRetry.GetProperty("operationStatus").GetString());
        Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);

        // 2. Resubmit a second operation, then revoke Reader (fresh): retry matches an unknown key
        //    and does not reconcile the stored operation or send again.
        auth.ContributorFresh = true;
        auth.ContributorCached = true;
        await SeedFailureAsync(host);
        var key2 = Guid.NewGuid();
        var second = await CallAsync(client, "nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), key2));
        var opId2 = second.GetProperty("operationId").GetString()!;
        await StoreResponseAsync(host, opId2, MessageType.ResolutionResponse);
        var auditsBefore = host.Get<McpTestHost.RecordingAuditLog>().Rows.Count;

        auth.ReaderFresh = false;
        var unknownResult = await client.CallToolAsync("nimbus_resubmit_message", Execute("not-a-token", Guid.NewGuid()));
        var revokedResult = await client.CallToolAsync("nimbus_resubmit_message", Execute("not-a-token", key2));

        AssertError(unknownResult, "StaleMessage");
        AssertError(revokedResult, "StaleMessage");
        Assert.AreEqual(ErrorText(unknownResult), ErrorText(revokedResult));
        Assert.AreEqual(OperatorOperationStatus.Dispatched, (await host.Get<InMemoryMessageStore>().GetOperatorOperation(opId2))!.Status);
        Assert.AreEqual(2, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
        Assert.AreEqual(auditsBefore, host.Get<McpTestHost.RecordingAuditLog>().Rows.Count);

        // 3. Hide the endpoint while Reader is restored: retry still matches an unknown key and does not reconcile.
        auth.ReaderFresh = true;
        var store = host.Get<InMemoryMessageStore>();
        var currentPolicy = await store.GetMcpAccessSettings();
        var hiddenPolicy = currentPolicy.Clone();
        hiddenPolicy.Revision = Guid.NewGuid().ToString();
        hiddenPolicy.Endpoints.Visibility = McpEndpointVisibility.AllExcept;
        hiddenPolicy.Endpoints.Hidden = [Endpoint];
        Assert.IsTrue(await store.TrySetMcpAccessSettings(hiddenPolicy, currentPolicy.Revision));
        host.Get<NimBus.WebApp.Mcp.Access.IMcpAccessPolicyProvider>().Accept(hiddenPolicy);

        var hiddenResult = await client.CallToolAsync("nimbus_resubmit_message", Execute("not-a-token", key2));
        AssertError(hiddenResult, "StaleMessage");
        Assert.AreEqual(ErrorText(unknownResult), ErrorText(hiddenResult));
        Assert.AreEqual(OperatorOperationStatus.Dispatched, (await store.GetOperatorOperation(opId2))!.Status);
        Assert.AreEqual(2, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
    }

    [TestMethod]
    public async Task Replay_rejects_conflicting_reason_client_message_or_version_before_reconciling()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true);
        await SeedFailureAsync(host);
        var store = host.Get<InMemoryMessageStore>();
        // Seed a second failed event on the same endpoint for valid-token conflict checks.
        await store.StoreMessage(new MessageEntity
        {
            EventId = "evt-journal-2",
            MessageId = "err-2",
            EndpointId = Endpoint,
            SessionId = "sess-2",
            MessageType = MessageType.ErrorResponse,
            EnqueuedTimeUtc = DateTime.UtcNow,
            EventTypeId = "CustomerChanged",
            From = Endpoint,
            To = "Resolver",
            OriginatingMessageId = "req-2",
            MessageContent = new MessageContent { EventContent = new EventContent { EventJson = "{\"v\":2}", EventTypeId = "CustomerChanged" } },
        });
        await OperatorCommandTestRows.SeedFailedRowAsync(store, Endpoint, "evt-journal-2", "sess-2", "err-2");

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: "nimbus.observe nimbus.resubmit"));
        await using var otherClient = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: "nimbus.observe nimbus.resubmit", azp: "55555555-5555-5555-5555-555555555555"));

        var key = Guid.NewGuid();
        var first = await CallAsync(client, "nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), key));
        var opId = first.GetProperty("operationId").GetString()!;
        await StoreResponseAsync(host, opId, MessageType.ResolutionResponse);

        // Conflicting reason -> InvalidArgument, no reconciliation.
        var badReason = await client.CallToolAsync("nimbus_resubmit_message", new Dictionary<string, object?>
        {
            ["actionToken"] = "not-a-token", ["idempotencyKey"] = key.ToString(), ["reason"] = "Different reason",
        });
        AssertError(badReason, "InvalidArgument");
        Assert.AreEqual(OperatorOperationStatus.Dispatched, (await store.GetOperatorOperation(opId))!.Status);

        // Conflicting OAuth client -> InvalidArgument, no reconciliation.
        var badClient = await otherClient.CallToolAsync("nimbus_resubmit_message", Execute("not-a-token", key));
        AssertError(badClient, "InvalidArgument");
        Assert.AreEqual(OperatorOperationStatus.Dispatched, (await store.GetOperatorOperation(opId))!.Status);

        // Valid token for another event -> InvalidArgument, no reconciliation.
        var otherVersion = (await CallAsync(client, "nimbus_get_message", new() { ["endpointId"] = Endpoint, ["eventId"] = "evt-journal-2" }))
            .GetProperty("messageVersion").GetString();
        var otherToken = (await CallAsync(client, "nimbus_prepare_action", new()
        {
            ["action"] = "resubmit", ["endpointId"] = Endpoint, ["eventId"] = "evt-journal-2", ["messageVersion"] = otherVersion,
        })).GetProperty("actionToken").GetString();
        var badEvent = await client.CallToolAsync("nimbus_resubmit_message", Execute(otherToken, key));
        AssertError(badEvent, "InvalidArgument");
        Assert.AreEqual(OperatorOperationStatus.Dispatched, (await store.GetOperatorOperation(opId))!.Status);

        // Valid token for a newer version of the same event -> InvalidArgument, no reconciliation.
        await store.StoreMessage(new MessageEntity
        {
            EventId = EventId,
            MessageId = "err-newer",
            EndpointId = Endpoint,
            SessionId = Session,
            MessageType = MessageType.ErrorResponse,
            EnqueuedTimeUtc = DateTime.UtcNow,
            EventTypeId = "CustomerChanged",
            From = Endpoint,
            To = "Resolver",
            OriginatingMessageId = "req-1",
            MessageContent = new MessageContent { EventContent = new EventContent { EventJson = "{\"v\":1}", EventTypeId = "CustomerChanged" } },
        });
        await OperatorCommandTestRows.SeedFailedRowAsync(store, Endpoint, EventId, Session, "err-newer");
        var newerToken = await PrepareAsync(client, "resubmit");
        var badVersion = await client.CallToolAsync("nimbus_resubmit_message", Execute(newerToken, key));
        AssertError(badVersion, "InvalidArgument");
        Assert.AreEqual(OperatorOperationStatus.Dispatched, (await store.GetOperatorOperation(opId))!.Status);

        // Exact retry with expired/invalid token still succeeds and reconciles.
        var exactRetry = await CallAsync(client, "nimbus_resubmit_message", Execute("not-a-token", key));
        Assert.IsTrue(exactRetry.GetProperty("replayed").GetBoolean());
        Assert.AreEqual("Succeeded", exactRetry.GetProperty("operationStatus").GetString());
        Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
    }

    [TestMethod]
    public async Task Creation_race_and_batch_replay_enforce_read_access_and_argument_agreement()
    {
        // 1. Creation race: GetOperatorOperation misses once, TryCreateOperatorOperation returns an existing
        //    unreadable operation -> refused without reconciling or sending.
        var auth = new SwitchableAuth();
        RaceOperationStore? raceStore = null;
        await using (var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true },
            configureServices: services =>
            {
                services.AddSingleton<NimBus.WebApp.Services.IEndpointAuthorizationService>(auth);
                services.AddSingleton<IOperatorOperationStore>(sp => raceStore = new RaceOperationStore(sp.GetRequiredService<InMemoryMessageStore>()));
            }))
        {
            await SeedFailureAsync(host);
            var store = host.Get<InMemoryMessageStore>();
            await using var client = await host.CreateClientAsync();

            var key = Guid.NewGuid();
            var token = await PrepareAsync(client, "resubmit");
            var first = await CallAsync(client, "nimbus_resubmit_message", Execute(token, key));
            var opId = first.GetProperty("operationId").GetString()!;
            await StoreResponseAsync(host, opId, MessageType.ResolutionResponse);

            // Prepare a fresh token on another failure, then simulate a race where the stored op is on an unreadable endpoint.
            await SeedFailureAsync(host);
            var secondToken = await PrepareAsync(client, "resubmit");
            var existing = (await store.GetOperatorOperation(opId))!;
            existing.EndpointId = "BillingEndpoint";
            await store.TryUpdateOperatorOperation(existing, existing.Version);
            raceStore!.HideGetForOperationId = opId;

            var raced = await client.CallToolAsync("nimbus_resubmit_message", Execute(secondToken, key));
            Assert.AreEqual(1, raceStore.CreateRaceHits, "Single-operation race must reach !created.Created.");
            AssertError(raced, "StaleMessage");
            Assert.AreEqual(OperatorOperationStatus.Dispatched, (await store.GetOperatorOperation(opId))!.Status);
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
        }

        // 1b. Creation race where the valid token expires between ReadGrant and !created.Created,
        //     and the winning operation is for a different message -> refused against the already-read grant.
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        RaceOperationStore? expiryRaceStore = null;
        await using (var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true },
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IOperatorOperationStore>(sp => expiryRaceStore = new RaceOperationStore(sp.GetRequiredService<InMemoryMessageStore>()));
            }))
        {
            await SeedFailureAsync(host);
            var store = host.Get<InMemoryMessageStore>();
            await using var client = await host.CreateClientAsync();

            var key = Guid.NewGuid();
            var token = await PrepareAsync(client, "resubmit");
            var first = await CallAsync(client, "nimbus_resubmit_message", Execute(token, key));
            var opId = first.GetProperty("operationId").GetString()!;

            // Stored operation belongs to another message on the same readable endpoint.
            var existing = (await store.GetOperatorOperation(opId))!;
            existing.EventId = "evt-other-message";
            await store.TryUpdateOperatorOperation(existing, existing.Version);

            // Prepare a valid token for EventId; when CreateAsync races, advance time past token expiry.
            await SeedFailureAsync(host);
            var secondToken = await PrepareAsync(client, "resubmit");
            expiryRaceStore!.HideGetForOperationId = opId;
            expiryRaceStore.OnCreateRace = () => clock.Advance(NimBus.WebApp.Mcp.Operations.OperatorActionTokens.Lifetime + TimeSpan.FromSeconds(1));

            var raced = await client.CallToolAsync("nimbus_resubmit_message", Execute(secondToken, key));
            Assert.AreEqual(1, expiryRaceStore.CreateRaceHits, "Expiry creation race must reach !created.Created.");
            AssertError(raced, "InvalidArgument");
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
        }

        // 2. Batch replay rejects conflicting reason/version and conceals unreadable stored member operations.
        var batchAuth = new SwitchableAuth();
        await using (var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true },
            configureServices: services => services.AddSingleton<NimBus.WebApp.Services.IEndpointAuthorizationService>(batchAuth)))
        {
            await SeedFailureAsync(host);
            var store = host.Get<InMemoryMessageStore>();
            await store.SetEventReport(Endpoint, EventId, true, "agent", "BUG-99");
            await using var client = await host.CreateClientAsync();

            var prepared = await CallAsync(client, "nimbus_prepare_action", new() { ["action"] = "resubmit", ["endpointId"] = Endpoint, ["ticketId"] = "BUG-99" });
            var batchToken = prepared.GetProperty("actionToken").GetString();
            var key = Guid.NewGuid();
            var first = await CallAsync(client, "nimbus_resubmit_message", Execute(batchToken, key));
            var memberOpId = first.GetProperty("items")[0].GetProperty("operationId").GetString()!;
            await StoreResponseAsync(host, memberOpId, MessageType.ResolutionResponse);

            // Different reason on batch replay returns a per-member InvalidArgument item without reconciling.
            var badBatchReason = await CallAsync(client, "nimbus_resubmit_message", new()
            {
                ["actionToken"] = batchToken, ["idempotencyKey"] = key.ToString(), ["reason"] = "Other reason",
            });
            var badItem = badBatchReason.GetProperty("items")[0];
            Assert.AreEqual("InvalidArgument", badItem.GetProperty("status").GetString());
            Assert.AreEqual("idempotencyKey was already used with different arguments; use a new GUID.", badItem.GetProperty("detail").GetString());
            Assert.AreEqual(OperatorOperationStatus.Dispatched, (await store.GetOperatorOperation(memberOpId))!.Status);

            // Revoke fresh Reader: batch replay does not reconcile or leak stored status.
            batchAuth.ReaderFresh = false;
            var revokedBatch = await CallAsync(client, "nimbus_resubmit_message", Execute(batchToken, key));
            Assert.AreEqual("StaleMessage", revokedBatch.GetProperty("items")[0].GetProperty("status").GetString());
            Assert.AreEqual(OperatorOperationStatus.Dispatched, (await store.GetOperatorOperation(memberOpId))!.Status);
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
        }
    }

    [TestMethod]
    public async Task Batch_replay_reports_both_a_new_sent_member_and_a_conflicting_member_without_throwing()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true);
        var store = host.Get<InMemoryMessageStore>();
        foreach (var id in new[] { "evt-batch-1", "evt-batch-2" })
        {
            await store.StoreMessage(new MessageEntity
            {
                EventId = id,
                MessageId = "err-" + id,
                EndpointId = Endpoint,
                SessionId = "sess-" + id,
                MessageType = MessageType.ErrorResponse,
                EnqueuedTimeUtc = DateTime.UtcNow,
                EventTypeId = "CustomerChanged",
                From = Endpoint,
                To = "Resolver",
                OriginatingMessageId = "req-" + id,
                MessageContent = new MessageContent { EventContent = new EventContent { EventJson = "{\"v\":1}", EventTypeId = "CustomerChanged" } },
            });
            await OperatorCommandTestRows.SeedFailedRowAsync(store, Endpoint, id, "sess-" + id, "err-" + id);
            await store.SetEventReport(Endpoint, id, true, "agent", "BUG-100");
        }

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: "nimbus.observe nimbus.resubmit"));
        var prepared = await CallAsync(client, "nimbus_prepare_action", new() { ["action"] = "resubmit", ["endpointId"] = Endpoint, ["ticketId"] = "BUG-100" });
        var batchToken = prepared.GetProperty("actionToken").GetString();
        var key = Guid.NewGuid().ToString();

        // Reports sort newest first: seed the conflicting operation on the second prepared member so
        // member 1 is genuinely sent before member 2 hits the conflict.
        var reports = await store.FindEventReports(Endpoint, "BUG-100", 10);
        Assert.AreEqual(2, reports.Count);
        var firstId = reports[0].EventId;
        var secondId = reports[1].EventId;
        var callerOid = "33333333-3333-3333-3333-333333333333";
        var opId1 = OperatorOperationJournal.OperationIdFor(McpTestHost.TenantId, callerOid, key + "|" + firstId);
        var opId2 = OperatorOperationJournal.OperationIdFor(McpTestHost.TenantId, callerOid, key + "|" + secondId);
        await store.TryCreateOperatorOperation(new OperatorOperation
        {
            OperationId = opId2,
            TenantId = McpTestHost.TenantId,
            Caller = callerOid,
            ClientId = McpTestHost.AgentClientId,
            IdempotencyKey = key,
            Action = OperatorOperationAction.Resubmit,
            EndpointId = Endpoint,
            EventId = secondId,
            SessionId = "sess-" + secondId,
            SourceMessageId = "err-" + secondId,
            MessageVersion = "v-old",
            Reason = "Earlier reason",
            Status = OperatorOperationStatus.Dispatched,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddDays(30),
        });
        await store.StoreMessage(new MessageEntity
        {
            EventId = secondId,
            MessageId = "resp-batch-2",
            ParentMessageId = opId2,
            EndpointId = Endpoint,
            SessionId = "sess-" + secondId,
            MessageType = MessageType.ResolutionResponse,
            EnqueuedTimeUtc = DateTime.UtcNow.AddSeconds(1),
            From = Endpoint,
            To = "Resolver",
        });

        var result = await CallAsync(client, "nimbus_resubmit_message", new()
        {
            ["actionToken"] = batchToken, ["idempotencyKey"] = key, ["reason"] = "Fix deployed",
        });

        var orderedItems = result.GetProperty("items").EnumerateArray().ToList();
        Assert.AreEqual(2, orderedItems.Count);
        Assert.AreEqual(firstId, orderedItems[0].GetProperty("eventId").GetString());
        Assert.AreEqual("Dispatched", orderedItems[0].GetProperty("status").GetString());
        Assert.AreEqual(opId1, orderedItems[0].GetProperty("operationId").GetString(), "Earlier sent member's operationId must survive in the report.");
        Assert.AreEqual(secondId, orderedItems[1].GetProperty("eventId").GetString());
        Assert.AreEqual("InvalidArgument", orderedItems[1].GetProperty("status").GetString());
        Assert.AreEqual("idempotencyKey was already used with different arguments; use a new GUID.", orderedItems[1].GetProperty("detail").GetString());
        CollectionAssert.AreEqual(new[] { opId1 }, host.Get<McpTestHost.RecordingManagerClient>().CommandIds.ToArray());
        Assert.AreEqual(OperatorOperationStatus.Dispatched, (await store.GetOperatorOperation(opId2))!.Status);
    }

    [TestMethod]
    public async Task Honest_exact_retries_succeed_for_trimmed_long_reasons_missing_client_id_legacy_rows_and_endpoint_casing()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true });
        await SeedFailureAsync(host);
        var store = host.Get<InMemoryMessageStore>();
        await using var client = await host.CreateClientAsync();

        // 1. Long reason (1000 chars) + outer spaces on retry, caller without ClientId (local dev).
        var longReason = new string('r', 1000);
        var key1 = Guid.NewGuid();
        var token1 = await PrepareAsync(client, "resubmit");
        var first = await CallAsync(client, "nimbus_resubmit_message", new()
        {
            ["actionToken"] = token1, ["idempotencyKey"] = key1.ToString(), ["reason"] = "  " + longReason + "  ",
        });
        var retryLong = await CallAsync(client, "nimbus_resubmit_message", new()
        {
            ["actionToken"] = "not-a-token", ["idempotencyKey"] = key1.ToString(), ["reason"] = longReason,
        });
        Assert.IsTrue(retryLong.GetProperty("replayed").GetBoolean());
        Assert.AreEqual(first.GetProperty("operationId").GetString(), retryLong.GetProperty("operationId").GetString());

        // 2. Operation stored by 6.0.0 (empty ClientId vs null, legacy/different EndpointId casing).
        await SeedFailureAsync(host);
        var key2 = Guid.NewGuid();
        var token2 = await PrepareAsync(client, "resubmit");
        var second = await CallAsync(client, "nimbus_resubmit_message", Execute(token2, key2));
        var opId2 = second.GetProperty("operationId").GetString()!;
        var stored = (await store.GetOperatorOperation(opId2))!;
        stored.EndpointId = Endpoint.ToLowerInvariant();
        stored.ClientId = string.Empty;
        stored.ArgumentsHash = OperatorOperationJournal.ArgumentsHashFor(
            OperatorOperationAction.Resubmit, stored.EndpointId, stored.EventId, stored.MessageVersion, stored.Reason);
        Assert.IsTrue(await store.TryUpdateOperatorOperation(stored, stored.Version));

        // Retry with both the valid token (catalog casing "CrmEndpoint") and an expired token succeeds.
        var retryValidToken = await CallAsync(client, "nimbus_resubmit_message", Execute(token2, key2));
        var retryExpired = await CallAsync(client, "nimbus_resubmit_message", Execute("not-a-token", key2));
        Assert.IsTrue(retryValidToken.GetProperty("replayed").GetBoolean());
        Assert.IsTrue(retryExpired.GetProperty("replayed").GetBoolean());
        Assert.AreEqual(2, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
    }

    [TestMethod]
    public async Task Batch_version_only_conflict_and_concurrent_creation_are_reported_per_member()
    {
        // 1. Version-only conflict: same reason/endpoint/event/client, different messageVersion.
        await using (var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true))
        {
            var store = host.Get<InMemoryMessageStore>();
            await SeedTicketBatchAsync(store, "BUG-204", "evt-v1", "evt-v2");
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: "nimbus.observe nimbus.resubmit"));
            var prepared = await CallAsync(client, "nimbus_prepare_action", new() { ["action"] = "resubmit", ["endpointId"] = Endpoint, ["ticketId"] = "BUG-204" });
            var key = Guid.NewGuid().ToString();

            var callerOid = "33333333-3333-3333-3333-333333333333";
            var opId2 = OperatorOperationJournal.OperationIdFor(McpTestHost.TenantId, callerOid, key + "|evt-v2");
            await store.TryCreateOperatorOperation(new OperatorOperation
            {
                OperationId = opId2,
                TenantId = McpTestHost.TenantId,
                Caller = callerOid,
                ClientId = McpTestHost.AgentClientId,
                IdempotencyKey = key,
                Action = OperatorOperationAction.Resubmit,
                EndpointId = Endpoint,
                EventId = "evt-v2",
                SessionId = "sess-evt-v2",
                SourceMessageId = "err-evt-v2",
                MessageVersion = "v-older",
                Reason = "Fix deployed",
                Status = OperatorOperationStatus.Dispatched,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddDays(30),
            });

            var result = await CallAsync(client, "nimbus_resubmit_message", new()
            {
                ["actionToken"] = prepared.GetProperty("actionToken").GetString(),
                ["idempotencyKey"] = key,
                ["reason"] = "Fix deployed",
            });
            var items = result.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("eventId").GetString()!);
            Assert.AreEqual("Dispatched", items["evt-v1"].GetProperty("status").GetString());
            Assert.AreEqual("InvalidArgument", items["evt-v2"].GetProperty("status").GetString());
            Assert.AreEqual("idempotencyKey was already used with different arguments; use a new GUID.", items["evt-v2"].GetProperty("detail").GetString());
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
        }

        // 2. Concurrent batch creation (!created.Created): readable replays without re-sending; unreadable reports StaleMessage.
        RaceOperationStore? raceStore = null;
        var auth = new SwitchableAuth();
        await using (var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true },
            configureServices: services =>
            {
                services.AddSingleton<NimBus.WebApp.Services.IEndpointAuthorizationService>(auth);
                services.AddSingleton<IOperatorOperationStore>(sp => raceStore = new RaceOperationStore(sp.GetRequiredService<InMemoryMessageStore>()));
            }))
        {
            var store = host.Get<InMemoryMessageStore>();
            await SeedTicketBatchAsync(store, "BUG-205", "evt-r1");
            await using var client = await host.CreateClientAsync();
            var prepared = await CallAsync(client, "nimbus_prepare_action", new() { ["action"] = "resubmit", ["endpointId"] = Endpoint, ["ticketId"] = "BUG-205" });
            var token = prepared.GetProperty("actionToken").GetString();
            var key = Guid.NewGuid().ToString();

            var first = await CallAsync(client, "nimbus_resubmit_message", new() { ["actionToken"] = token, ["idempotencyKey"] = key, ["reason"] = "Fix deployed" });
            var opId = first.GetProperty("items")[0].GetProperty("operationId").GetString()!;

            // Re-seed failed row at the same version so FindCurrentAsync matches and hits CreateAsync -> !created.Created.
            await OperatorCommandTestRows.SeedFailedRowAsync(store, Endpoint, "evt-r1", "sess-evt-r1", "err-evt-r1");
            var preparedAgain = await CallAsync(client, "nimbus_prepare_action", new() { ["action"] = "resubmit", ["endpointId"] = Endpoint, ["ticketId"] = "BUG-205" });
            var tokenAgain = preparedAgain.GetProperty("actionToken").GetString();
            var existing = (await store.GetOperatorOperation(opId))!;
            var currentRow = (await store.GetEvent(Endpoint, "evt-r1"))!;
            existing.MessageVersion = OperatorMessageVersion.From(currentRow).Encode();
            await store.TryUpdateOperatorOperation(existing, existing.Version);

            raceStore!.HideGetForOperationId = opId;
            var racedReadable = await CallAsync(client, "nimbus_resubmit_message", new() { ["actionToken"] = tokenAgain, ["idempotencyKey"] = key, ["reason"] = "Fix deployed" });
            Assert.AreEqual(1, raceStore.CreateRaceHits, "Readable batch race must reach !created.Created inside ExecuteBatchAsync.");
            Assert.AreEqual("Already run with this idempotencyKey.", racedReadable.GetProperty("items")[0].GetProperty("detail").GetString());
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);

            auth.ReaderFresh = false;
            raceStore.HideGetForOperationId = opId;
            var racedUnreadable = await CallAsync(client, "nimbus_resubmit_message", new() { ["actionToken"] = tokenAgain, ["idempotencyKey"] = key, ["reason"] = "Fix deployed" });
            Assert.AreEqual(2, raceStore.CreateRaceHits, "Unreadable batch race must reach !created.Created inside ExecuteBatchAsync.");
            Assert.AreEqual("StaleMessage", racedUnreadable.GetProperty("items")[0].GetProperty("status").GetString());
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
        }
    }

    [TestMethod]
    public async Task Exact_retries_for_skip_edited_resubmit_workload_and_mcp_key_replay_with_one_send_and_one_audit()
    {
        // 1. Skip (delegated)
        await using (var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }))
        {
            await SeedFailureAsync(host);
            await using var client = await host.CreateClientAsync();
            var key = Guid.NewGuid();
            var first = await CallAsync(client, "nimbus_skip_message", Execute(await PrepareAsync(client, "skip"), key));
            var retry = await CallAsync(client, "nimbus_skip_message", Execute("not-a-token", key));
            Assert.IsTrue(retry.GetProperty("replayed").GetBoolean());
            Assert.AreEqual(first.GetProperty("operationId").GetString(), retry.GetProperty("operationId").GetString());
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingAuditLog>().Rows.Count(r => r.Type == MessageAuditType.Skip));
        }

        // 2. Edited resubmission (delegated)
        await using (var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true, PiiReader = true },
            policy: p => p.Capabilities.EditPayloads = true))
        {
            await SeedFailureAsync(host);
            await using var client = await host.CreateClientAsync();
            const string edited = "{\"v\":2}";
            var prepArgs = PrepareArguments(await VersionAsync(client), "resubmit_with_changes");
            prepArgs["eventContent"] = edited;
            var token = (await CallAsync(client, "nimbus_prepare_action", prepArgs)).GetProperty("actionToken").GetString();
            var key = Guid.NewGuid();
            var args = Execute(token, key);
            args["eventContent"] = edited;
            var first = await CallAsync(client, "nimbus_resubmit_with_changes", args);
            var retryArgs = Execute("not-a-token", key);
            retryArgs["eventContent"] = edited;
            var retry = await CallAsync(client, "nimbus_resubmit_with_changes", retryArgs);
            Assert.IsTrue(retry.GetProperty("replayed").GetBoolean());
            Assert.AreEqual(first.GetProperty("operationId").GetString(), retry.GetProperty("operationId").GetString());
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingAuditLog>().Rows.Count(r => r.Type == MessageAuditType.ResubmitWithChanges));
        }

        // 3. Workload (Entra app role)
        await using (var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true,
            policy: p => p.AllowWorkloadResubmit = true))
        {
            await SeedFailureAsync(host);
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: WorkloadRoles, name: null));
            var key = Guid.NewGuid();
            var first = await CallAsync(client, "nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), key));
            var retry = await CallAsync(client, "nimbus_resubmit_message", Execute("not-a-token", key));
            Assert.IsTrue(retry.GetProperty("replayed").GetBoolean());
            Assert.AreEqual(first.GetProperty("operationId").GetString(), retry.GetProperty("operationId").GetString());
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingAuditLog>().Rows.Count(r => r.Type == MessageAuditType.Resubmit));
        }

        // 4. MCP agent key
        await using (var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, entra: true,
            policy: p => { p.AllowAgentKeys = true; p.AllowWorkloadResubmit = true; }, agentKeys: true))
        {
            await SeedFailureAsync(host);
            var apiKey = await McpAgentKeyAuthenticationTests.IssueAsync(host, "sre-agent", new AgentApiKeyMcpGrant { Resubmit = true });
            await using var client = await host.CreateClientAsync(apiKey);
            var key = Guid.NewGuid();
            var first = await CallAsync(client, "nimbus_resubmit_message", Execute(await PrepareAsync(client, "resubmit"), key));
            var retry = await CallAsync(client, "nimbus_resubmit_message", Execute("not-a-token", key));
            Assert.IsTrue(retry.GetProperty("replayed").GetBoolean());
            Assert.AreEqual(first.GetProperty("operationId").GetString(), retry.GetProperty("operationId").GetString());
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
            Assert.AreEqual(1, host.Get<McpTestHost.RecordingAuditLog>().Rows.Count(r => r.Type == MessageAuditType.Resubmit));
        }
    }

    private static async Task SeedTicketBatchAsync(InMemoryMessageStore store, string ticketId, params string[] eventIds)
    {
        foreach (var id in eventIds)
        {
            await store.StoreMessage(new MessageEntity
            {
                EventId = id,
                MessageId = "err-" + id,
                EndpointId = Endpoint,
                SessionId = "sess-" + id,
                MessageType = MessageType.ErrorResponse,
                EnqueuedTimeUtc = DateTime.UtcNow,
                EventTypeId = "CustomerChanged",
                From = Endpoint,
                To = "Resolver",
                OriginatingMessageId = "req-" + id,
                MessageContent = new MessageContent { EventContent = new EventContent { EventJson = "{\"v\":1}", EventTypeId = "CustomerChanged" } },
            });
            await OperatorCommandTestRows.SeedFailedRowAsync(store, Endpoint, id, "sess-" + id, "err-" + id);
            await store.SetEventReport(Endpoint, id, true, "agent", ticketId);
        }
    }

    private sealed class SwitchableAuth : NimBus.WebApp.Services.IEndpointAuthorizationService
    {
        public bool ReaderCached { get; set; } = true;
        public bool ReaderFresh { get; set; } = true;
        public bool ContributorCached { get; set; } = true;
        public bool ContributorFresh { get; set; } = true;

        public Task<bool> HasRoleAsync(NimBus.WebApp.Services.AccessRole required, string? endpointId = null)
            => Task.FromResult(Allowed(required, endpointId, ReaderCached, ContributorCached));

        public Task<bool> HasRoleFreshAsync(NimBus.WebApp.Services.AccessRole required, string endpointId)
            => Task.FromResult(Allowed(required, endpointId, ReaderFresh, ContributorFresh));

        private static bool Allowed(NimBus.WebApp.Services.AccessRole required, string? endpointId, bool reader, bool contributor)
        {
            if (endpointId is not null && !string.Equals(endpointId, Endpoint, StringComparison.OrdinalIgnoreCase))
                return false;
            return required switch
            {
                NimBus.WebApp.Services.AccessRole.Reader => reader,
                NimBus.WebApp.Services.AccessRole.Contributor => contributor,
                _ => false,
            };
        }

        public Task<bool> CanReadPiiAsync() => Task.FromResult(true);

        public Task<NimBus.WebApp.Services.CurrentUserAccess> GetCurrentUserAccessAsync()
            => Task.FromResult(new NimBus.WebApp.Services.CurrentUserAccess
            {
                EndpointRoles = new Dictionary<string, NimBus.WebApp.Services.AccessRole>(StringComparer.OrdinalIgnoreCase)
                {
                    [Endpoint] = ContributorCached ? NimBus.WebApp.Services.AccessRole.Contributor : NimBus.WebApp.Services.AccessRole.Reader,
                },
            });

        public string? GetCurrentUserName() => "Agent Operator";
    }

    private sealed class RaceOperationStore(IOperatorOperationStore inner) : IOperatorOperationStore
    {
        public string? HideGetForOperationId { get; set; }
        public Action? OnCreateRace { get; set; }
        public int CreateRaceHits { get; private set; }

        public Task<OperatorOperation?> GetOperatorOperation(string operationId)
        {
            if (string.Equals(operationId, HideGetForOperationId, StringComparison.Ordinal))
            {
                HideGetForOperationId = null;
                return Task.FromResult<OperatorOperation?>(null);
            }
            return inner.GetOperatorOperation(operationId);
        }

        public async Task<OperatorOperationCreateResult> TryCreateOperatorOperation(OperatorOperation operation)
        {
            var result = await inner.TryCreateOperatorOperation(operation);
            if (!result.Created)
            {
                CreateRaceHits++;
                OnCreateRace?.Invoke();
            }
            return result;
        }

        public Task<bool> TryUpdateOperatorOperation(OperatorOperation operation, string expectedVersion) => inner.TryUpdateOperatorOperation(operation, expectedVersion);
        public Task<int> CountOperatorOperations(OperatorOperationQuery query) => inner.CountOperatorOperations(query);
        public Task<IReadOnlyList<OperatorOperation>> ListDueOperatorOperations(IReadOnlyCollection<OperatorOperationStatus> statuses, DateTime updatedBeforeUtc, int maxItems) => inner.ListDueOperatorOperations(statuses, updatedBeforeUtc, maxItems);
        public Task<int> PurgeExpiredOperatorOperations(DateTime expiresBeforeUtc, int maxItems) => inner.PurgeExpiredOperatorOperations(expiresBeforeUtc, maxItems);
    }

    private static Task<McpTestHost> StartAsync(McpTestHost.StubAccess access, bool entra = false, Action<McpAccessSettings>? policy = null, bool agentKeys = false, Action<IServiceCollection>? configureServices = null)
    {
        var store = new InMemoryMessageStore();
        if (policy is not null)
        {
            var settings = new McpAccessSettings { Revision = Guid.NewGuid().ToString() };
            policy(settings);
            Assert.IsTrue(store.TrySetMcpAccessSettings(settings, null).GetAwaiter().GetResult());
        }

        var events = InterfaceFake<IEventApiController>.Create();
        events.On(nameof(IEventApiController.PostApiEventEndpointIdGetByFilterAsync),
            args => SearchAsync(store, (string)args[1]!, ((NimBus.WebApp.ManagementApi.SearchRequest)args[0]!).EventFilter?.EventId));
        events.On(nameof(IEventApiController.GetEventDetailsIdAsync),
            _ => Task.FromResult<ActionResult<EventDetails>>(new OkObjectResult(new EventDetails())));
        var endpoints = InterfaceFake<IEndpointApiController>.Create();
        endpoints.On(nameof(IEndpointApiController.GetEndpointSessionIdAsync), _ => Task.FromResult<ActionResult<SessionStatus>>(
            new OkObjectResult(new SessionStatus { SessionId = Session, PendingEvents = [], DeferredEvents = [] })));

        void Configure(IServiceCollection services)
        {
            services.AddSingleton(access);
            services.AddSingleton(store);
            services.AddSingleton<IMessageTrackingStore>(store);
            services.AddSingleton<IEndpointMetadataStore>(store);
            services.AddSingleton<IOperatorOperationStore>(store);
            services.AddSingleton(events.Instance);
            services.AddSingleton(endpoints.Instance);
            configureServices?.Invoke(services);
        }

        if (agentKeys)
            return McpTestHost.StartEntraAsync(new Dictionary<string, string?> { ["NimBus:Mcp:AgentKeys:Enabled"] = "true" }, Configure);
        return entra ? McpTestHost.StartEntraAsync(Configure) : McpTestHost.StartLocalDevelopmentAsync(Configure);
    }

    private static async Task<ActionResult<SearchResponse>> SearchAsync(InMemoryMessageStore store, string endpointId, string? eventId)
    {
        var row = await store.GetEvent(endpointId, string.IsNullOrEmpty(eventId) ? EventId : eventId);
        var events = row is null
            ? new List<Event>()
            : [new Event { EventId = row.EventId, ResolutionStatus = row.ResolutionStatus.ToString(), LastMessageId = row.LastMessageId, SessionId = row.SessionId }];
        return new OkObjectResult(new SearchResponse { Events = events });
    }

    private static async Task SeedFailureAsync(McpTestHost host)
    {
        var store = host.Get<InMemoryMessageStore>();
        await store.StoreMessage(new MessageEntity
        {
            EventId = EventId,
            MessageId = Attempt,
            EndpointId = Endpoint,
            SessionId = Session,
            MessageType = MessageType.ErrorResponse,
            EnqueuedTimeUtc = DateTime.UtcNow,
            EventTypeId = "CustomerChanged",
            From = Endpoint,
            To = "Resolver",
            OriginatingMessageId = "req-1",
            MessageContent = new MessageContent { EventContent = new EventContent { EventJson = "{\"v\":1}", EventTypeId = "CustomerChanged" } },
        });
        await OperatorCommandTestRows.SeedFailedRowAsync(store, Endpoint, EventId, Session, Attempt);
    }

    // As the Resolver stores the endpoint's answer: parented to the command's message id.
    private static Task StoreResponseAsync(McpTestHost host, string operationId, MessageType type)
        => host.Get<InMemoryMessageStore>().StoreMessage(new MessageEntity
        {
            EventId = EventId,
            MessageId = "response-" + type,
            ParentMessageId = operationId,
            EndpointId = Endpoint,
            SessionId = Session,
            MessageType = type,
            EnqueuedTimeUtc = DateTime.UtcNow.AddSeconds(1),
            From = Endpoint,
            To = "Resolver",
        });

    private static async Task<string?> VersionAsync(McpClient client)
        => (await CallAsync(client, "nimbus_get_message", new() { ["endpointId"] = Endpoint, ["eventId"] = EventId }))
            .GetProperty("messageVersion").GetString();

    private static Dictionary<string, object?> PrepareArguments(string? version, string action) => new()
    {
        ["action"] = action, ["endpointId"] = Endpoint, ["eventId"] = EventId, ["messageVersion"] = version,
    };

    private static async Task<string?> PrepareAsync(McpClient client, string action)
        => (await CallAsync(client, "nimbus_prepare_action", PrepareArguments(await VersionAsync(client), action)))
            .GetProperty("actionToken").GetString();

    private static Task<JsonElement> GetOperationAsync(McpClient client, string operationId)
        => CallAsync(client, "nimbus_get_operation", new() { ["operationId"] = operationId });

    private static Dictionary<string, object?> Execute(string? token, Guid key) => new()
    {
        ["actionToken"] = token, ["idempotencyKey"] = key.ToString(), ["reason"] = "Downstream is back",
    };

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        Assert.IsFalse(result.IsError == true, ErrorText(result));
        Assert.IsNotNull(result.StructuredContent, "The tool must return structured content.");
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    private static void AssertError(CallToolResult result, string code)
    {
        Assert.IsTrue(result.IsError == true, "Expected an error result.");
        StringAssert.Contains(ErrorText(result), $"[{code}]", StringComparison.Ordinal);
    }

    private static string ErrorText(CallToolResult result)
        => string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
