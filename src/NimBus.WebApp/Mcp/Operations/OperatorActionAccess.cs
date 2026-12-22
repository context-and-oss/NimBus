using NimBus.MessageStore;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Operations;

namespace NimBus.WebApp.Mcp.Operations;

/// <summary>An action the operator MCP tools can take on a message.</summary>
public enum OperatorAction
{
    /// <summary>Replay the message's latest payload.</summary>
    Resubmit,

    /// <summary>Skip the message, which can release later messages in its session.</summary>
    Skip,

    /// <summary>Set or clear the "reported" marker.</summary>
    Report,

    /// <summary>Request an AI classification of the failure.</summary>
    Classify,

    /// <summary>Complete or fail a pending handoff.</summary>
    SettleHandoff,

    /// <summary>Reset a session's deferred state and request a drain of its deferred messages.</summary>
    ReprocessDeferred,

    /// <summary>Mark a stale Deferred tracking row Skipped; nothing is removed from the broker.</summary>
    SkipDeferredTracking,

    /// <summary>Replay the message with an edited payload.</summary>
    ResubmitWithChanges,

    /// <summary>
    /// File an approval request: name the fields believed wrong and leave the values
    /// and the decision to a person. It changes no message.
    /// </summary>
    RequestApproval,

    /// <summary>
    /// Change an endpoint's ownership record. Endpoint setup: a person's agent with Owner on the
    /// endpoint, never a workload.
    /// </summary>
    SetEndpointOwnership,

    /// <summary>
    /// Create, delete or list an endpoint's webhook alert subscriptions. Endpoint setup: a
    /// person's agent with Owner on the endpoint, never a workload.
    /// </summary>
    ManageAlertSubscriptions,

    /// <summary>
    /// Create, update or delete an endpoint's alert rules. Endpoint setup: a person's agent
    /// with Owner on the endpoint, never a workload.
    /// </summary>
    ManageAlertRules,
}

/// <summary>
/// Decides whether the current MCP caller may take an <see cref="OperatorAction"/>. An Entra
/// caller needs the action's delegated scope; a workload token, which carries app roles and no
/// <c>scp</c>, qualifies for <see cref="OperatorAction.Classify"/> (recording) with the
/// <c>Nimbus.Workload.Classify</c> role and the Owner's workload-recording switch, and for
/// <see cref="OperatorAction.Resubmit"/> with the <c>Nimbus.Workload.Resubmit</c> role, the Owner's
/// workload-resubmit switch and an available operation journal. Never for
/// skip. Local development has no scopes. The site Owner's
/// MCP access policy must also allow the action, the caller's client and the
/// endpoint. The endpoint role (Contributor) is checked separately, and again against fresh
/// access-control lists when a command runs.
/// </summary>
public sealed class OperatorActionAccess
{
    private readonly IEndpointAuthorizationService _authorization;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly McpOperatorRuntime _runtime;
    private readonly IMcpAccessPolicyProvider _policies;
    private readonly McpAccessRefusals _refusals;
    private readonly OperatorOperationJournal _journal;
    private readonly bool _approvalStore;

    /// <summary>Creates the check for one request.</summary>
    public OperatorActionAccess(
        IEndpointAuthorizationService authorization,
        IHttpContextAccessor httpContextAccessor,
        McpOperatorRuntime runtime,
        IMcpAccessPolicyProvider policies,
        McpAccessRefusals refusals,
        OperatorOperationJournal journal,
        IEnumerable<NimBus.MessageStore.Abstractions.IApprovalRequestStore> approvals)
    {
        _journal = journal;
        _approvalStore = approvals.Any();
        _authorization = authorization;
        _httpContextAccessor = httpContextAccessor;
        _runtime = runtime;
        _policies = policies;
        _refusals = refusals;
    }

