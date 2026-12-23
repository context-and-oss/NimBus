using System.ComponentModel;
using System.Security.Claims;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using NimBus.Alerts;
using NimBus.Core;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.AlertRules;

namespace NimBus.WebApp.Mcp.Tools;

/// <summary>
/// Alert-rule management tools for a person's agent with Owner on the endpoint (or site Owner):
/// creating, updating (including enabling and disabling) and deleting alert rules with
/// bearer-authenticated webhook targets. Never available to unattended workloads or MCP agent
/// keys; no webhook signing secret is ever derived, accepted or returned.
/// </summary>
[McpServerToolType]
public sealed class OperatorAlertRuleTools
{
    private const int MaxSaveAttempts = 3;

    private readonly IPlatform _platform;
    private readonly OperatorEndpointCatalog _catalog;
    private readonly OperatorActionAccess _access;
    private readonly OperatorMutationLimiter _limiter;
    private readonly AlertRuleEditor _editor;
    private readonly EndpointAlertSubscriptionRules _subscriptionRules;
    private readonly IEndpointAuthorizationService _authorization;
    private readonly IAuditLogService _audit;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly McpOperatorRuntime _runtime;
    private readonly TimeProvider _time;
    private readonly IAlertRuleStore? _alertRuleStore;

    /// <summary>Creates the alert-rule tools for one request.</summary>
    public OperatorAlertRuleTools(
        IPlatform platform,
        OperatorEndpointCatalog catalog,
        OperatorActionAccess access,
        OperatorMutationLimiter limiter,
        AlertRuleEditor editor,
        EndpointAlertSubscriptionRules subscriptionRules,
        IEndpointAuthorizationService authorization,
        IAuditLogService audit,
        IHttpContextAccessor httpContextAccessor,
        McpOperatorRuntime runtime,
        TimeProvider time,
        IEnumerable<IAlertRuleStore> alertRuleStores)
    {
        _platform = platform;
        _catalog = catalog;
        _access = access;
        _limiter = limiter;
        _editor = editor;
        _subscriptionRules = subscriptionRules;
        _authorization = authorization;
        _audit = audit;
        _httpContextAccessor = httpContextAccessor;
        _runtime = runtime;
        _time = time;
        _alertRuleStore = alertRuleStores.LastOrDefault();
    }

