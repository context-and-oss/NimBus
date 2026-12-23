using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using NimBus.Alerts;
using NimBus.Core;
using NimBus.Extensions.IntegrationIntelligence;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.AlertRules;
using Api = NimBus.WebApp.ManagementApi;
using AccessRole = NimBus.WebApp.Services.AccessRole;

namespace NimBus.WebApp.Controllers.ApiContract;

/// <summary>
/// The alert rules API. Anyone who can read an endpoint sees its rules; only the
/// endpoint's Owners (and Site Owners) see where notices go, and only they create, change and
/// delete rules. Every write is audited before it is stored, never with a secret. A rule is always
/// loaded by the endpoint in the URL and its id together, so a rule id from another endpoint is
/// not found.
/// </summary>
public class AlertRulesImplementation : Api.IAlertRulesApiController
{
    /// <summary>The most rules one endpoint can have.</summary>
    public const int MaxRulesPerEndpoint = AlertRuleEditor.MaxRulesPerEndpoint;

    /// <summary>The most targets one rule can have.</summary>
    public const int MaxTargetsPerRule = AlertRuleEditor.MaxTargetsPerRule;

    /// <summary>The highest threshold.</summary>
    public const int MaxThreshold = AlertRuleEditor.MaxThreshold;

    /// <summary>The shortest window a failure-occurrences rule can count in.</summary>
    public const int MinWindowMinutes = AlertRuleEditor.MinWindowMinutes;

    /// <summary>The longest window a failure-occurrences rule can count in (a day).</summary>
    public const int MaxWindowMinutes = AlertRuleEditor.MaxWindowMinutes;

    /// <summary>The longest blocked or silent period a rule can wait for (a day).</summary>
    public const int MaxMinutes = AlertRuleEditor.MaxMinutes;

    /// <summary>The shortest silence a rule can watch for.</summary>
    public const int MinSilenceMinutes = AlertRuleEditor.MinSilenceMinutes;

    /// <summary>The highest deferred-event threshold of a blocked-session rule.</summary>
    public const int MaxDeferredThreshold = AlertRuleEditor.MaxDeferredThreshold;

    /// <summary>The most classification categories one rule can filter by.</summary>
    public const int MaxCategories = AlertRuleEditor.MaxCategories;

    private const string AuditUnavailableMessage = "The change could not be audited, so it was not made.";

    private readonly HttpContext _context;
    private readonly IEndpointAuthorizationService _authorization;
    private readonly IAuditLogService _audit;
    private readonly IPlatform _platform;
    private readonly AlertRuleDelivery _delivery;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _time;
    private readonly IAlertRuleStore? _store;
    private readonly IAlertSignalStore? _signals;
    private readonly IMessageTrackingStore? _events;
    private readonly IAlertRuleClassifications? _classifications;
    private readonly AlertRuleEditor _editor;

    /// <summary>Creates the controller implementation.</summary>
    public AlertRulesImplementation(
        IHttpContextAccessor contextAccessor,
        IEndpointAuthorizationService authorization,
        IAuditLogService audit,
        IPlatform platform,
        AlertRuleDelivery delivery,
        IConfiguration configuration,
        TimeProvider time,
        IAlertRuleStore? store = null,
        IAlertSignalStore? signals = null,
        IMessageTrackingStore? events = null,
        FailureClassificationReader? classificationReader = null)
        : this(contextAccessor, authorization, audit, platform, delivery, configuration, time, store, signals, events,
            classificationReader is null ? null : new ReaderAlertRuleClassifications(classificationReader))
    {
    }

    /// <summary>Creates the implementation over any classification source (tests).</summary>
    internal AlertRulesImplementation(
        IHttpContextAccessor contextAccessor,
        IEndpointAuthorizationService authorization,
        IAuditLogService audit,
        IPlatform platform,
        AlertRuleDelivery delivery,
        IConfiguration configuration,
        TimeProvider time,
        IAlertRuleStore? store,
        IAlertSignalStore? signals,
        IMessageTrackingStore? events,
        IAlertRuleClassifications? classifications)
    {
        _signals = signals;
        _events = events;
        _classifications = classifications;
        ArgumentNullException.ThrowIfNull(contextAccessor);
        _context = contextAccessor.HttpContext!;
        _authorization = authorization;
        _audit = audit;
        _platform = platform;
        _delivery = delivery;
        _configuration = configuration;
        _time = time;
        _store = store;
        _editor = new AlertRuleEditor(delivery, time, signals, classifications);
    }

