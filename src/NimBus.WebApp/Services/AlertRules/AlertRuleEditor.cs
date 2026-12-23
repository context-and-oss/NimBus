using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NimBus.Alerts;
using NimBus.Extensions.IntegrationIntelligence;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.WebApp.Mcp.Operations;
using Api = NimBus.WebApp.ManagementApi;

namespace NimBus.WebApp.Services.AlertRules;

/// <summary>
/// Shared alert-rule validation, condition mapping, target id assignment, rule creation/update,
/// delete notification, audit projection and definition version hashing used by both the REST API
/// and the operator MCP tools.
/// </summary>
public sealed class AlertRuleEditor
{
    /// <summary>The most rules one endpoint can have.</summary>
    public const int MaxRulesPerEndpoint = 20;

    /// <summary>The most targets one rule can have.</summary>
    public const int MaxTargetsPerRule = 10;

    /// <summary>The highest threshold.</summary>
    public const int MaxThreshold = 100;

    /// <summary>The shortest window a failure-occurrences rule can count in.</summary>
    public const int MinWindowMinutes = 5;

    /// <summary>The longest window a failure-occurrences rule can count in (a day).</summary>
    public const int MaxWindowMinutes = 1440;

    /// <summary>The longest blocked or silent period a rule can wait for (a day).</summary>
    public const int MaxMinutes = 1440;

    /// <summary>The shortest silence a rule can watch for.</summary>
    public const int MinSilenceMinutes = 5;

    /// <summary>The highest deferred-event threshold of a blocked-session rule.</summary>
    public const int MaxDeferredThreshold = 1000;

    /// <summary>The most classification categories one rule can filter by.</summary>
    public const int MaxCategories = 8;

    private const string FireAfterError = "fireAfterMinutes must be 0 to 60.";

    private static readonly string[] KnownStatuses = ["Failed", "DeadLettered", "Unsupported"];

    /// <summary>The categories a rule can filter by: every classification category but unknown, in a fixed order.</summary>
    public static readonly IReadOnlyList<string> SelectableCategories = FailureClassificationQuestionSet.Categories
        .Where(c => c != ClassificationMatch.UnknownCategory)
        .Order(StringComparer.Ordinal)
        .ToArray();

    /// <summary>The field names <see cref="ChangedFields"/> reports, in definition order.</summary>
    public static readonly IReadOnlyList<string> FieldNames =
    [
        "name", "enabled", "condition", "fireAfterMinutes", "resolveAfterMinutes", "targets",
    ];

    private readonly AlertRuleDelivery _delivery;
    private readonly TimeProvider _time;
    private readonly IAlertSignalStore? _signals;
    private readonly IAlertRuleClassifications? _classifications;

    /// <summary>Creates the editor.</summary>
    public AlertRuleEditor(
        AlertRuleDelivery delivery,
        TimeProvider time,
        IAlertSignalStore? signals = null,
        FailureClassificationReader? classificationReader = null)
        : this(delivery, time, signals, classificationReader is null ? null : new ReaderAlertRuleClassifications(classificationReader))
    {
    }