    /// <summary>Creates an alert rule on an endpoint with bearer-authenticated webhook targets.</summary>
    [McpServerTool(Name = "nimbus_create_endpoint_alert_rule", Title = "Create a NimBus endpoint alert rule", ReadOnly = false, Idempotent = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Creates an alert rule on an endpoint with 1-10 HTTPS webhook targets under administrator-configured BearerTokens prefixes. Never derives or returns signing secrets. Idempotent by trimmed case-insensitive rule name after validation and authorization: if a rule with the same name already exists on the endpoint, returns it with existing true without writing or auditing. Requires the delegated nimbus.setup scope, Owner on the endpoint (or site Owner) and the Set up endpoints switch; setting condition.errorTextContains also requires PiiReader. Show the change and ask the user before calling.")]
    public async Task<CreateEndpointAlertRuleResult> CreateEndpointAlertRuleAsync(
        [Description("Endpoint id, as returned by nimbus_list_endpoints.")] string endpointId,
        [Description("Rule display name, 1-100 characters.")] string name,
        [Description("The rule trigger condition; kind is required (failure_backlog, failure_occurrences, blocked_session or silence).")] McpAlertRuleConditionInput condition,
        [Description("1-10 webhook targets, each { url } under one of features.alertWebhookPrefixes from nimbus_get_capabilities.")] McpAlertRuleCreateTargetInput?[] targets,
        [Description("Why you are creating this alert rule, 1-500 characters. Recorded in the audit log.")] string reason,
        [Description("Whether the rule is enabled. Default true.")] bool enabled = true,
        [Description("Minutes the condition must hold before firing (0-60). Default 0.")] int fireAfterMinutes = 0,
        [Description("Minutes the condition must stay clear before resolving (1-60). Default 5.")] int resolveAfterMinutes = 5)
    {
        var endpoint = await RequireSetupEndpointAsync(endpointId).ConfigureAwait(false);
        var http = Http();
        _limiter.Acquire(http);

        var store = RequireStore();
        var trimmedReason = RequireReason(reason);

        var targetInputs = new List<AlertRuleTargetInput>();
        if (targets is not null)
        {
            foreach (var target in targets)
            {
                if (target is null)
                    throw OperatorToolErrors.InvalidArgument("Each target must specify a webhook url.");

                if (!_subscriptionRules.WebhooksConfigured)
                    throw OperatorToolErrors.FeatureUnavailable($"Alert webhooks are not configured on this deployment ({AlertWebhookOptions.SectionName}:SigningKey).");

                var urlError = _subscriptionRules.ValidateMcpWebhookUrl(target.Url);
                if (urlError is not null)
                    throw OperatorToolErrors.InvalidArgument(urlError);

                targetInputs.Add(new AlertRuleTargetInput(Id: null, Type: "webhook", Address: null, Url: target.Url));
            }
        }

        if (targetInputs.Count > 0 && !_subscriptionRules.WebhooksConfigured)
            throw OperatorToolErrors.FeatureUnavailable($"Alert webhooks are not configured on this deployment ({AlertWebhookOptions.SectionName}:SigningKey).");

        var definition = new AlertRuleDefinitionInput(
            name,
            enabled,
            condition is null ? null : ToConditionInput(condition),
            fireAfterMinutes,
            resolveAfterMinutes,
            targetInputs);

        var errors = _editor.Validate(definition, requireConditionKind: true);
        if (errors.Count > 0)
            throw OperatorToolErrors.InvalidArgument(string.Join(" ", errors));

        var normalizedCondition = AlertRuleEditor.ToCondition(definition.Condition!);
        var clientId = McpCaller.From(http.User, _runtime.Mode).ClientId;
        if (AlertRuleEditor.RequiresPiiReader(normalizedCondition)
            && !await ErrorTextSearchPolicy.IsAllowedAsync(_authorization, normalizedCondition.ErrorTextContains).ConfigureAwait(false))
        {
            await _audit.LogAuditAsync(
                MessageAuditType.AlertRuleCreated,
                http,
                accessDenied: true,
                data: AlertRuleEditor.SerializeErrorTextRefusalAudit(normalizedCondition.ErrorTextContains!, EndpointAlertSubscriptionRules.McpChannel, clientId: clientId),
                endpointId: endpoint).ConfigureAwait(false);
            throw OperatorToolErrors.PermissionDenied($"{ErrorTextSearchPolicy.RefusalCode}: {ErrorTextSearchPolicy.AlertRuleRefusalDetail}");
        }

        var existingRules = await store.ListAlertRulesByEndpoint(endpoint).ConfigureAwait(false);
        var trimmedName = name.Trim();
        var existing = existingRules.FirstOrDefault(r => string.Equals(r.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return new CreateEndpointAlertRuleResult(
                endpoint,
                OperatorConfigurationTools.ToAlertRuleInfo(existing, canSeeTargetAddresses: true),
                Existing: true);
        }

        if (existingRules.Count >= AlertRuleEditor.MaxRulesPerEndpoint)
            throw OperatorToolErrors.InvalidArgument($"An endpoint can have at most {AlertRuleEditor.MaxRulesPerEndpoint} alert rules.");

        var now = _time.GetUtcNow().UtcDateTime;
        var rule = AlertRuleEditor.BuildNewRule(endpoint, definition, ResolveAuthor(http.User), now);

        try
        {
            await _audit.LogRequiredAuditAsync(
                MessageAuditType.AlertRuleCreated,
                http,
                data: AlertRuleEditor.SerializeCreateOrDeleteAudit(rule, EndpointAlertSubscriptionRules.McpChannel, clientId, trimmedReason),
                endpointId: endpoint).ConfigureAwait(false);
        }
        catch (AuditUnavailableException)
        {
            throw OperatorToolErrors.AuditUnavailable();
        }

        var saved = await store.TrySaveAlertRuleDefinition(rule, expectedVersion: null).ConfigureAwait(false);
        if (saved is null)
            throw OperatorToolErrors.SourceUnavailable("The alert rule could not be stored.");

        return new CreateEndpointAlertRuleResult(
            endpoint,
            OperatorConfigurationTools.ToAlertRuleInfo(saved, canSeeTargetAddresses: true),
            Existing: false);
    }

    /// <summary>Updates an endpoint's alert rule by partial merge with optimistic definition version check.</summary>
    [McpServerTool(Name = "nimbus_update_endpoint_alert_rule", Title = "Update a NimBus endpoint alert rule", ReadOnly = false, Idempotent = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Updates an alert rule on an endpoint by partial merge: omitted or null fields keep their stored values; condition and targets replace their whole stored value when provided. Existing targets (including mail targets) can be kept untouched by { id }, new webhook targets added by { url }, and existing webhook targets updated by { id, url }. Requires ruleVersion from nimbus_get_endpoint_configuration, the delegated nimbus.setup scope, Owner on the endpoint (or site Owner) and the Set up endpoints switch; setting, changing or altering the counting condition of a rule with condition.errorTextContains also requires PiiReader. Show the change and ask the user before calling.")]
    public async Task<UpdateEndpointAlertRuleResult> UpdateEndpointAlertRuleAsync(
        [Description("Endpoint id, as returned by nimbus_list_endpoints.")] string endpointId,
        [Description("Alert rule id, as returned by nimbus_get_endpoint_configuration.")] string ruleId,
        [Description("ruleVersion from nimbus_get_endpoint_configuration: the definition you decided on.")] string ruleVersion,
        [Description("Why you are updating this alert rule, 1-500 characters. Recorded in the audit log.")] string reason,
        [Description("New rule display name (1-100 characters). Omit or pass null to keep stored value.")] string? name = null,
        [Description("Whether the rule is enabled. Omit or pass null to keep stored value.")] bool? enabled = null,
        [Description("Replacement trigger condition; replaces the whole condition when provided.")] McpAlertRuleConditionInput? condition = null,
        [Description("Minutes the condition must hold before firing (0-60). Omit or pass null to keep stored value.")] int? fireAfterMinutes = null,
        [Description("Minutes the condition must stay clear before resolving (1-60). Omit or pass null to keep stored value.")] int? resolveAfterMinutes = null,
        [Description("Replacement target list: { id } keeps an existing target untouched, { url } adds a webhook target, { id, url } updates an existing webhook target's URL. Omitted stored targets are removed.")] McpAlertRuleUpdateTargetInput?[]? targets = null)
    {
        var endpoint = await RequireSetupEndpointAsync(endpointId).ConfigureAwait(false);
        var http = Http();
        _limiter.Acquire(http);

        var store = RequireStore();
        if (string.IsNullOrWhiteSpace(ruleId))
            throw OperatorToolErrors.InvalidArgument("ruleId is required.");
        if (string.IsNullOrWhiteSpace(ruleVersion))
            throw OperatorToolErrors.InvalidArgument("ruleVersion is required. Read the rule with nimbus_get_endpoint_configuration first.");

        var trimmedRuleId = ruleId.Trim();
        var trimmedVersion = ruleVersion.Trim();
        var trimmedReason = RequireReason(reason);
        var clientId = McpCaller.From(http.User, _runtime.Mode).ClientId;
        var author = ResolveAuthor(http.User);
        string? lastAuditedBefore = null;

        for (var attempt = 0; attempt < MaxSaveAttempts; attempt++)
        {
            var current = await store.GetAlertRule(endpoint, trimmedRuleId).ConfigureAwait(false);
            if (current is null)
                throw OperatorToolErrors.StaleAlertRule($"Alert rule '{trimmedRuleId}' no longer exists on endpoint '{endpoint}'.");

            if (!string.Equals(AlertRuleEditor.RuleVersion(current), trimmedVersion, StringComparison.Ordinal))
                throw OperatorToolErrors.StaleAlertRule($"Alert rule '{trimmedRuleId}' on endpoint '{endpoint}' changed since you read it.");

            var mergedTargets = targets is null
                ? current.Targets.Select(t => new AlertRuleTargetInput(
                    t.TargetId,
                    t.Type == AlertRuleTargetType.Webhook ? "webhook" : "mail",
                    t.Address,
                    t.Url,
                    KeptUnchanged: true)).ToList()
                : MergeTargets(targets, current.Targets);

            var definition = new AlertRuleDefinitionInput(
                name ?? current.Name,
                enabled ?? current.Enabled,
                condition is not null ? ToConditionInput(condition) : AlertRuleEditor.FromStored(current.Condition),
                fireAfterMinutes ?? current.FireAfterMinutes,
                resolveAfterMinutes ?? current.ResolveAfterMinutes,
                mergedTargets);

            var errors = _editor.Validate(definition, requireConditionKind: condition is not null);
            if (errors.Count > 0)
                throw OperatorToolErrors.InvalidArgument(string.Join(" ", errors));

            var candidateCondition = AlertRuleEditor.ToCondition(definition.Condition!);
            if (AlertRuleEditor.RequiresPiiReader(candidateCondition, current.Condition)
                && !await ErrorTextSearchPolicy.IsAllowedAsync(_authorization, candidateCondition.ErrorTextContains).ConfigureAwait(false))
            {
                await _audit.LogAuditAsync(
                    MessageAuditType.AlertRuleUpdated,
                    http,
                    accessDenied: true,
                    data: AlertRuleEditor.SerializeErrorTextRefusalAudit(candidateCondition.ErrorTextContains!, EndpointAlertSubscriptionRules.McpChannel, ruleId: trimmedRuleId, clientId: clientId),
                    endpointId: endpoint).ConfigureAwait(false);
                throw OperatorToolErrors.PermissionDenied($"{ErrorTextSearchPolicy.RefusalCode}: {ErrorTextSearchPolicy.AlertRuleRefusalDetail}");
            }

            var now = _time.GetUtcNow().UtcDateTime;
            var updated = AlertRuleEditor.ApplyUpdate(current, definition, author, now);
            var changed = AlertRuleEditor.ChangedFields(current, updated);
            if (changed.Count == 0)
            {
                return new UpdateEndpointAlertRuleResult(
                    endpoint,
                    OperatorConfigurationTools.ToAlertRuleInfo(current, canSeeTargetAddresses: true),
                    [],
                    Unchanged: true);
            }

            var beforeJson = JsonConvert.SerializeObject(AlertRuleEditor.AuditView(current));
            if (!string.Equals(lastAuditedBefore, beforeJson, StringComparison.Ordinal))
            {
                try
                {
                    await _audit.LogRequiredAuditAsync(
                        MessageAuditType.AlertRuleUpdated,
                        http,
                        data: AlertRuleEditor.SerializeUpdateAudit(current, updated, EndpointAlertSubscriptionRules.McpChannel, clientId, trimmedReason),
                        endpointId: endpoint).ConfigureAwait(false);
                }
                catch (AuditUnavailableException)
                {
                    throw OperatorToolErrors.AuditUnavailable();
                }

                lastAuditedBefore = beforeJson;
            }

            var saved = await store.TrySaveAlertRuleDefinition(updated, current.Version).ConfigureAwait(false);
            if (saved is not null)
            {
                return new UpdateEndpointAlertRuleResult(
                    endpoint,
                    OperatorConfigurationTools.ToAlertRuleInfo(saved, canSeeTargetAddresses: true),
                    changed,
                    Unchanged: false);
            }
        }

        throw OperatorToolErrors.StaleAlertRule($"Alert rule '{trimmedRuleId}' on endpoint '{endpoint}' kept changing while it was being saved.");
    }

    /// <summary>Deletes an alert rule from an endpoint with optimistic definition version check.</summary>
    [McpServerTool(Name = "nimbus_delete_endpoint_alert_rule", Title = "Delete a NimBus endpoint alert rule", ReadOnly = false, Idempotent = true, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes an alert rule from an endpoint. Repeating for a rule that is no longer on the endpoint returns removed false without writing or auditing. Deleting a Firing rule sends best-effort rule_deleted resolved notices to its targets. Requires ruleVersion from nimbus_get_endpoint_configuration, the delegated nimbus.setup scope, Owner on the endpoint (or site Owner) and the Set up endpoints switch. Show the change and ask the user before calling.")]
    public async Task<DeleteEndpointAlertRuleResult> DeleteEndpointAlertRuleAsync(
        [Description("Endpoint id, as returned by nimbus_list_endpoints.")] string endpointId,
        [Description("Alert rule id, as returned by nimbus_get_endpoint_configuration.")] string ruleId,
        [Description("ruleVersion from nimbus_get_endpoint_configuration: the definition you decided on.")] string ruleVersion,
        [Description("Why you are deleting this alert rule, 1-500 characters. Recorded in the audit log.")] string reason)
    {
        var endpoint = await RequireSetupEndpointAsync(endpointId).ConfigureAwait(false);
        var http = Http();
        _limiter.Acquire(http);

        var store = RequireStore();
        if (string.IsNullOrWhiteSpace(ruleId))
            throw OperatorToolErrors.InvalidArgument("ruleId is required.");
        if (string.IsNullOrWhiteSpace(ruleVersion))
            throw OperatorToolErrors.InvalidArgument("ruleVersion is required. Read the rule with nimbus_get_endpoint_configuration first.");

        var trimmedRuleId = ruleId.Trim();
        var trimmedVersion = ruleVersion.Trim();
        var trimmedReason = RequireReason(reason);
        var clientId = McpCaller.From(http.User, _runtime.Mode).ClientId;
        string? lastAuditedView = null;

        for (var attempt = 0; attempt < MaxSaveAttempts; attempt++)
        {
            var current = await store.GetAlertRule(endpoint, trimmedRuleId).ConfigureAwait(false);
            if (current is null)
                return new DeleteEndpointAlertRuleResult(endpoint, trimmedRuleId, Removed: false);

            if (!string.Equals(AlertRuleEditor.RuleVersion(current), trimmedVersion, StringComparison.Ordinal))
                throw OperatorToolErrors.StaleAlertRule($"Alert rule '{trimmedRuleId}' on endpoint '{endpoint}' changed since you read it.");

            var currentView = JsonConvert.SerializeObject(AlertRuleEditor.AuditView(current));
            if (!string.Equals(lastAuditedView, currentView, StringComparison.Ordinal))
            {
                try
                {
                    await _audit.LogRequiredAuditAsync(
                        MessageAuditType.AlertRuleDeleted,
                        http,
                        data: AlertRuleEditor.SerializeCreateOrDeleteAudit(current, EndpointAlertSubscriptionRules.McpChannel, clientId, trimmedReason),
                        endpointId: endpoint).ConfigureAwait(false);
                }
                catch (AuditUnavailableException)
                {
                    throw OperatorToolErrors.AuditUnavailable();
                }

                lastAuditedView = currentView;
            }

            if (await store.DeleteAlertRule(endpoint, trimmedRuleId, current.Version).ConfigureAwait(false))
            {
                if (current.State.Status == AlertRuleStatus.Firing)
                    await _editor.NotifyDeletedAsync(current, http.RequestAborted).ConfigureAwait(false);
                return new DeleteEndpointAlertRuleResult(endpoint, trimmedRuleId, Removed: true);
            }
        }

        throw OperatorToolErrors.StaleAlertRule($"Alert rule '{trimmedRuleId}' on endpoint '{endpoint}' kept changing while it was being deleted.");
    }

    private List<AlertRuleTargetInput> MergeTargets(McpAlertRuleUpdateTargetInput?[] requested, IReadOnlyList<AlertRuleTarget> stored)
    {
        var result = new List<AlertRuleTargetInput>(requested.Length);
        foreach (var entry in requested)
        {
            if (entry is null)
                throw OperatorToolErrors.InvalidArgument("Each target entry must specify id, url, or both.");

            var hasId = !string.IsNullOrWhiteSpace(entry.Id);
            var hasUrl = !string.IsNullOrWhiteSpace(entry.Url);
            if (!hasId && !hasUrl)
                throw OperatorToolErrors.InvalidArgument("Each target entry must specify id, url, or both.");

            if (hasId && !hasUrl)
            {
                var id = entry.Id!.Trim();
                var existing = stored.FirstOrDefault(t => string.Equals(t.TargetId, id, StringComparison.Ordinal));
                if (existing is null)
                    throw OperatorToolErrors.InvalidArgument($"Target id '{id}' does not exist on this alert rule.");

                result.Add(new AlertRuleTargetInput(
                    existing.TargetId,
                    existing.Type == AlertRuleTargetType.Webhook ? "webhook" : "mail",
                    existing.Address,
                    existing.Url,
                    KeptUnchanged: true));
                continue;
            }

            if (!hasId && hasUrl)
            {
                if (!_subscriptionRules.WebhooksConfigured)
                    throw OperatorToolErrors.FeatureUnavailable($"Alert webhooks are not configured on this deployment ({AlertWebhookOptions.SectionName}:SigningKey).");

                var urlError = _subscriptionRules.ValidateMcpWebhookUrl(entry.Url);
                if (urlError is not null)
                    throw OperatorToolErrors.InvalidArgument(urlError);

                result.Add(new AlertRuleTargetInput(Id: null, Type: "webhook", Address: null, Url: entry.Url));
                continue;
            }

            // Both id and url are provided: update an existing webhook target's URL while keeping its id.
            var targetId = entry.Id!.Trim();
            var match = stored.FirstOrDefault(t => string.Equals(t.TargetId, targetId, StringComparison.Ordinal));
            if (match is null)
                throw OperatorToolErrors.InvalidArgument($"Target id '{targetId}' does not exist on this alert rule.");

            if (match.Type != AlertRuleTargetType.Webhook)
                throw OperatorToolErrors.InvalidArgument($"Target '{targetId}' is a mail target and cannot be changed over MCP; keep it by id only or remove it.");

            if (string.Equals(match.Url?.Trim(), entry.Url!.Trim(), StringComparison.Ordinal))
            {
                result.Add(new AlertRuleTargetInput(match.TargetId, "webhook", Address: null, match.Url, KeptUnchanged: true));
                continue;
            }

            if (!_subscriptionRules.WebhooksConfigured)
                throw OperatorToolErrors.FeatureUnavailable($"Alert webhooks are not configured on this deployment ({AlertWebhookOptions.SectionName}:SigningKey).");

            var changedUrlError = _subscriptionRules.ValidateMcpWebhookUrl(entry.Url);
            if (changedUrlError is not null)
                throw OperatorToolErrors.InvalidArgument(changedUrlError);

            result.Add(new AlertRuleTargetInput(match.TargetId, "webhook", Address: null, entry.Url));
        }

        return result;
    }

    private static AlertRuleConditionInput ToConditionInput(McpAlertRuleConditionInput condition)
        => new(
            condition.Kind,
            condition.EventTypes,
            condition.Statuses,
            condition.ErrorTextContains,
            condition.Categories,
            condition.Threshold ?? 1,
            condition.WindowMinutes,
            condition.Minutes,
            condition.DeferredThreshold);

    private IAlertRuleStore RequireStore()
        => _alertRuleStore ?? throw OperatorToolErrors.FeatureUnavailable("Alert rules are not available on this storage provider.");

    private async Task<string> RequireSetupEndpointAsync(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
            throw OperatorToolErrors.InvalidArgument("endpointId is required.");

        var trimmed = endpointId.Trim();
        var catalogId = _platform.Endpoints
            .FirstOrDefault(e => string.Equals(e.Id, trimmed, StringComparison.OrdinalIgnoreCase))?.Id;
        await _access.RequireSetupAsync(OperatorAction.ManageAlertRules, catalogId ?? trimmed).ConfigureAwait(false);
        if (catalogId is null || !EndpointVisibility.IsListed(catalogId, _catalog.Environment))
            throw OperatorToolErrors.EndpointNotFound(trimmed);
        return catalogId;
    }

    private HttpContext Http()
        => _httpContextAccessor.HttpContext ?? throw new InvalidOperationException("No active HTTP request.");

    private static string RequireReason(string? reason)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > OperatorEndpointSetupTools.MaxReasonLength)
            throw OperatorToolErrors.InvalidArgument($"reason is required and must be at most {OperatorEndpointSetupTools.MaxReasonLength} characters.");
        return trimmed;
    }

    private string ResolveAuthor(ClaimsPrincipal? user)
    {
        var name = user?.Identities.FirstOrDefault()?.Name;
        if (string.IsNullOrWhiteSpace(name))
            name = user?.FindFirst(ClaimTypes.Name)?.Value;
        return string.IsNullOrWhiteSpace(name) ? _authorization.GetCurrentUserName() ?? "unknown" : name;
    }
}

/// <summary>Condition input for MCP alert-rule create and update tools.</summary>
/// <param name="Kind">Condition kind: <c>failure_backlog</c>, <c>failure_occurrences</c>, <c>blocked_session</c>, or <c>silence</c>.</param>
/// <param name="EventTypes">Optional event type ids to filter by; empty or omitted means all.</param>
/// <param name="Statuses">Optional resolution statuses for <c>failure_backlog</c> (<c>Failed</c>, <c>DeadLettered</c>, <c>Unsupported</c>).</param>
/// <param name="ErrorTextContains">Optional substring filter on error text (at most 200 characters).</param>
/// <param name="Categories">Optional failure classification categories (requires Integration Intelligence).</param>
/// <param name="Threshold">Count threshold for counted rules (1-100); defaults to 1 when omitted.</param>
/// <param name="WindowMinutes">Rolling window in minutes for <c>failure_occurrences</c> (5-1440).</param>
/// <param name="Minutes">Duration in minutes for <c>blocked_session</c> (1-1440) or <c>silence</c> (5-1440).</param>
/// <param name="DeferredThreshold">Deferred event threshold for <c>blocked_session</c> (1-1000).</param>
public sealed record McpAlertRuleConditionInput(
    string? Kind,
    IReadOnlyList<string>? EventTypes = null,
    IReadOnlyList<string>? Statuses = null,
    string? ErrorTextContains = null,
    IReadOnlyList<string>? Categories = null,
    int? Threshold = null,
    int? WindowMinutes = null,
    int? Minutes = null,
    int? DeferredThreshold = null);

/// <summary>Webhook target input for <c>nimbus_create_endpoint_alert_rule</c>. Mail targets stay UI-only.</summary>
/// <param name="Url">Absolute HTTPS webhook URL under one of <c>features.alertWebhookPrefixes</c>.</param>
public sealed record McpAlertRuleCreateTargetInput(string? Url);

/// <summary>Target input for <c>nimbus_update_endpoint_alert_rule</c>.</summary>
/// <param name="Id">Existing target id to keep untouched (when <paramref name="Url"/> is omitted) or update (for webhook targets).</param>
/// <param name="Url">Webhook URL for a new target (when <paramref name="Id"/> is omitted) or updated URL for an existing webhook target.</param>
public sealed record McpAlertRuleUpdateTargetInput(string? Id = null, string? Url = null);

/// <summary>Result of <c>nimbus_create_endpoint_alert_rule</c>. Never carries a signing secret.</summary>
/// <param name="EndpointId">The endpoint.</param>
/// <param name="Rule">The created or existing alert rule, including its <c>ruleVersion</c>.</param>
/// <param name="Existing">True when a rule with the same name already existed and nothing was written.</param>
public sealed record CreateEndpointAlertRuleResult(
    string EndpointId,
    EndpointAlertRuleInfo Rule,
    bool Existing);

/// <summary>Result of <c>nimbus_update_endpoint_alert_rule</c>. Never carries a signing secret.</summary>
/// <param name="EndpointId">The endpoint.</param>
/// <param name="Rule">The updated or unchanged alert rule, including its <c>ruleVersion</c>.</param>
/// <param name="Changed">Definition field names changed; empty when unchanged.</param>
/// <param name="Unchanged">True when the merged definition matched the stored one and nothing was written.</param>
public sealed record UpdateEndpointAlertRuleResult(
    string EndpointId,
    EndpointAlertRuleInfo Rule,
    IReadOnlyList<string> Changed,
    bool Unchanged);

/// <summary>Result of <c>nimbus_delete_endpoint_alert_rule</c>.</summary>
/// <param name="EndpointId">The endpoint.</param>
/// <param name="RuleId">The deleted rule id.</param>
/// <param name="Removed">True when removed; false when no rule with that id existed on the endpoint.</param>
public sealed record DeleteEndpointAlertRuleResult(
    string EndpointId,
    string RuleId,
    bool Removed);