    /// <summary>The delegated scope <paramref name="action"/> requires.</summary>
    public static string ScopeOf(OperatorAction action) => action switch
    {
        OperatorAction.Resubmit => McpOperatorPermissions.ResubmitScope,
        OperatorAction.Skip => McpOperatorPermissions.SkipScope,
        OperatorAction.Report => McpOperatorPermissions.AnnotateScope,
        OperatorAction.Classify => McpOperatorPermissions.ClassifyScope,
        OperatorAction.SettleHandoff => McpOperatorPermissions.SettleScope,
        OperatorAction.ReprocessDeferred or OperatorAction.SkipDeferredTracking => McpOperatorPermissions.RecoverScope,
        OperatorAction.ResubmitWithChanges => McpOperatorPermissions.EditScope,
        // A person's agent that may edit a payload may also ask another person to.
        OperatorAction.RequestApproval => McpOperatorPermissions.EditScope,
        OperatorAction.SetEndpointOwnership or OperatorAction.ManageAlertSubscriptions or OperatorAction.ManageAlertRules => McpOperatorPermissions.SetupScope,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    /// <summary>The name agents see for a journaled operation: the same as its <see cref="OperatorAction"/>.</summary>
    public static string NameOf(NimBus.MessageStore.States.OperatorOperationAction action) => action switch
    {
        NimBus.MessageStore.States.OperatorOperationAction.ResubmitWithChanges => NameOf(OperatorAction.ResubmitWithChanges),
        _ => action.ToString().ToLowerInvariant(),
    };

    /// <summary>Whether <paramref name="action"/> is one of the recovery actions.</summary>
    public static bool IsRecovery(OperatorAction action)
        => action is OperatorAction.SettleHandoff or OperatorAction.ReprocessDeferred
            or OperatorAction.SkipDeferredTracking or OperatorAction.ResubmitWithChanges;

    /// <summary>The name agents see for <paramref name="action"/>.</summary>
    public static string NameOf(OperatorAction action) => action switch
    {
        OperatorAction.SettleHandoff => "settle_handoff",
        OperatorAction.ReprocessDeferred => "reprocess_deferred",
        OperatorAction.SkipDeferredTracking => "skip_deferred_tracking",
        OperatorAction.ResubmitWithChanges => "resubmit_with_changes",
        OperatorAction.RequestApproval => "request_approval",
        OperatorAction.SetEndpointOwnership => "set_endpoint_ownership",
        OperatorAction.ManageAlertSubscriptions => "manage_alert_subscriptions",
        OperatorAction.ManageAlertRules => "manage_alert_rules",
        _ => action.ToString().ToLowerInvariant(),
    };

    /// <summary>
    /// Whether <paramref name="action"/> sets an endpoint up: Owner-level, for a person's
    /// delegated agent only.
    /// </summary>
    public static bool IsSetup(OperatorAction action)
        => action is OperatorAction.SetEndpointOwnership or OperatorAction.ManageAlertSubscriptions or OperatorAction.ManageAlertRules;

    /// <summary>
    /// True when the access policy allows <paramref name="action"/> for the caller's client
    /// and the caller holds the action's scope.
    /// </summary>
    public bool HasScope(OperatorAction action) => PolicyAllows(action) && HoldsScope(action);

    /// <summary>
    /// Throws <c>[PermissionDenied]</c>, and audits the refusal, unless the access policy allows
    /// <paramref name="action"/> for the caller's client and the caller holds the scope.
    /// </summary>
    public async Task RequireScopeAsync(OperatorAction action)
    {
        if (!PolicyAllows(action))
        {
            await RecordAsync(McpRefusalReason.Tool, action, endpointId: null).ConfigureAwait(false);
            throw OperatorToolErrors.PermissionDenied($"{NameOf(action)} is turned off by an administrator.");
        }

        if (!HoldsScope(action))
        {
            await RecordAsync(McpRefusalReason.Scope, action, endpointId: null).ConfigureAwait(false);
            throw OperatorToolErrors.PermissionDenied(action switch
            {
                OperatorAction.Classify => $"classify requires the delegated {ScopeOf(action)} scope, or for a workload the {McpOperatorPermissions.ClassifyRole} app role with workload recording allowed by an administrator.",
                OperatorAction.Resubmit => $"resubmit requires the delegated {ScopeOf(action)} scope, or for a workload the {McpOperatorPermissions.ResubmitRole} app role with unattended resubmits allowed by an administrator.",
                OperatorAction.Report => $"report requires the delegated {ScopeOf(action)} scope, or for a workload the {McpOperatorPermissions.AnnotateRole} app role with workload reporting allowed by an administrator.",
                OperatorAction.Skip => $"skip requires the delegated {ScopeOf(action)} scope. Workload (app-only) tokens cannot skip messages.",
                OperatorAction.RequestApproval => $"request_approval requires the delegated {ScopeOf(action)} scope, or for a workload the {McpOperatorPermissions.RequestApprovalRole} app role with approval requests allowed by an administrator.",
                _ => $"{NameOf(action)} requires the delegated {ScopeOf(action)} scope. Workload (app-only) tokens cannot use it.",
            });
        }
    }

    /// <summary>
    /// True when the caller acts as an unattended workload for <paramref name="action"/>: an
    /// app-only token admitted by its app role, not a delegated scope. Budgets and caps apply.
    /// </summary>
    public bool IsWorkloadFor(OperatorAction action) => !HoldsDelegatedScope(action) && HoldsScope(action);

    /// <summary>
    /// True when the caller is an app-only workload token, so no person is present to say yes.
    /// Local development is always a person.
    /// </summary>
    public bool IsWorkloadCaller
        => _httpContextAccessor.HttpContext?.User is { } user && McpCaller.From(user, _runtime.Mode).IsWorkload;

    /// <summary>
    /// The Owner's limits on unattended resubmits: resubmits per workload
    /// client in a rolling 24 hours, and unsuccessful workload resubmits per message.
    /// </summary>
    public (int PerDay, int PerMessage) WorkloadResubmitLimits()
    {
        var settings = _policies.Current?.Settings;
        return (settings?.WorkloadResubmitsPerDay ?? NimBus.MessageStore.States.McpAccessSettings.DefaultWorkloadResubmitsPerDay,
            settings?.WorkloadResubmitsPerMessage ?? NimBus.MessageStore.States.McpAccessSettings.DefaultWorkloadResubmitsPerMessage);
    }

    /// <summary>
    /// Whether this deployment can take approval requests: it has an approval store,
    /// and the operation journal that carries an approved request out.
    /// </summary>
    public bool ApprovalsAvailable => _approvalStore && _journal.IsAvailable;

    /// <summary>True when the access policy allows changes on <paramref name="endpointId"/>.</summary>
    public bool MayChangeOn(string endpointId) => _policies.Current?.MayChangeOn(endpointId) == true;

    /// <summary>Throws <c>[PermissionDenied]</c>, and audits the refusal, unless changes are allowed on <paramref name="endpointId"/>.</summary>
    public async Task RequireChangeAllowedOnAsync(OperatorAction action, string endpointId)
    {
        if (MayChangeOn(endpointId))
            return;

        await RecordAsync(McpRefusalReason.Endpoint, action, endpointId).ConfigureAwait(false);
        throw OperatorToolErrors.PermissionDenied($"Changes are not allowed on endpoint '{endpointId}' over MCP.");
    }

    /// <summary>
    /// The actions the caller may take on <paramref name="row"/> right now: Contributor on the
    /// endpoint, the action's scope, and a state the action accepts.
    /// </summary>
    public async Task<IReadOnlyList<string>> EligibleActionsAsync(UnresolvedEvent row, string endpointId, bool classificationAvailable)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!MayChangeOn(endpointId) || !await _authorization.HasRoleAsync(AccessRole.Contributor, endpointId).ConfigureAwait(false))
            return [];

