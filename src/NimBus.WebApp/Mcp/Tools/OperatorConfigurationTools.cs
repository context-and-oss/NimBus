using System.ComponentModel;
using ModelContextProtocol.Server;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.AlertRules;

namespace NimBus.WebApp.Mcp.Tools;

/// <summary>
/// Read-only configuration inspection tools for the operator MCP server.
/// </summary>
[McpServerToolType]
public sealed partial class OperatorConfigurationTools
{
    private readonly OperatorEndpointCatalog _catalog;
    private readonly IEndpointAuthorizationService _authorization;
    private readonly OperatorActionAccess _actionAccess;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly McpOperatorRuntime _runtime;
    private readonly ILogger<OperatorConfigurationTools> _logger;
    private readonly EndpointAlertSubscriptionRules _subscriptionRules;
    private readonly IEndpointMetadataStore? _metadata;
    private readonly IAlertRuleStore? _alertRules;

    /// <summary>Creates the configuration tools for one request.</summary>
    public OperatorConfigurationTools(
        OperatorEndpointCatalog catalog,
        IEndpointAuthorizationService authorization,
        OperatorActionAccess actionAccess,
        IHttpContextAccessor httpContextAccessor,
        McpOperatorRuntime runtime,
        ILogger<OperatorConfigurationTools> logger,
        EndpointAlertSubscriptionRules subscriptionRules,
        IEnumerable<IEndpointMetadataStore> metadata,
        IEnumerable<IAlertRuleStore> alertRules)
    {
        _catalog = catalog;
        _authorization = authorization;
        _actionAccess = actionAccess;
        _httpContextAccessor = httpContextAccessor;
        _runtime = runtime;
        _logger = logger;
        _subscriptionRules = subscriptionRules;
        _metadata = metadata.LastOrDefault();
        _alertRules = alertRules.LastOrDefault();
    }

