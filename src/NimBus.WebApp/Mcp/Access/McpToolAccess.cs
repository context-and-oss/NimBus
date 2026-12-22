using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NimBus.WebApp.Mcp.Operations;

namespace NimBus.WebApp.Mcp.Access;

/// <summary>
/// Hides the tools the MCP access policy switches off from <c>tools/list</c> and refuses direct
/// calls to them. The read tools are never hidden.
/// </summary>
public static class McpToolAccess
{
    /// <summary>The tools that change a message, and the capability each needs.</summary>
    public static readonly IReadOnlyDictionary<string, OperatorAction> ChangeTools = new Dictionary<string, OperatorAction>(StringComparer.Ordinal)
    {
        ["nimbus_resubmit_message"] = OperatorAction.Resubmit,
        ["nimbus_skip_message"] = OperatorAction.Skip,
        ["nimbus_set_message_reported"] = OperatorAction.Report,
        ["nimbus_record_classification"] = OperatorAction.Classify,
        ["nimbus_settle_handoff"] = OperatorAction.SettleHandoff,
        ["nimbus_reprocess_deferred"] = OperatorAction.ReprocessDeferred,
        ["nimbus_skip_deferred_tracking"] = OperatorAction.SkipDeferredTracking,
        ["nimbus_resubmit_with_changes"] = OperatorAction.ResubmitWithChanges,
        // It changes no message, but like recording a classification it is not a read.
        ["nimbus_request_approval"] = OperatorAction.RequestApproval,
        // Endpoint setup: Owner-level settings, for a person's agent only.
        ["nimbus_set_endpoint_ownership"] = OperatorAction.SetEndpointOwnership,
        ["nimbus_subscribe_endpoint_alerts"] = OperatorAction.ManageAlertSubscriptions,
        ["nimbus_unsubscribe_endpoint_alerts"] = OperatorAction.ManageAlertSubscriptions,
        ["nimbus_create_endpoint_alert_rule"] = OperatorAction.ManageAlertRules,
        ["nimbus_update_endpoint_alert_rule"] = OperatorAction.ManageAlertRules,
        ["nimbus_delete_endpoint_alert_rule"] = OperatorAction.ManageAlertRules,
    };

    /// <summary>
    /// Lists an endpoint's alert subscriptions. It changes nothing, but it shows webhook addresses
    /// only Owners see, so it is hidden with the setup tools.
    /// </summary>
    public const string ListSubscriptionsTool = "nimbus_list_endpoint_alert_subscriptions";

    /// <summary>
    /// The Owner-only configuration read tools gated by <see cref="McpAccessPolicy.AllowsConfigurationReads"/>.
    /// Kept separate from <see cref="ChangeTools"/> so read-only approved clients can still call them.
    /// </summary>
    public static readonly IReadOnlySet<string> ConfigReadTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "nimbus_list_access",
        "nimbus_get_platform_settings",
        "nimbus_get_topology_drift",
    };

    /// <summary>The actions <c>nimbus_prepare_action</c> previews.</summary>
    public static readonly IReadOnlyList<OperatorAction> PreparedActions =
    [
        OperatorAction.Resubmit, OperatorAction.Skip, OperatorAction.SettleHandoff,
        OperatorAction.ReprocessDeferred, OperatorAction.SkipDeferredTracking, OperatorAction.ResubmitWithChanges,
    ];

    /// <summary>Records a classification; the <c>handle-failures</c> prompt follows it.</summary>
    public const string RecordTool = "nimbus_record_classification";

    /// <summary>Previews a recovery action; listed while at least one of them is allowed.</summary>
    public const string PrepareTool = "nimbus_prepare_action";

    /// <summary>Whether <paramref name="tool"/> is available to <paramref name="caller"/> under <paramref name="policy"/>.</summary>
    public static bool IsAvailable(string tool, McpAccessPolicy policy, McpCaller caller)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(caller);

        if (string.Equals(tool, PrepareTool, StringComparison.Ordinal))
        {
            return policy.ClientMayChange(caller) && PreparedActions.Any(policy.AllowsAction);
        }

        // Endpoint setup is never for a workload or an agent key, whatever the switch says.
        if (string.Equals(tool, ListSubscriptionsTool, StringComparison.Ordinal))
            return !caller.IsWorkload && policy.ClientMayChange(caller) && policy.Settings.Capabilities.SetupEndpoints;

        // Owner-only configuration read tools stay available to read-only clients (no ClientMayChange check).
        if (ConfigReadTools.Contains(tool))
            return policy.AllowsConfigurationReads;

        return !ChangeTools.TryGetValue(tool, out var action)
            || (policy.ClientMayChange(caller) && policy.AllowsAction(action)
                && !(OperatorActionAccess.IsSetup(action) && caller.IsWorkload));
    }

    /// <summary>The <c>tools/list</c> filter.</summary>
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> FilterList(McpRequestHandler<ListToolsRequestParams, ListToolsResult> next)
        => async (request, cancellationToken) =>
        {
            var result = await next(request, cancellationToken).ConfigureAwait(false);
            var (policy, caller, _) = Resolve(request.Services);
            if (policy is null)
            {
                result.Tools = [];
                return result;
            }

            result.Tools = result.Tools.Where(tool => IsAvailable(tool.Name, policy, caller)).ToList();
            return result;
        };

    /// <summary>The <c>tools/call</c> filter.</summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> FilterCall(McpRequestHandler<CallToolRequestParams, CallToolResult> next)
        => async (request, cancellationToken) =>
        {
            var tool = request.Params?.Name ?? string.Empty;
            var (policy, caller, http) = Resolve(request.Services);
            if (policy is not null && IsAvailable(tool, policy, caller))
                return await next(request, cancellationToken).ConfigureAwait(false);

            if (http is not null && policy is not null)
            {
                var refusals = http.RequestServices.GetRequiredService<McpAccessRefusals>();
                await refusals.RecordAsync(http, caller, McpRefusalReason.Tool, tool).ConfigureAwait(false);
            }

            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = $"[PermissionDenied] {tool} is turned off by an administrator." }],
            };
        };

    /// <summary>The live policy, the caller and the HTTP context of an MCP request.</summary>
    internal static (McpAccessPolicy? Policy, McpCaller Caller, HttpContext? Http) Resolve(IServiceProvider? services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var http = services.GetService<IHttpContextAccessor>()?.HttpContext;
        var runtime = services.GetRequiredService<McpOperatorRuntime>();
        var policy = services.GetRequiredService<IMcpAccessPolicyProvider>().Current;
        return (policy, McpCaller.From(http?.User, runtime.Mode), http);
    }
}