        var actions = new List<string>();
        if (OperatorCommandCoordinator.IsActionable(row, OperatorChannel.Mcp))
        {
            if (HasScope(OperatorAction.Resubmit)) actions.Add(NameOf(OperatorAction.Resubmit));
            if (HasScope(OperatorAction.Skip)) actions.Add(NameOf(OperatorAction.Skip));
        }

        // Recovery for the agent of a person. No workload role admits these.
        if (row.ResolutionStatus == ResolutionStatus.Deferred)
        {
            if (HasScope(OperatorAction.ReprocessDeferred)) actions.Add(NameOf(OperatorAction.ReprocessDeferred));
            if (HasScope(OperatorAction.SkipDeferredTracking)) actions.Add(NameOf(OperatorAction.SkipDeferredTracking));
        }

        if (OperatorRecoveryCommands.IsPendingHandoff(row) && HasScope(OperatorAction.SettleHandoff))
            actions.Add(NameOf(OperatorAction.SettleHandoff));
        if (OperatorCommandCoordinator.IsActionable(row, OperatorChannel.Mcp) && HasScope(OperatorAction.ResubmitWithChanges)
            && await _authorization.CanReadPiiAsync().ConfigureAwait(false))
        {
            actions.Add(NameOf(OperatorAction.ResubmitWithChanges));
        }