    /// <summary>Creates the editor over any classification source (tests).</summary>
    internal AlertRuleEditor(
        AlertRuleDelivery delivery,
        TimeProvider time,
        IAlertSignalStore? signals,
        IAlertRuleClassifications? classifications)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentNullException.ThrowIfNull(time);
        _delivery = delivery;
        _time = time;
        _signals = signals;
        _classifications = classifications;
    }

    /// <summary>Whether classification categories are available in this deployment.</summary>
    public bool ClassificationAvailable => _classifications is not null;

    /// <summary>The classification categories selectable in this deployment, or empty when unavailable.</summary>
    public IReadOnlyList<string> Categories => _classifications is null ? [] : SelectableCategories;

    /// <summary>The kinds this deployment can evaluate: the backlog always, the rest with an alert signal store.</summary>
    public IEnumerable<string> AvailableKinds()
        => _signals is null ? [AlertRuleConditionKinds.FailureBacklog] : AlertRuleConditionKinds.All;

    /// <summary>Validates a REST alert-rule request.</summary>
    public List<string> Validate(Api.AlertRuleRequest? body)
        => Validate(body is null ? null : FromApi(body), requireConditionKind: false);

    /// <summary>Validates an alert-rule definition.</summary>
    /// <param name="body">The rule definition to validate.</param>
    /// <param name="requireConditionKind">True when <c>condition.kind</c> must be explicitly supplied (MCP).</param>
    public List<string> Validate(AlertRuleDefinitionInput? body, bool requireConditionKind = false)
    {
        var errors = new List<string>();
        if (body is null)
            return ["A rule is required."];

        if (string.IsNullOrWhiteSpace(body.Name) || body.Name.Trim().Length > 100)
            errors.Add("name must be 1 to 100 characters.");

        if (body.Condition is null)
            errors.Add("condition is required.");
        else
            ValidateCondition(body.Condition, errors, requireConditionKind);

        if (body.FireAfterMinutes is < 0 or > 60)
            errors.Add(FireAfterError);

        if (body.ResolveAfterMinutes is < 1 or > 60)
            errors.Add("resolveAfterMinutes must be 1 to 60.");

        var targets = body.Targets ?? [];
        if (targets.Count is < 1 or > MaxTargetsPerRule)
            errors.Add($"targets must have 1 to {MaxTargetsPerRule} entries.");

        foreach (var target in targets)
        {
            if (target.KeptUnchanged)
                continue;

            switch (target.Type?.ToLowerInvariant())
            {
                case "mail":
                    if (!MailAddress.TryCreate(target.Address, out _))
                        errors.Add("A mail target needs a mail address.");
                    else if (!_delivery.MailEnabled)
                        errors.Add("Alert mail is not configured on this WebApp (NimBus:Alerts:Mail).");
                    break;
                case "webhook":
                    if (!_delivery.WebhookEnabled)
                        errors.Add("Alert webhooks are not configured on this WebApp (NimBus:Alerts:Webhook:SigningKey).");
                    else if (!_delivery.CanSendTo(target.Url))
                        errors.Add($"A webhook target needs an absolute https URL without user information, at most {EndpointAlertWebhook.MaxUrlLength} characters.");
                    break;
                default:
                    errors.Add("A target's type must be mail or webhook.");
                    break;
            }
        }

        return errors.Distinct().ToList();
    }

    /// <summary>Validates a REST condition model.</summary>
    public void ValidateCondition(Api.AlertRuleCondition condition, List<string> errors)
        => ValidateCondition(FromApi(condition), errors, requireKind: false);

    /// <summary>Validates a rule condition, appending error messages to <paramref name="errors"/>.</summary>
    public void ValidateCondition(AlertRuleConditionInput condition, List<string> errors, bool requireKind = false)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(errors);

        var kind = requireKind
            ? (condition.Kind?.Trim().ToLowerInvariant() ?? string.Empty)
            : KindOf(condition);

        if (!AlertRuleConditionKinds.All.Contains(kind))
        {
            errors.Add($"condition.kind must be {string.Join(", ", AlertRuleConditionKinds.All)}.");
        }
        else if (!AvailableKinds().Contains(kind))
        {
            errors.Add($"condition.kind {kind} needs a storage provider that can read alert signals, and this deployment has none.");
        }

        switch (kind)
        {
            case AlertRuleConditionKinds.FailureBacklog:
            case AlertRuleConditionKinds.FailureOccurrences:
                if (condition.Threshold is < 1 or > MaxThreshold)
                    errors.Add($"condition.threshold must be 1 to {MaxThreshold}.");
                if (condition.ErrorTextContains is { Length: > 200 })
                    errors.Add("condition.errorTextContains must be at most 200 characters.");
                var eventTypes = condition.EventTypes ?? [];
                if (eventTypes.Count > 20 || eventTypes.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 200))
                    errors.Add("condition.eventTypes must be at most 20 names of 1 to 200 characters.");
                if (kind == AlertRuleConditionKinds.FailureBacklog)
                {
                    if ((condition.Statuses ?? []).Any(s => !KnownStatuses.Contains(s, StringComparer.OrdinalIgnoreCase)))
                        errors.Add("condition.statuses must be Failed, DeadLettered or Unsupported.");
                }
                else if (condition.WindowMinutes is not (>= MinWindowMinutes and <= MaxWindowMinutes))
                {
                    errors.Add($"condition.windowMinutes must be {MinWindowMinutes} to {MaxWindowMinutes}.");
                }

                var categories = condition.Categories ?? [];
                if (categories.Count > 0 && _classifications is null)
                    errors.Add("condition.categories needs Integration Intelligence, and this deployment can't read classifications.");
                else if (categories.Count > MaxCategories || categories.Any(c => !SelectableCategories.Contains(c)))
                    errors.Add($"condition.categories must be at most {MaxCategories} of {string.Join(", ", SelectableCategories)}.");

                break;
            case AlertRuleConditionKinds.BlockedSession:
                if (condition.Minutes is null && condition.DeferredThreshold is null)
                    errors.Add("A blocked-session condition needs minutes, deferredThreshold or both.");
                if (condition.Minutes is < 1 or > MaxMinutes)
                    errors.Add($"condition.minutes must be 1 to {MaxMinutes}.");
                if (condition.DeferredThreshold is < 1 or > MaxDeferredThreshold)
                    errors.Add($"condition.deferredThreshold must be 1 to {MaxDeferredThreshold}.");
                break;
            case AlertRuleConditionKinds.Silence:
                if (condition.Minutes is not (>= MinSilenceMinutes and <= MaxMinutes))
                    errors.Add($"condition.minutes must be {MinSilenceMinutes} to {MaxMinutes}.");
                break;
        }
    }

    /// <summary>Converts a REST condition model into the stored condition.</summary>
    public static AlertRuleCondition ToCondition(Api.AlertRuleCondition condition)
        => ToCondition(FromApi(condition));

    /// <summary>Converts a validated condition input into the stored condition, keeping only the fields its kind uses.</summary>
    public static AlertRuleCondition ToCondition(AlertRuleConditionInput condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var kind = KindOf(condition);
        var counted = kind is AlertRuleConditionKinds.FailureBacklog or AlertRuleConditionKinds.FailureOccurrences;
        return new AlertRuleCondition
        {
            Kind = kind,
            EventTypes = counted ? (condition.EventTypes ?? []).Select(t => t.Trim()).Distinct(StringComparer.Ordinal).ToList() : [],
            Statuses = kind == AlertRuleConditionKinds.FailureBacklog
                ? (condition.Statuses ?? [])
                    .Select(s => KnownStatuses.First(k => string.Equals(k, s, StringComparison.OrdinalIgnoreCase)))
                    .Distinct(StringComparer.Ordinal)
                    .ToList()
                : [],
            ErrorTextContains = counted && !string.IsNullOrWhiteSpace(condition.ErrorTextContains) ? condition.ErrorTextContains.Trim() : null,
            Threshold = counted ? condition.Threshold : 1,
            WindowMinutes = kind == AlertRuleConditionKinds.FailureOccurrences ? condition.WindowMinutes : null,
            Minutes = kind is AlertRuleConditionKinds.BlockedSession or AlertRuleConditionKinds.Silence ? condition.Minutes : null,
            DeferredThreshold = kind == AlertRuleConditionKinds.BlockedSession ? condition.DeferredThreshold : null,
            Categories = counted ? (condition.Categories ?? []).Distinct(StringComparer.Ordinal).ToList() : [],
        };
    }

    /// <summary>
    /// Keeps the id (and so the signing secret) of every target sent with an existing id; numbers
    /// the new ones after the highest id the rule has used.
    /// </summary>
    public static List<AlertRuleTarget> AssignTargets(IEnumerable<AlertRuleTargetInput> requested, IReadOnlyCollection<AlertRuleTarget> existing)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(existing);

        var next = existing
            .Select(t => int.TryParse(t.TargetId.TrimStart('t'), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max() + 1;
        var result = new List<AlertRuleTarget>();
        foreach (var target in requested)
        {
            var type = string.Equals(target.Type, "webhook", StringComparison.OrdinalIgnoreCase)
                ? AlertRuleTargetType.Webhook
                : AlertRuleTargetType.Mail;
            var kept = existing.FirstOrDefault(t => t.TargetId == target.Id && t.Type == type);
            if (target.KeptUnchanged && kept is not null)
            {
                result.Add(kept.Clone());
                continue;
            }

            result.Add(new AlertRuleTarget
            {
                TargetId = kept?.TargetId ?? string.Create(CultureInfo.InvariantCulture, $"t{next++}"),
                Type = type,
                Address = type == AlertRuleTargetType.Mail ? target.Address?.Trim() : null,
                Url = type == AlertRuleTargetType.Webhook ? target.Url?.Trim() : null,
            });
        }

        return result;
    }

    /// <summary>Builds a new <see cref="AlertRule"/> with a fresh id and initial state.</summary>
    public static AlertRule BuildNewRule(string endpointId, AlertRuleDefinitionInput input, string author, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(input);
        return new AlertRule
        {
            RuleId = Guid.NewGuid().ToString("N"),
            EndpointId = endpointId,
            Name = input.Name!.Trim(),
            Enabled = input.Enabled,
            Condition = ToCondition(input.Condition!),
            FireAfterMinutes = input.FireAfterMinutes,
            ResolveAfterMinutes = input.ResolveAfterMinutes,
            Targets = AssignTargets(input.Targets!, []),
            CreatedBy = author,
            CreatedAtUtc = now,
            UpdatedBy = author,
            UpdatedAtUtc = now,
            State = new AlertRuleState(),
        };
    }

    /// <summary>
    /// Applies <paramref name="input"/> to a clone of <paramref name="current"/>, resetting state and
    /// queuing a resolved notice (<c>rule_changed</c> / <c>rule_disabled</c>) when the condition
    /// changed or the rule was disabled while Firing.
    /// </summary>
    public static AlertRule ApplyUpdate(AlertRule current, AlertRuleDefinitionInput input, string author, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(input);

        var updated = current.Clone();
        updated.Name = input.Name!.Trim();
        updated.Enabled = input.Enabled;
        updated.Condition = ToCondition(input.Condition!);
        updated.FireAfterMinutes = input.FireAfterMinutes;
        updated.ResolveAfterMinutes = input.ResolveAfterMinutes;
        updated.Targets = AssignTargets(input.Targets!, current.Targets);
        updated.UpdatedBy = author;
        updated.UpdatedAtUtc = now;

        var conditionChanged = !ConditionsEqual(current.Condition, updated.Condition);
        var disabled = current.Enabled && !updated.Enabled;
        if (conditionChanged || disabled)
        {
            // Closes an open incident with a notice to the targets the rule had, then starts
            // the new definition from Ok, in the same write.
            if (current.State.Status == AlertRuleStatus.Firing)
            {
                AlertRuleEvaluator.Transition(current, updated.State, AlertRuleStatus.Ok,
                    disabled ? AlertRuleResolveReasons.RuleDisabled : AlertRuleResolveReasons.RuleChanged,
                    value: null, now);
            }

            updated.State.Status = AlertRuleStatus.Ok;
            updated.State.LastValue = null;
            updated.State.ConditionTrueSinceUtc = null;
            updated.State.ConditionFalseSinceUtc = null;
            updated.State.SinceUtc = updated.Enabled ? null : now;
        }

        return updated;
    }

    /// <summary>Sends each target a resolved notice with reason <c>rule_deleted</c>, best-effort.</summary>
    public async Task NotifyDeletedAsync(AlertRule rule, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var now = _time.GetUtcNow().UtcDateTime;
        var state = rule.State.Clone();
        AlertRuleEvaluator.Transition(rule, state, AlertRuleStatus.Ok, AlertRuleResolveReasons.RuleDeleted, value: null, now);
        foreach (var pending in state.PendingNotices.Where(p => p.Reason == AlertRuleResolveReasons.RuleDeleted))
        {
            var notice = new AlertRuleNotice(pending.NoticeId, rule.RuleId, rule.Name, rule.EndpointId, AlertRuleStatus.Ok,
                AlertRuleResolveReasons.RuleDeleted, null, rule.Condition, now,
                AlertRuleText.LinkFor(_delivery.WebAppUrl, rule.EndpointId, rule.Condition), rule.FireAfterMinutes);
            try
            {
                await _delivery.DeliverAsync(notice, pending.Target, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Best-effort: the rule is gone, so there is no state to keep a retry in.
            }
        }
    }

    /// <summary>
    /// Computes the canonical definition version hash of <paramref name="rule"/>:
    /// <c>base64url(SHA-256)</c> over its rule id, name, enabled, condition, fireAfterMinutes,
    /// resolveAfterMinutes, and each target's id, type, address and URL. Unaffected by evaluator
    /// state writes.
    /// </summary>
    public static string RuleVersion(AlertRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var json = System.Text.Json.JsonSerializer.Serialize(DefinitionProjection(rule));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Returns the definition field names (<see cref="FieldNames"/>) that differ between
    /// <paramref name="before"/> and <paramref name="after"/>.
    /// </summary>
    public static IReadOnlyList<string> ChangedFields(AlertRule before, AlertRule after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        var left = System.Text.Json.JsonSerializer.SerializeToElement(DefinitionProjection(before));
        var right = System.Text.Json.JsonSerializer.SerializeToElement(DefinitionProjection(after));
        return FieldNames
            .Where(name => !string.Equals(
                left.GetProperty(name).GetRawText(),
                right.GetProperty(name).GetRawText(),
                StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>
    /// Whether two conditions are identical under ordinal comparison of every field, including
    /// <see cref="AlertRuleCondition.ErrorTextContains"/>.
    /// </summary>
    internal static bool ConditionsEqual(AlertRuleCondition left, AlertRuleCondition right)
        => string.Equals(
            JsonConvert.SerializeObject(left),
            JsonConvert.SerializeObject(right),
            StringComparison.Ordinal);

    /// <summary>
    /// Whether using <paramref name="candidate"/> (already normalized by <see cref="ToCondition(AlertRuleConditionInput)"/>)
    /// requires <c>PiiReader</c>: true whenever it carries an error text filter unless updating an
    /// existing rule whose normalized counting condition is unchanged.
    /// </summary>
    internal static bool RequiresPiiReader(AlertRuleCondition candidate, AlertRuleCondition? current = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return !string.IsNullOrWhiteSpace(candidate.ErrorTextContains)
            && (current is null || !ConditionsEqual(ToCondition(FromStored(current)), candidate));
    }

    /// <summary>
    /// Serializes the audit payload for a refused error-text match: puts the SHA-256 hash of
    /// <paramref name="normalizedTerm"/> first so it survives truncation, and never records the term.
    /// </summary>
    internal static string SerializeErrorTextRefusalAudit(
        string normalizedTerm,
        string channel,
        string? action = null,
        string? ruleId = null,
        string? name = null,
        string? clientId = null)
    {
        var data = new JObject
        {
            ["errorTextHash"] = OperatorPayloadEdit.Hash(normalizedTerm),
            ["channel"] = channel,
        };
        if (action is not null) data["action"] = action;
        if (ruleId is not null) data["ruleId"] = ruleId;
        if (name is not null) data["name"] = name;
        if (clientId is not null) data["clientId"] = clientId;
        return data.ToString(Formatting.None);
    }

    /// <summary>
    /// The audit projection of <paramref name="rule"/>. Targets record id, type and webhook
    /// scheme+host only (<c>urlHost</c>, null for mail) so audit rows never hold mail addresses,
    /// URL paths/queries, or secrets.
    /// </summary>
    public static object AuditView(AlertRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return new
        {
            ruleId = rule.RuleId,
            name = rule.Name,
            enabled = rule.Enabled,
            condition = rule.Condition,
            fireAfterMinutes = rule.FireAfterMinutes,
            resolveAfterMinutes = rule.ResolveAfterMinutes,
            targets = rule.Targets.Select(t => new
            {
                id = t.TargetId,
                type = t.Type.ToString(),
                urlHost = t.Type == AlertRuleTargetType.Webhook ? EndpointAlertSubscriptionRules.UrlHost(t.Url) : null,
            }),
        };
    }

    /// <summary>Serializes the audit row payload for an alert rule creation or deletion.</summary>
    public static string SerializeCreateOrDeleteAudit(AlertRule rule, string channel, string? clientId = null, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var targets = rule.Targets.Select(t => new
        {
            id = t.TargetId,
            type = t.Type.ToString(),
            urlHost = t.Type == AlertRuleTargetType.Webhook ? EndpointAlertSubscriptionRules.UrlHost(t.Url) : null,
        });

        if (clientId is null && reason is null)
        {
            return JsonConvert.SerializeObject(new
            {
                ruleId = rule.RuleId,
                name = rule.Name,
                enabled = rule.Enabled,
                condition = rule.Condition,
                fireAfterMinutes = rule.FireAfterMinutes,
                resolveAfterMinutes = rule.ResolveAfterMinutes,
                targets,
                channel,
            });
        }

        return JsonConvert.SerializeObject(new
        {
            ruleId = rule.RuleId,
            name = rule.Name,
            enabled = rule.Enabled,
            condition = rule.Condition,
            fireAfterMinutes = rule.FireAfterMinutes,
            resolveAfterMinutes = rule.ResolveAfterMinutes,
            targets,
            channel,
            clientId,
            reason,
        });
    }

    /// <summary>Serializes the audit row payload for an alert rule update.</summary>
    public static string SerializeUpdateAudit(AlertRule before, AlertRule after, string channel, string? clientId = null, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        if (clientId is null && reason is null)
        {
            return JsonConvert.SerializeObject(new
            {
                before = AuditView(before),
                after = AuditView(after),
                channel,
            });
        }

        return JsonConvert.SerializeObject(new
        {
            before = AuditView(before),
            after = AuditView(after),
            channel,
            clientId,
            reason,
        });
    }

    /// <summary>Converts a REST <see cref="Api.AlertRuleRequest"/> to <see cref="AlertRuleDefinitionInput"/>.</summary>
    public static AlertRuleDefinitionInput FromApi(Api.AlertRuleRequest body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return new AlertRuleDefinitionInput(
            body.Name,
            body.Enabled,
            body.Condition is null ? null : FromApi(body.Condition),
            body.FireAfterMinutes,
            body.ResolveAfterMinutes,
            body.Targets?.Select(t => new AlertRuleTargetInput(t.Id, t.Type, t.Address, t.Url)).ToList());
    }

    /// <summary>Converts a REST <see cref="Api.AlertRuleCondition"/> to <see cref="AlertRuleConditionInput"/>.</summary>
    public static AlertRuleConditionInput FromApi(Api.AlertRuleCondition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return new AlertRuleConditionInput(
            condition.Kind,
            condition.EventTypes?.ToList(),
            condition.Statuses?.ToList(),
            condition.ErrorTextContains,
            condition.Categories?.ToList(),
            condition.Threshold,
            condition.WindowMinutes,
            condition.Minutes,
            condition.DeferredThreshold);
    }

    /// <summary>Converts a stored <see cref="AlertRuleCondition"/> to <see cref="AlertRuleConditionInput"/>.</summary>
    public static AlertRuleConditionInput FromStored(AlertRuleCondition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return new AlertRuleConditionInput(
            condition.Kind,
            condition.EventTypes?.ToList(),
            condition.Statuses?.ToList(),
            condition.ErrorTextContains,
            condition.Categories?.ToList(),
            condition.Threshold,
            condition.WindowMinutes,
            condition.Minutes,
            condition.DeferredThreshold);
    }

    private static string KindOf(AlertRuleConditionInput condition)
        => string.IsNullOrWhiteSpace(condition.Kind) ? AlertRuleConditionKinds.FailureBacklog : condition.Kind.Trim().ToLowerInvariant();

    private static object DefinitionProjection(AlertRule rule) => new
    {
        ruleId = rule.RuleId,
        name = rule.Name,
        enabled = rule.Enabled,
        condition = new
        {
            kind = rule.Condition.Kind,
            eventTypes = rule.Condition.EventTypes ?? [],
            statuses = rule.Condition.Statuses ?? [],
            errorTextContains = rule.Condition.ErrorTextContains,
            categories = rule.Condition.Categories ?? [],
            threshold = rule.Condition.Threshold,
            windowMinutes = rule.Condition.WindowMinutes,
            minutes = rule.Condition.Minutes,
            deferredThreshold = rule.Condition.DeferredThreshold,
        },
        fireAfterMinutes = rule.FireAfterMinutes,
        resolveAfterMinutes = rule.ResolveAfterMinutes,
        targets = rule.Targets.Select(t => new
        {
            id = t.TargetId,
            type = t.Type.ToString(),
            address = t.Address,
            url = t.Url,
        }),
    };
}

/// <summary>An alert-rule definition input shared between REST and MCP validation.</summary>
/// <param name="Name">Rule display name.</param>
/// <param name="Enabled">Whether the rule is enabled.</param>
/// <param name="Condition">The trigger condition.</param>
/// <param name="FireAfterMinutes">Minutes the condition must hold before firing.</param>
/// <param name="ResolveAfterMinutes">Minutes the condition must stay clear before resolving.</param>
/// <param name="Targets">Notification targets.</param>
public sealed record AlertRuleDefinitionInput(
    string? Name,
    bool Enabled,
    AlertRuleConditionInput? Condition,
    int FireAfterMinutes,
    int ResolveAfterMinutes,
    IReadOnlyList<AlertRuleTargetInput>? Targets);

/// <summary>An alert-rule condition input shared between REST and MCP validation.</summary>
/// <param name="Kind">Condition kind.</param>
/// <param name="EventTypes">Event type ids to filter by.</param>
/// <param name="Statuses">Resolution statuses to filter by (failure_backlog).</param>
/// <param name="ErrorTextContains">Substring filter on error text.</param>
/// <param name="Categories">Failure classification categories to filter by.</param>
/// <param name="Threshold">Count threshold for counted rules.</param>
/// <param name="WindowMinutes">Rolling window in minutes for failure_occurrences.</param>
/// <param name="Minutes">Duration in minutes for blocked_session or silence.</param>
/// <param name="DeferredThreshold">Deferred message threshold for blocked_session.</param>
public sealed record AlertRuleConditionInput(
    string? Kind,
    IReadOnlyList<string>? EventTypes = null,
    IReadOnlyList<string>? Statuses = null,
    string? ErrorTextContains = null,
    IReadOnlyList<string>? Categories = null,
    int Threshold = 1,
    int? WindowMinutes = null,
    int? Minutes = null,
    int? DeferredThreshold = null);

/// <summary>One notification target input shared between REST and MCP validation.</summary>
/// <param name="Id">Existing target id when keeping or updating a target; null for a new target.</param>
/// <param name="Type"><c>mail</c> or <c>webhook</c>.</param>
/// <param name="Address">Mail address for mail targets.</param>
/// <param name="Url">Webhook URL for webhook targets.</param>
/// <param name="KeptUnchanged">True when an existing stored target is kept byte-for-byte on an MCP update.</param>
public sealed record AlertRuleTargetInput(
    string? Id,
    string? Type,
    string? Address,
    string? Url,
    bool KeptUnchanged = false);