    /// <inheritdoc />
    public async Task<ActionResult<Api.AlertRuleList>> GetEndpointAlertRulesAsync(string endpointId)
    {
        if (!EndpointVerificationService.EndpointExists(_platform, endpointId))
            return new NotFoundObjectResult("Endpoint not found");
        if (!await _authorization.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();
        if (_store is null)
            return NotImplemented();

        var canManage = await _authorization.HasRoleAsync(AccessRole.Owner, endpointId);
        var rules = await _store.ListAlertRulesByEndpoint(endpointId);
        var evaluator = await _store.GetAlertRuleEvaluatorStatus();
        return new OkObjectResult(new Api.AlertRuleList
        {
            Rules = rules.Select(rule => ToModel(rule, canManage)).ToList(),
            EvaluatorLastCompletedAtUtc = evaluator.LastCompletedAtUtc,
            MailEnabled = _delivery.MailEnabled,
            WebhookEnabled = _delivery.WebhookEnabled,
            CanManage = canManage,
            AvailableKinds = _editor.AvailableKinds().ToList(),
            ClassificationAvailable = _editor.ClassificationAvailable,
            Categories = _editor.Categories.ToList(),
        });
    }

    /// <inheritdoc />
    public async Task<ActionResult<Api.AlertRulePreview>> PostEndpointAlertRulePreviewAsync(Api.AlertRulePreviewRequest body, string endpointId)
    {
        if (!EndpointVerificationService.EndpointExists(_platform, endpointId))
            return new NotFoundObjectResult("Endpoint not found");
        if (!await _authorization.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();
        if (_store is null || _events is null)
            return NotImplemented();

        var errors = new List<string>();
        if (body?.Condition is null)
            errors.Add("condition is required.");
        else
            _editor.ValidateCondition(body.Condition, errors);
        if (body?.FireAfterMinutes is < 0 or > 60)
            errors.Add("fireAfterMinutes must be 0 to 60.");
        if (body?.ResolveAfterMinutes is < 1 or > 60)
            errors.Add("resolveAfterMinutes must be 1 to 60.");
        if (errors.Count > 0)
            return BadRequest(errors.Distinct());

        var condition = AlertRuleEditor.ToCondition(body!.Condition!);
        if (AlertRuleEditor.RequiresPiiReader(condition)
            && !await ErrorTextSearchPolicy.IsAllowedAsync(_authorization, condition.ErrorTextContains))
        {
            await _audit.LogAuditAsync(MessageAuditType.SearchEvents, _context, accessDenied: true,
                data: AlertRuleEditor.SerializeErrorTextRefusalAudit(condition.ErrorTextContains!, EndpointAlertSubscriptionRules.UiChannel, action: "alertRulePreview"),
                endpointId: endpointId);
            return ErrorTextRefused();
        }

        var previewer = new AlertRulePreviewer(new AlertRuleConditionReader(_events, _signals, _classifications));
        var result = await previewer.PreviewAsync(
            endpointId, condition, body.FireAfterMinutes, body.ResolveAfterMinutes, _time.GetUtcNow().UtcDateTime, _context.RequestAborted);
        return new OkObjectResult(new Api.AlertRulePreview
        {
            ValueNow = result.ValueNow,
            HoldsNow = result.HoldsNow,
            NowUnavailableReason = result.NowUnavailableReason,
            ReplayUnsupportedReason = result.ReplayUnsupportedReason,
            Replay = result.Replay is not { } replay ? null : new Api.AlertRuleReplay
            {
                FromUtc = replay.FromUtc,
                ToUtc = replay.ToUtc,
                Series = replay.Series.Select(p => new Api.AlertRulePreviewPoint { AtUtc = p.AtUtc, Value = p.Value }).ToList(),
                Periods = replay.Periods.Select(p => new Api.AlertRulePreviewPeriod { FromUtc = p.FromUtc, ToUtc = p.ToUtc }).ToList(),
            },
        });
    }

    /// <inheritdoc />
    public async Task<ActionResult<Api.AlertRuleSaved>> PostEndpointAlertRuleAsync(Api.AlertRuleRequest body, string endpointId)
    {
        if (!EndpointVerificationService.EndpointExists(_platform, endpointId))
            return new NotFoundObjectResult("Endpoint not found");
        if (!await _authorization.HasRoleAsync(AccessRole.Owner, endpointId))
        {
            await _audit.LogAuditAsync(MessageAuditType.AlertRuleCreated, _context, accessDenied: true,
                data: JsonConvert.SerializeObject(new { name = body?.Name }), endpointId: endpointId);
            return new ForbidResult();
        }

        if (_store is null)
            return NotImplemented();

        var errors = _editor.Validate(body);
        if (errors.Count > 0)
            return BadRequest(errors);

        var input = AlertRuleEditor.FromApi(body);
        var normalizedCondition = AlertRuleEditor.ToCondition(input.Condition!);
        if (AlertRuleEditor.RequiresPiiReader(normalizedCondition)
            && !await ErrorTextSearchPolicy.IsAllowedAsync(_authorization, normalizedCondition.ErrorTextContains))
        {
            await _audit.LogAuditAsync(MessageAuditType.AlertRuleCreated, _context, accessDenied: true,
                data: AlertRuleEditor.SerializeErrorTextRefusalAudit(normalizedCondition.ErrorTextContains!, EndpointAlertSubscriptionRules.UiChannel, name: body.Name?.Trim()),
                endpointId: endpointId);
            return ErrorTextRefused();
        }

        var existing = await _store.ListAlertRulesByEndpoint(endpointId);
        if (existing.Count >= MaxRulesPerEndpoint)
            return BadRequest([$"An endpoint can have at most {MaxRulesPerEndpoint} alert rules."]);

        var now = _time.GetUtcNow().UtcDateTime;
        var rule = AlertRuleEditor.BuildNewRule(endpointId, input, CurrentUser(), now);

        try
        {
            await _audit.LogRequiredAuditAsync(
                MessageAuditType.AlertRuleCreated,
                _context,
                data: AlertRuleEditor.SerializeCreateOrDeleteAudit(rule, EndpointAlertSubscriptionRules.UiChannel),
                endpointId: endpointId);
        }
        catch (AuditUnavailableException)
        {
            return AuditUnavailable();
        }

        var saved = await _store.TrySaveAlertRuleDefinition(rule, expectedVersion: null);
        if (saved is null)
            return Problem(StatusCodes.Status409Conflict, "Conflict", ["A rule with this id already exists. Try again."]);

        return new OkObjectResult(new Api.AlertRuleSaved
        {
            Rule = ToModel(saved, canManage: true),
            Secrets = Secrets(saved, saved.Targets),
        });
    }

    /// <inheritdoc />
    public async Task<ActionResult<Api.AlertRuleSaved>> PutEndpointAlertRuleAsync(Api.AlertRuleRequest body, string endpointId, string ruleId)
    {
        if (!EndpointVerificationService.EndpointExists(_platform, endpointId))
            return new NotFoundObjectResult("Endpoint not found");
        if (!await _authorization.HasRoleAsync(AccessRole.Owner, endpointId))
        {
            await _audit.LogAuditAsync(MessageAuditType.AlertRuleUpdated, _context, accessDenied: true,
                data: JsonConvert.SerializeObject(new { ruleId }), endpointId: endpointId);
            return new ForbidResult();
        }

        if (_store is null)
            return NotImplemented();

        var errors = _editor.Validate(body);
        if (errors.Count > 0)
            return BadRequest(errors);

        var input = AlertRuleEditor.FromApi(body);
        var candidateCondition = AlertRuleEditor.ToCondition(input.Condition!);
        string? lastAuditedBefore = null;

        // The evaluator may save the rule's state between this read and the write; read again and
        // retry rather than fail the edit.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var current = await _store.GetAlertRule(endpointId, ruleId);
            if (current is null)
                return new NotFoundObjectResult("Alert rule not found on this endpoint");

            if (AlertRuleEditor.RequiresPiiReader(candidateCondition, current.Condition)
                && !await ErrorTextSearchPolicy.IsAllowedAsync(_authorization, candidateCondition.ErrorTextContains))
            {
                await _audit.LogAuditAsync(MessageAuditType.AlertRuleUpdated, _context, accessDenied: true,
                    data: AlertRuleEditor.SerializeErrorTextRefusalAudit(candidateCondition.ErrorTextContains!, EndpointAlertSubscriptionRules.UiChannel, ruleId: ruleId),
                    endpointId: endpointId);
                return ErrorTextRefused();
            }

            var now = _time.GetUtcNow().UtcDateTime;
            var updated = AlertRuleEditor.ApplyUpdate(current, input, CurrentUser(), now);

            var beforeJson = JsonConvert.SerializeObject(AlertRuleEditor.AuditView(current));
            if (!string.Equals(lastAuditedBefore, beforeJson, StringComparison.Ordinal))
            {
                try
                {
                    await _audit.LogRequiredAuditAsync(
                        MessageAuditType.AlertRuleUpdated,
                        _context,
                        data: AlertRuleEditor.SerializeUpdateAudit(current, updated, EndpointAlertSubscriptionRules.UiChannel),
                        endpointId: endpointId);
                }
                catch (AuditUnavailableException)
                {
                    return AuditUnavailable();
                }

                lastAuditedBefore = beforeJson;
            }

            var saved = await _store.TrySaveAlertRuleDefinition(updated, current.Version);
            if (saved is null)
                continue;

            var newTargets = saved.Targets.Where(t => current.Targets.All(old => old.TargetId != t.TargetId)).ToList();
            return new OkObjectResult(new Api.AlertRuleSaved
            {
                Rule = ToModel(saved, canManage: true),
                Secrets = Secrets(saved, newTargets),
            });
        }

        return Problem(StatusCodes.Status409Conflict, "Conflict", ["The rule kept changing while it was being saved. Try again."]);
    }

    /// <inheritdoc />
    public async Task<IActionResult> DeleteEndpointAlertRuleAsync(string endpointId, string ruleId)
    {
        if (!EndpointVerificationService.EndpointExists(_platform, endpointId))
            return new NotFoundObjectResult("Endpoint not found");
        if (!await _authorization.HasRoleAsync(AccessRole.Owner, endpointId))
        {
            await _audit.LogAuditAsync(MessageAuditType.AlertRuleDeleted, _context, accessDenied: true,
                data: JsonConvert.SerializeObject(new { ruleId }), endpointId: endpointId);
            return new ForbidResult();
        }

        if (_store is null)
            return NotImplemented();

        string? lastAuditedView = null;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var current = await _store.GetAlertRule(endpointId, ruleId);
            if (current is null)
                return new NotFoundObjectResult("Alert rule not found on this endpoint");

            var currentView = JsonConvert.SerializeObject(AlertRuleEditor.AuditView(current));
            if (!string.Equals(lastAuditedView, currentView, StringComparison.Ordinal))
            {
                try
                {
                    await _audit.LogRequiredAuditAsync(
                        MessageAuditType.AlertRuleDeleted,
                        _context,
                        data: AlertRuleEditor.SerializeCreateOrDeleteAudit(current, EndpointAlertSubscriptionRules.UiChannel),
                        endpointId: endpointId);
                }
                catch (AuditUnavailableException)
                {
                    return AuditUnavailable();
                }

                lastAuditedView = currentView;
            }

            if (!await _store.DeleteAlertRule(endpointId, ruleId, current.Version))
                continue;

            if (current.State.Status == AlertRuleStatus.Firing)
                await _editor.NotifyDeletedAsync(current, _context.RequestAborted);
            return new NoContentResult();
        }

        return Problem(StatusCodes.Status409Conflict, "Conflict", ["The rule kept changing while it was being deleted. Try again."]);
    }