    /// <summary>Returns an endpoint's configuration snapshot, advisory setup findings, and guided next actions.</summary>
    [McpServerTool(Name = "nimbus_get_endpoint_configuration", Title = "NimBus endpoint configuration", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns one endpoint's configuration snapshot: ownership (including ownershipVersion for nimbus_set_endpoint_ownership), heartbeat enabled state, Service Bus subscription status, alert rules (definitions and current state; target mail addresses and webhook URLs are shown only to delegated endpoint Owners and omitted for Readers, workloads and agent keys), server-derived advisory setup findings, and guided next actions. Does not include webhook alert subscriptions. Requires the Reader role on the endpoint.")]
    public async Task<EndpointConfigurationResult> GetEndpointConfigurationAsync(
        [Description("Endpoint id, as returned by nimbus_list_endpoints.")] string endpointId)
    {
        var endpoint = await _catalog.RequireReadableAsync(endpointId).ConfigureAwait(false);
        var (metadata, metadataAvailable) = await ReadMetadataAsync(endpoint).ConfigureAwait(false);
        var (rules, alertRuleStoreAvailable) = await ReadAlertRulesAsync(endpoint).ConfigureAwait(false);

        var ownership = metadataAvailable ? OperatorMessageTools.ToOwnership(metadata) : null;
        var heartbeatEnabled = metadata?.IsHeartbeatEnabled != false;
        var subscriptionStatus = metadata?.SubscriptionStatus is { } known
            ? (known ? "active" : "disabled")
            : null;

        var caller = McpCaller.From(_httpContextAccessor.HttpContext?.User, _runtime.Mode);
        var canSeeTargetAddresses = !caller.IsWorkload
            && await _authorization.HasRoleAsync(AccessRole.Owner, endpoint).ConfigureAwait(false);

        var alertRules = rules.Select(r => ToAlertRuleInfo(r, canSeeTargetAddresses)).ToList();

        var request = _httpContextAccessor.HttpContext?.Request;
        var ownershipPageUrl = OperatorProjection.EndpointOwnershipUrl(request, endpoint);
        var alertsPageUrl = OperatorProjection.EndpointAlertsUrl(request, endpoint);
        var heartbeatPageUrl = OperatorProjection.HeartbeatSettingsUrl(request);

        var findings = EndpointConfigurationFindings.Evaluate(
            metadata,
            rules,
            alertRuleStoreAvailable,
            ownershipPageUrl,
            alertsPageUrl,
            heartbeatPageUrl);

        var canSetOwnership = await _actionAccess
            .MaySetupAsync(OperatorAction.SetEndpointOwnership, endpoint)
            .ConfigureAwait(false);

        var canCreateAlertRule = alertRuleStoreAvailable
            && _subscriptionRules.WebhooksConfigured
            && _subscriptionRules.Options.GetBearerTokenPrefixes().Count > 0
            && await _actionAccess.MaySetupAsync(OperatorAction.ManageAlertRules, endpoint).ConfigureAwait(false);

        var nextActions = OperatorNextActions.ForEndpointConfiguration(
            endpoint,
            ownership?.OwnershipVersion,
            findings,
            canSetOwnership,
            ownershipPageUrl,
            alertsPageUrl,
            heartbeatPageUrl,
            canCreateAlertRule);

        return new EndpointConfigurationResult(
            _catalog.Environment,
            DateTimeOffset.UtcNow,
            endpoint,
            ownership,
            heartbeatEnabled,
            subscriptionStatus,
            alertRules,
            findings,
            nextActions);
    }

    private async Task<(EndpointMetadata? Metadata, bool Available)> ReadMetadataAsync(string endpoint)
    {
        if (_metadata is null)
            return (null, false);

        try
        {
            return (await _metadata.GetEndpointMetadata(endpoint).ConfigureAwait(false), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogMetadataUnavailable(_logger, ex, endpoint);
            return (null, false);
        }
    }

    private async Task<(IReadOnlyList<AlertRule> Rules, bool Available)> ReadAlertRulesAsync(string endpoint)
    {
        if (_alertRules is null)
            return ([], false);

        try
        {
            var rules = await _alertRules.ListAlertRulesByEndpoint(endpoint).ConfigureAwait(false);
            return (rules, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogAlertRulesUnavailable(_logger, ex, endpoint);
            return ([], false);
        }
    }

    internal static EndpointAlertRuleInfo ToAlertRuleInfo(AlertRule rule, bool canSeeTargetAddresses) => new(
        rule.RuleId,
        rule.Name,
        rule.Enabled,
        new EndpointAlertRuleConditionInfo(
            rule.Condition.Kind,
            rule.Condition.EventTypes.ToList(),
            rule.Condition.Statuses.ToList(),
            rule.Condition.ErrorTextContains,
            rule.Condition.Categories.ToList(),
            rule.Condition.Threshold,
            rule.Condition.WindowMinutes,
            rule.Condition.Minutes,
            rule.Condition.DeferredThreshold),
        rule.FireAfterMinutes,
        rule.ResolveAfterMinutes,
        rule.Targets.Select(t => new EndpointAlertRuleTargetInfo(
            t.TargetId,
            t.Type == AlertRuleTargetType.Webhook ? "webhook" : "mail",
            canSeeTargetAddresses ? t.Address : null,
            canSeeTargetAddresses ? t.Url : null)).ToList(),
        new EndpointAlertRuleStateInfo(
            rule.State.Status.ToString(),
            rule.State.SinceUtc is { } since ? OperatorProjection.Utc(since) : null,
            rule.State.LastValue,
            rule.State.ConditionTrueSinceUtc is { } trueSince ? OperatorProjection.Utc(trueSince) : null,
            rule.State.ConditionFalseSinceUtc is { } falseSince ? OperatorProjection.Utc(falseSince) : null,
            rule.State.PendingNotices.Count),
        rule.CreatedBy,
        OperatorProjection.Utc(rule.CreatedAtUtc),
        rule.UpdatedBy,
        OperatorProjection.Utc(rule.UpdatedAtUtc),
        canSeeTargetAddresses ? AlertRuleEditor.RuleVersion(rule) : null);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Endpoint metadata for {EndpointId} could not be read")]
    private static partial void LogMetadataUnavailable(ILogger logger, Exception exception, string endpointId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Alert rules for {EndpointId} could not be read")]
    private static partial void LogAlertRulesUnavailable(ILogger logger, Exception exception, string endpointId);
}

/// <summary>Result of <c>nimbus_get_endpoint_configuration</c>.</summary>
/// <param name="Environment">The configured NimBus environment name.</param>
/// <param name="AsOfUtc">When the result was produced.</param>
/// <param name="EndpointId">The endpoint.</param>
/// <param name="Ownership">Endpoint ownership block (identical to <c>nimbus_get_endpoint</c>), including <c>ownershipVersion</c>; null only when metadata storage is unavailable.</param>
/// <param name="HeartbeatEnabled">Whether heartbeat probing is effectively enabled for this endpoint (opt-out: true unless explicitly disabled).</param>
/// <param name="SubscriptionStatus">Service Bus subscription status (<c>active</c>, <c>disabled</c>, or null when unknown).</param>
/// <param name="AlertRules">Alert rule definitions and current state on this endpoint; target addresses and URLs are omitted unless the caller is a delegated endpoint Owner.</param>
/// <param name="Findings">Server-derived advisory setup findings for this endpoint.</param>
/// <param name="NextActions">Guided next actions for addressing the findings.</param>
public sealed record EndpointConfigurationResult(
    string? Environment,
    DateTimeOffset AsOfUtc,
    string EndpointId,
    EndpointOwnership? Ownership,
    bool HeartbeatEnabled,
    string? SubscriptionStatus,
    IReadOnlyList<EndpointAlertRuleInfo> AlertRules,
    IReadOnlyList<EndpointConfigurationFinding> Findings,
    IReadOnlyList<NextAction> NextActions);

/// <summary>One alert rule definition and its current evaluation state.</summary>
/// <param name="Id">Alert rule id.</param>
/// <param name="Name">Rule display name.</param>
/// <param name="Enabled">Whether the rule is currently enabled.</param>
/// <param name="Condition">The rule's trigger condition.</param>
/// <param name="FireAfterMinutes">Minutes the condition must hold before firing.</param>
/// <param name="ResolveAfterMinutes">Minutes the condition must stay clear before resolving.</param>
/// <param name="Targets">Notification targets; mail addresses and webhook URLs are populated only for delegated endpoint Owners and never include signing secrets.</param>
/// <param name="State">Current evaluation state of the rule.</param>
/// <param name="CreatedBy">Who created the rule.</param>
/// <param name="CreatedAtUtc">When the rule was created.</param>
/// <param name="UpdatedBy">Who last updated the rule.</param>
/// <param name="UpdatedAtUtc">When the rule was last updated.</param>
/// <param name="RuleVersion">Canonical definition hash for optimistic concurrency on updates and deletes; populated only for delegated endpoint Owners, otherwise null.</param>
public sealed record EndpointAlertRuleInfo(
    string Id,
    string Name,
    bool Enabled,
    EndpointAlertRuleConditionInfo Condition,
    int FireAfterMinutes,
    int ResolveAfterMinutes,
    IReadOnlyList<EndpointAlertRuleTargetInfo> Targets,
    EndpointAlertRuleStateInfo State,
    string? CreatedBy,
    DateTime CreatedAtUtc,
    string? UpdatedBy,
    DateTime UpdatedAtUtc,
    string? RuleVersion = null);

/// <summary>An alert rule's condition.</summary>
/// <param name="Kind">Condition kind (e.g. failure_backlog, failure_occurrences, blocked_session, silence).</param>
/// <param name="EventTypes">Event type filter; empty means all.</param>
/// <param name="Statuses">Resolution status filter for backlog rules.</param>
/// <param name="ErrorTextContains">Substring filter on error text, if any.</param>
/// <param name="Categories">Failure classification category filter, if any.</param>
/// <param name="Threshold">Count threshold for counted rules.</param>
/// <param name="WindowMinutes">Rolling window in minutes for occurrence rules.</param>
/// <param name="Minutes">Duration in minutes for blocked-session or silence rules.</param>
/// <param name="DeferredThreshold">Deferred message threshold for blocked-session rules.</param>
public sealed record EndpointAlertRuleConditionInfo(
    string Kind,
    IReadOnlyList<string> EventTypes,
    IReadOnlyList<string> Statuses,
    string? ErrorTextContains,
    IReadOnlyList<string> Categories,
    int Threshold,
    int? WindowMinutes,
    int? Minutes,
    int? DeferredThreshold);

/// <summary>One notification target on an alert rule. Never carries a signing secret.</summary>
/// <param name="Id">Target id.</param>
/// <param name="Type"><c>mail</c> or <c>webhook</c>.</param>
/// <param name="Address">Mail address; populated only for delegated endpoint Owners, otherwise null.</param>
/// <param name="Url">Webhook URL; populated only for delegated endpoint Owners, otherwise null.</param>
public sealed record EndpointAlertRuleTargetInfo(
    string Id,
    string Type,
    string? Address,
    string? Url);

/// <summary>Current evaluation state of an alert rule.</summary>
/// <param name="Status">Evaluation status (e.g. Ok, Pending, Firing).</param>
/// <param name="SinceUtc">When the rule entered <paramref name="Status"/>.</param>
/// <param name="LastValue">Most recently observed metric value.</param>
/// <param name="ConditionTrueSinceUtc">When the condition first became true in the current streak, if applicable.</param>
/// <param name="ConditionFalseSinceUtc">When the condition first became false in the current streak, if applicable.</param>
/// <param name="PendingNotices">Number of pending notification deliveries.</param>
public sealed record EndpointAlertRuleStateInfo(
    string Status,
    DateTime? SinceUtc,
    long? LastValue,
    DateTime? ConditionTrueSinceUtc,
    DateTime? ConditionFalseSinceUtc,
    int PendingNotices);