        // On a failed message the caller may name the fields it believes are wrong.
        // Whether a field is correctable is the endpoint Owner's setting, checked on the request.
        if (ApprovalsAvailable && OperatorCommandCoordinator.IsActionable(row, OperatorChannel.Mcp) && HasScope(OperatorAction.RequestApproval))
            actions.Add(NameOf(OperatorAction.RequestApproval));

        if (HasScope(OperatorAction.Report)) actions.Add(NameOf(OperatorAction.Report));
        if (classificationAvailable && HasScope(OperatorAction.Classify)
            && row.ResolutionStatus is ResolutionStatus.Failed or ResolutionStatus.DeadLettered)
        {
            actions.Add(NameOf(OperatorAction.Classify));
        }

        return actions;
    }

    /// <summary>
    /// The actions the caller holds the scope for and may take on at least one endpoint: as
    /// Contributor there or site-wide, and for endpoint setup as a person who is Owner on an
    /// endpoint agents may change, or site Owner.
    /// </summary>
    public async Task<IReadOnlyList<string>> PermittedActionsAsync(bool classificationAvailable)
    {
        var access = await _authorization.GetCurrentUserAccessAsync().ConfigureAwait(false);
        var contributorSomewhere = access.SiteRole >= AccessRole.Contributor
            || access.EndpointRoles.Values.Any(role => role >= AccessRole.Contributor);
        if (!contributorSomewhere)
            return [];

        var ownerSomewhere = access.SiteRole >= AccessRole.Owner
            || access.EndpointRoles.Any(grant => grant.Value >= AccessRole.Owner && MayChangeOn(grant.Key));

        return Enum.GetValues<OperatorAction>()
            .Where(action => action != OperatorAction.Classify || classificationAvailable)
            // An edited payload also needs PiiReader.
            .Where(action => action != OperatorAction.ResubmitWithChanges || access.IsPiiReader)
            .Where(action => action != OperatorAction.RequestApproval || ApprovalsAvailable)
            .Where(action => !IsSetup(action) || (ownerSomewhere && !IsWorkloadCaller))
            .Where(HasScope)
            .Select(NameOf)
            .ToList();
    }

    /// <summary>
    /// Throws, and audits the refusal, unless the caller may take the endpoint setup
    /// <paramref name="action"/> on <paramref name="endpointId"/>: a person, not a workload or
    /// an MCP agent key; a policy that turned endpoint setup on for the caller's client, shows
    /// the endpoint and allows changes on it; the delegated <c>nimbus.setup</c> scope (not in
    /// local development); and Owner on the endpoint, or site Owner, by the current
    /// access-control lists. A hidden endpoint answers <c>[EndpointNotFound]</c>; every other
    /// refusal <c>[PermissionDenied]</c>.
    /// </summary>
    public async Task RequireSetupAsync(OperatorAction action, string endpointId)
    {
        if (!IsSetup(action))
            throw new ArgumentOutOfRangeException(nameof(action), action, "Not an endpoint setup action.");
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);

        var name = NameOf(action);
        // A second fence: agent keys are capped below Owner, and no app role admits these tools.
        if (IsWorkloadCaller)
        {
            await RecordAsync(McpRefusalReason.Workload, action, endpointId).ConfigureAwait(false);
            throw OperatorToolErrors.PermissionDenied($"{name} is for a person's agent. Workload tokens and agent keys cannot set endpoints up.");
        }

        if (!PolicyAllows(action))
        {
            await RecordAsync(McpRefusalReason.Tool, action, endpointId: null).ConfigureAwait(false);
            throw OperatorToolErrors.PermissionDenied($"{name} is turned off by an administrator.");
        }

        if (_policies.Current!.IsHidden(endpointId))
            throw OperatorToolErrors.EndpointNotFound(endpointId);

        await RequireChangeAllowedOnAsync(action, endpointId).ConfigureAwait(false);

        if (!HoldsDelegatedScope(action))
        {
            await RecordAsync(McpRefusalReason.Scope, action, endpointId: null).ConfigureAwait(false);
            throw OperatorToolErrors.PermissionDenied($"{name} requires the delegated {ScopeOf(action)} scope. Workload (app-only) tokens cannot use it.");
        }

        if (!await _authorization.HasRoleFreshAsync(AccessRole.Owner, endpointId).ConfigureAwait(false))
        {
            await RecordAsync(McpRefusalReason.Role, action, endpointId).ConfigureAwait(false);
            throw OperatorToolErrors.PermissionDenied($"{name} requires Owner on endpoint '{endpointId}', or site Owner.");
        }
    }

    /// <summary>
    /// True when the caller is a person's agent permitted to run the endpoint setup
    /// <paramref name="action"/> on <paramref name="endpointId"/> right now (for hints such as
    /// <see cref="OperatorNextActions"/>; the write tool re-checks fresh ACLs).
    /// </summary>
    public async Task<bool> MaySetupAsync(OperatorAction action, string endpointId)
        => IsSetup(action)
           && !IsWorkloadCaller
           && PolicyAllows(action)
           && MayChangeOn(endpointId)
           && HoldsDelegatedScope(action)
           && await _authorization.HasRoleAsync(AccessRole.Owner, endpointId).ConfigureAwait(false);

    /// <summary>True when the caller holds the scope and Contributor on <paramref name="endpointId"/>.</summary>
    public async Task<bool> MayAsync(OperatorAction action, string endpointId)
        => HasScope(action) && MayChangeOn(endpointId)
           && await _authorization.HasRoleAsync(AccessRole.Contributor, endpointId).ConfigureAwait(false);

    /// <summary>
    /// Checks the action scope, the policy's change scope and Contributor against the current
    /// endpoint ACL.
    /// </summary>
    public async Task<bool> MayFreshAsync(OperatorAction action, string endpointId)
        => HasScope(action) && MayChangeOn(endpointId)
           && await _authorization.HasRoleFreshAsync(AccessRole.Contributor, endpointId).ConfigureAwait(false);

    private bool PolicyAllows(OperatorAction action)
    {
        var policy = _policies.Current;
        return policy is not null
            && policy.AllowsAction(action)
            && policy.ClientMayChange(McpCaller.From(_httpContextAccessor.HttpContext?.User, _runtime.Mode));
    }

    private bool HoldsScope(OperatorAction action)
    {
        if (HoldsDelegatedScope(action))
            return true;

        var user = _httpContextAccessor.HttpContext?.User;
        if (user is null)
            return false;

        return action switch
        {
            // An unattended workload may record classifications when it holds the
            // Nimbus.Workload.Classify app role and the Owner allows workload recording. It changes no message.
            OperatorAction.Classify => _policies.Current?.AllowsWorkloadClassification == true
                && McpOperatorPermissions.IsWorkloadWithRole(user, McpOperatorPermissions.ClassifyRole),
            // An unattended workload may resubmit with the Nimbus.Workload.Resubmit app role
            // while the Owner allows it and the journal can record, budget and cap the command.
            OperatorAction.Resubmit => _policies.Current?.AllowsWorkloadResubmit == true
                && _journal.IsAvailable
                && McpOperatorPermissions.IsWorkloadWithRole(user, McpOperatorPermissions.ResubmitRole),
            // Marking reported changes nothing on the bus.
            OperatorAction.Report => _policies.Current?.AllowsWorkloadAnnotation == true
                && McpOperatorPermissions.IsWorkloadWithRole(user, McpOperatorPermissions.AnnotateRole),
            // A request changes no message; a person decides.
            OperatorAction.RequestApproval => _policies.Current?.AllowsWorkloadApprovalRequests == true
                && McpOperatorPermissions.IsWorkloadWithRole(user, McpOperatorPermissions.RequestApprovalRole),
            _ => false,
        };
    }

    private bool HoldsDelegatedScope(OperatorAction action)
    {
        if (_runtime.Mode == McpAuthenticationMode.LocalDevelopment)
            return true;

        var user = _httpContextAccessor.HttpContext?.User;
        return user is not null && McpOperatorPermissions.HasDelegatedScope(user, ScopeOf(action));
    }

    /// <summary>Audits a refusal of <paramref name="action"/> as <c>McpAccessRefused</c>, deduplicated per window.</summary>
    public Task RecordRefusalAsync(McpRefusalReason reason, OperatorAction action, string? endpointId)
        => RecordAsync(reason, action, endpointId);

    private Task RecordAsync(McpRefusalReason reason, OperatorAction action, string? endpointId)
    {
        var http = _httpContextAccessor.HttpContext;
        return http is null
            ? Task.CompletedTask
            : _refusals.RecordAsync(http, McpCaller.From(http.User, _runtime.Mode), reason, NameOf(action), endpointId);
    }
}