    /// <inheritdoc />
    public async Task<ActionResult<IEnumerable<string>>> GetAlertRulesFiringAsync()
    {
        if (_store is null)
            return new OkObjectResult(Array.Empty<string>());

        var readable = new List<string>();
        foreach (var endpointId in await _store.ListEndpointsWithFiringAlertRules())
        {
            if (await _authorization.HasRoleAsync(AccessRole.Reader, endpointId))
                readable.Add(endpointId);
        }

        return new OkObjectResult(readable);
    }

    private List<Api.AlertRuleSecret> Secrets(AlertRule rule, IEnumerable<AlertRuleTarget> targets)
    {
        var signingKey = _configuration[AlertWebhookOptions.SectionName + ":SigningKey"];
        if (string.IsNullOrWhiteSpace(signingKey))
            return [];

        return targets
            .Where(t => t.Type == AlertRuleTargetType.Webhook)
            .Select(t => new Api.AlertRuleSecret
            {
                TargetId = t.TargetId,
                SigningSecret = EndpointAlertWebhook.DeriveRuleTargetSigningSecret(signingKey, rule.RuleId, t.TargetId),
            })
            .ToList();
    }

    private static Api.AlertRuleModel ToModel(AlertRule rule, bool canManage) => new()
    {
        Id = rule.RuleId,
        EndpointId = rule.EndpointId,
        Name = rule.Name,
        Enabled = rule.Enabled,
        Condition = new Api.AlertRuleCondition
        {
            Kind = rule.Condition.Kind,
            EventTypes = rule.Condition.EventTypes.ToList(),
            Statuses = rule.Condition.Statuses.ToList(),
            ErrorTextContains = rule.Condition.ErrorTextContains,
            Categories = rule.Condition.Categories.ToList(),
            Threshold = rule.Condition.Threshold,
            WindowMinutes = rule.Condition.WindowMinutes,
            Minutes = rule.Condition.Minutes,
            DeferredThreshold = rule.Condition.DeferredThreshold,
        },
        FireAfterMinutes = rule.FireAfterMinutes,
        ResolveAfterMinutes = rule.ResolveAfterMinutes,
        // Readers see how many targets there are and of which kind; where notices go is for
        // Owners, as with subscriptions.
        Targets = rule.Targets.Select(t => new Api.AlertRuleTargetModel
        {
            Id = t.TargetId,
            Type = t.Type == AlertRuleTargetType.Webhook ? "webhook" : "mail",
            Address = canManage ? t.Address : null,
            Url = canManage ? t.Url : null,
        }).ToList(),
        State = new Api.AlertRuleStateModel
        {
            Status = rule.State.Status.ToString(),
            SinceUtc = rule.State.SinceUtc,
            LastValue = rule.State.LastValue,
            ConditionTrueSinceUtc = rule.State.ConditionTrueSinceUtc,
            ConditionFalseSinceUtc = rule.State.ConditionFalseSinceUtc,
            PendingNotices = rule.State.PendingNotices.Count,
            Transitions = rule.State.Transitions.Select(t => new Api.AlertRuleTransitionModel
            {
                Seq = t.Seq,
                Status = t.Status.ToString(),
                AtUtc = t.AtUtc,
                Value = t.Value,
                Reason = t.Reason,
            }).ToList(),
        },
        CreatedBy = rule.CreatedBy,
        CreatedAtUtc = rule.CreatedAtUtc,
        UpdatedBy = rule.UpdatedBy,
        UpdatedAtUtc = rule.UpdatedAtUtc,
    };

    private string CurrentUser()
    {
        var name = _context.User.Identity?.Name;
        return string.IsNullOrWhiteSpace(name) ? _authorization.GetCurrentUserName() ?? "unknown" : name;
    }

    private static ObjectResult BadRequest(IEnumerable<string> errors)
        => Problem(StatusCodes.Status400BadRequest, "Invalid", errors);

    private static ObjectResult Problem(int status, string code, IEnumerable<string> errors)
        => new(new Api.ProblemDetails { Code = code, Errors = errors.ToList() }) { StatusCode = status };

    private static ObjectResult NotImplemented()
        => Problem(StatusCodes.Status501NotImplemented, "Unavailable", ["The storage provider cannot store alert rules."]);

    private static ObjectResult ErrorTextRefused()
        => new(new Api.ProblemDetails
        {
            Code = ErrorTextSearchPolicy.RefusalCode,
            Detail = ErrorTextSearchPolicy.AlertRuleRefusalDetail,
        })
        { StatusCode = StatusCodes.Status403Forbidden };

    private static ObjectResult AuditUnavailable()
        => Problem(StatusCodes.Status503ServiceUnavailable, "Unavailable", [AuditUnavailableMessage]);
}
