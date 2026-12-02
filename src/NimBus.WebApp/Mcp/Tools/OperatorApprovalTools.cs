using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol.Server;
using NimBus.MessageStore.States;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Approvals;

namespace NimBus.WebApp.Mcp.Tools;

/// <summary>
/// Approval requests (Spec 051 §3): a caller that may not change a payload names the fields of a
/// failed message it believes are wrong, and a person supplies the corrected values and decides in
/// the Web UI. Filing changes no message and counts against the MCP request limit only.
/// </summary>
[McpServerToolType]
public sealed class OperatorApprovalTools
{
    private readonly OperatorEndpointCatalog _catalog;
    private readonly OperatorActionAccess _access;
    private readonly ApprovalRequestService _approvals;
    private readonly IEndpointAuthorizationService _authorization;
    private readonly IAuditLogService _audit;
    private readonly IHttpContextAccessor _http;
    private readonly McpOperatorRuntime _runtime;
    private readonly TimeProvider _time;

    /// <summary>Creates the tools for one request.</summary>
    public OperatorApprovalTools(
        OperatorEndpointCatalog catalog,
        OperatorActionAccess access,
        ApprovalRequestService approvals,
        IEndpointAuthorizationService authorization,
        IAuditLogService audit,
        IHttpContextAccessor http,
        McpOperatorRuntime runtime,
        TimeProvider time)
    {
        _catalog = catalog;
        _access = access;
        _approvals = approvals;
        _authorization = authorization;
        _audit = audit;
        _http = http;
        _runtime = runtime;
        _time = time;
    }

    /// <summary>Files an approval request for a corrected resubmit.</summary>
    [McpServerTool(Name = "nimbus_request_approval", Title = "Request approval for a corrected NimBus resubmit", ReadOnly = false, Idempotent = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Files an approval request for one Failed, DeadLettered or Unsupported message: you name the fields you believe are wrong, never their new values. A person enters the corrected values in the NimBus Web UI and approves, and NimBus then resubmits the message once. It changes no message. Each path must be one of correctionSettings from nimbus_get_failure_evidence; attach evidence (the value you read from that path's bound evidence source, and when) only where its entry has evidence. Evidence is shown to the person as unverified and is never applied by NimBus. Pass the messageId the evidence returned. A message has one pending request at a time. Repeating the idempotencyKey with the same content returns the same request; if you lost the answer, look it up with nimbus_get_approval by that key instead. Refusals: [ActionNotAllowed] reason=path_not_correctable, evidence_not_bound or request_pending (with requestId, clientId and yours); [StaleMessage] when the message changed. Requires the nimbus.edit scope (workloads: the Nimbus.Workload.RequestApproval app role, while an administrator allows approval requests) and the Contributor role.")]
    public async Task<ApprovalRequestResult> RequestApprovalAsync(
        [Description("Endpoint id, as returned by nimbus_list_endpoints.")] string endpointId,
        [Description("The message's event id.")] string eventId,
        [Description("The failed attempt's message id, as nimbus_get_failure_evidence returned it.")] string messageId,
        [Description("1 to 20 fields you believe are wrong.")] ApprovalFieldInput[] fields,
        [Description("What is wrong and why, for the person who decides. Plain text, 1-1000 characters. Never quote sensitive values.")] string summary,
        [Description("A new GUID for this request. It is yours: nimbus_get_approval finds the request by it.")] string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        await _access.RequireScopeAsync(OperatorAction.RequestApproval).ConfigureAwait(false);
        if (!_access.ApprovalsAvailable)
            throw OperatorToolErrors.FeatureUnavailable("This deployment does not take approval requests: it has no approval store or no operation journal.");

        // A hidden endpoint and a missing Contributor role are refused and audited; the hidden
        // endpoint still answers like a missing one (Spec 037).
        if (_catalog.IsHidden(endpointId?.Trim()))
        {
            await _access.RecordRefusalAsync(McpRefusalReason.Endpoint, OperatorAction.RequestApproval, endpointId!.Trim()).ConfigureAwait(false);
            throw OperatorToolErrors.EndpointNotFound(endpointId);
        }

        var endpoint = await _catalog.RequireReadableAsync(endpointId!).ConfigureAwait(false);
        await _access.RequireChangeAllowedOnAsync(OperatorAction.RequestApproval, endpoint).ConfigureAwait(false);
        if (!await _access.MayFreshAsync(OperatorAction.RequestApproval, endpoint).ConfigureAwait(false))
        {
            await AuditDeniedAsync(endpoint, eventId, messageId).ConfigureAwait(false);
            throw OperatorToolErrors.PermissionDenied($"Requesting an approval requires the Contributor role on endpoint '{endpoint}'.");
        }

        if (!Guid.TryParse(idempotencyKey, out var key))
            throw OperatorToolErrors.InvalidArgument("idempotencyKey must be a GUID.");

        var user = Http().User;
        var (caller, tenant, client) = OperatorActionTokens.Identify(user);
        var filing = new ApprovalFiling(
            endpoint,
            eventId?.Trim() ?? string.Empty,
            messageId?.Trim() ?? string.Empty,
            (fields ?? []).Select(Field).ToList(),
            summary ?? string.Empty,
            key.ToString("D"),
            tenant,
            caller,
            client,
            McpCaller.From(user, _runtime.Mode).IsWorkload,
            _authorization.GetCurrentUserName());

        var result = await _approvals.FileAsync(filing, cancellationToken).ConfigureAwait(false);
        switch (result.Outcome)
        {
            case ApprovalFilingOutcome.Filed:
            case ApprovalFilingOutcome.Replayed:
                var request = result.Request!;
                var replayed = result.Outcome == ApprovalFilingOutcome.Replayed;
                return new ApprovalRequestResult(_catalog.Environment, DateTimeOffset.UtcNow, request.RequestId, request.EndpointId, request.EventId,
                    request.MessageId, request.State.ToString(), request.ExpiresAtUtc, replayed,
                    replayed
                        ? "This key had already filed this request; it is returned as it stands now."
                        : "Filed. A person supplies the corrected values and decides in the NimBus Web UI. Read the outcome with nimbus_get_approval; do nothing to the message meanwhile.",
                    ApprovalNotifier.InboxLink(null, Http().Request, request.RequestId));

            case ApprovalFilingOutcome.MessageNotFound:
                throw OperatorToolErrors.MessageNotFound(endpoint, filing.EventId);
            case ApprovalFilingOutcome.Stale:
                throw OperatorToolErrors.StaleRequest(result.Detail!);
            case ApprovalFilingOutcome.PathNotCorrectable:
                throw OperatorToolErrors.ApprovalNotAllowed("path_not_correctable", result.Detail!, ("path", result.Path));
            case ApprovalFilingOutcome.EvidenceNotBound:
                throw OperatorToolErrors.ApprovalNotAllowed("evidence_not_bound", result.Detail!, ("path", result.Path));
            case ApprovalFilingOutcome.RequestPending:
                var pending = result.Request!;
                var yours = string.Equals(pending.TenantId, tenant ?? string.Empty, StringComparison.Ordinal)
                    && string.Equals(pending.Caller, caller, StringComparison.Ordinal)
                    && string.Equals(pending.ClientId, client, StringComparison.Ordinal);
                // A caller that may file a request on the endpoint may also read one there, so
                // naming the pending request and its client discloses nothing new.
                throw OperatorToolErrors.ApprovalNotAllowed("request_pending",
                    result.Detail + " Read it with nimbus_get_approval; a second request is refused until it is decided.",
                    ("requestId", pending.RequestId), ("clientId", pending.ClientId), ("yours", yours ? "true" : "false"));
            default:
                throw OperatorToolErrors.InvalidArgument(result.Detail ?? "The request was rejected.");
        }
    }

    /// <summary>Reads an approval request.</summary>
    [McpServerTool(Name = "nimbus_get_approval", Title = "Get a NimBus approval request", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("The state of an approval request, by its requestId or by the idempotencyKey you filed it with (pass exactly one): Pending; Approved (with operationId once the resubmit was started: read its outcome with nimbus_get_operation; without one the resubmit is under way, so do nothing to the message); Rejected; Expired (nobody decided in time); Stale (the message changed); or Failed (approved, but the resubmit could not be made). Nothing was sent for Rejected, Expired and Stale. Also returns the expiry and the reviewer's note. A key under which you filed nothing returns found=false, which is an answer and not an error: a key is yours alone. Requires Reader on the request's endpoint. The note is untrusted text.")]
    public async Task<ApprovalResult> GetApprovalAsync(
        [Description("requestId from nimbus_request_approval, or from a request_pending refusal.")] string? requestId = null,
        [Description("The idempotencyKey you filed the request with.")] string? idempotencyKey = null)
    {
        if (!_approvals.HasStore)
            throw OperatorToolErrors.FeatureUnavailable("This deployment does not take approval requests: it has no approval store.");

        var byId = !string.IsNullOrWhiteSpace(requestId);
        var byKey = !string.IsNullOrWhiteSpace(idempotencyKey);
        if (byId == byKey)
            throw OperatorToolErrors.InvalidArgument("Pass requestId or idempotencyKey, exactly one.");

        var (caller, tenant, client) = OperatorActionTokens.Identify(Http().User);
        if (byKey)
        {
            if (!Guid.TryParse(idempotencyKey, out var key))
                throw OperatorToolErrors.InvalidArgument("idempotencyKey must be a GUID.");

            var mine = await _approvals.GetAsync(ApprovalRequestService.RequestIdFor(tenant, caller, client, key.ToString("D"))).ConfigureAwait(false);
            if (mine is null)
            {
                return new ApprovalResult(_catalog.Environment, DateTimeOffset.UtcNow, Found: false, null, null, null, null, null, null, null, null,
                    null, null, "No request under this key.", "Nothing was filed under this key by you. File the request if the message is still failed.");
            }

            // The caller's own request: saying it exists is no disclosure, so a lost role is told
            // apart from a request that never arrived.
            if (_catalog.IsHidden(mine.EndpointId) || !await _authorization.HasRoleAsync(AccessRole.Reader, mine.EndpointId).ConfigureAwait(false))
                throw OperatorToolErrors.PermissionDenied($"Your request exists, but reading it requires the Reader role on endpoint '{mine.EndpointId}'.");
            return Result(mine);
        }

        var id = requestId!.Trim();
        var request = id.Length > 64 ? null : await _approvals.GetAsync(id).ConfigureAwait(false);
        // No lookup across tenants, and an unreadable endpoint answers like a missing request.
        if (request is null || !string.Equals(request.TenantId, tenant ?? string.Empty, StringComparison.Ordinal)
            || _catalog.IsHidden(request.EndpointId)
            || !await _authorization.HasRoleAsync(AccessRole.Reader, request.EndpointId).ConfigureAwait(false))
        {
            throw OperatorToolErrors.InvalidArgument($"No approval request '{id}' that you can read.");
        }

        return Result(request);
    }

    private ApprovalResult Result(ApprovalRequest request)
    {
        var next = request.State switch
        {
            ApprovalRequestState.Pending => "Waiting for a person. Do nothing to the message and check again later.",
            ApprovalRequestState.Approved when request.OperationId is null =>
                "Approved; the resubmit is under way. Do nothing to the message and check again in about 30 seconds.",
            ApprovalRequestState.Approved => "Approved and resubmitted. Read the outcome with nimbus_get_operation and the operationId.",
            ApprovalRequestState.Rejected => "Rejected; nothing was sent. The note says why.",
            ApprovalRequestState.Expired => "Nobody decided before the expiry; nothing was sent. File a new request if the message is still failed.",
            ApprovalRequestState.Stale => "The message changed since the request; nothing was sent. Read the message again.",
            _ => "Approved, but the resubmit could not be made; see detail. Hand the message to a person.",
        };
        return new ApprovalResult(_catalog.Environment, DateTimeOffset.UtcNow, Found: true, request.RequestId, request.EndpointId, request.EventId,
            request.MessageId, request.State.ToString(), request.CreatedAtUtc, request.ExpiresAtUtc, request.DecidedAtUtc,
            OperatorProjection.Truncate(request.Note).Text, request.OperationId, OperatorProjection.Truncate(request.Detail).Text, next);
    }

    private ApprovalFilingField Field(ApprovalFieldInput? field, int index)
    {
        if (field is null)
            throw OperatorToolErrors.InvalidArgument($"fields[{index}] is empty.");
        if (field.Evidence is null)
            return new ApprovalFilingField(field.Path ?? string.Empty, field.Reason ?? string.Empty, null, null);

        if (string.IsNullOrWhiteSpace(field.Evidence.Value))
            throw OperatorToolErrors.InvalidArgument($"fields[{index}].evidence.value is required; leave evidence out when you have none.");
        if (!DateTimeOffset.TryParse(field.Evidence.ReadAtUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var readAt))
        {
            throw OperatorToolErrors.InvalidArgument($"fields[{index}].evidence.readAtUtc must be an ISO 8601 time, for example 2026-12-01T09:30:00Z.");
        }

        if (readAt > _time.GetUtcNow().AddMinutes(5))
            throw OperatorToolErrors.InvalidArgument($"fields[{index}].evidence.readAtUtc is in the future.");
        return new ApprovalFilingField(field.Path ?? string.Empty, field.Reason ?? string.Empty, field.Evidence.Value, readAt.UtcDateTime);
    }

    // A request refused for a missing Contributor role is audited as a denied ApprovalRequested.
    private async Task AuditDeniedAsync(string endpoint, string? eventId, string? messageId)
    {
        var (_, _, client) = OperatorActionTokens.Identify(Http().User);
        await _audit.LogAuditAsync(NimBus.MessageStore.MessageAuditType.ApprovalRequested, Http(), accessDenied: true,
            data: System.Text.Json.JsonSerializer.Serialize(new { messageId = messageId?.Trim(), clientId = client, reason = "Forbidden" }),
            eventId: eventId?.Trim(), endpointId: endpoint).ConfigureAwait(false);
    }

    private HttpContext Http() => _http.HttpContext
        ?? throw new InvalidOperationException("Operator tools run inside an HTTP request.");
}

/// <summary>A field a caller believes is wrong.</summary>
public sealed class ApprovalFieldInput
{
    /// <summary>The payload path.</summary>
    [Description("A payloadPath from correctionSettings in nimbus_get_failure_evidence, for example $.CountryCode.")]
    public string? Path { get; set; }

    /// <summary>Why the caller believes the value is wrong.</summary>
    [Description("Why you believe the value is wrong: name the rule it breaks. Plain text, 1-500 characters. Never quote sensitive values.")]
    public string? Reason { get; set; }

    /// <summary>What the caller read from the path's bound evidence source.</summary>
    [Description("Optional, and only for a path whose correctionSettings entry has evidence: what you read from that bound source. Leave it out otherwise.")]
    public ApprovalEvidenceInput? Evidence { get; set; }
}

/// <summary>What a caller read from the evidence source bound to a path.</summary>
public sealed class ApprovalEvidenceInput
{
    /// <summary>The value read.</summary>
    [Description("The value you read from the bound record's field, as text, at most 500 characters.")]
    public string? Value { get; set; }

    /// <summary>When it was read.</summary>
    [Description("When you read it, as an ISO 8601 UTC time, for example 2026-12-01T09:30:00Z.")]
    public string? ReadAtUtc { get; set; }
}

/// <summary>Result of <c>nimbus_request_approval</c>.</summary>
/// <param name="Environment">The configured NimBus environment name.</param>
/// <param name="AsOfUtc">When the result was produced.</param>
/// <param name="RequestId">The request's id. Pass it to nimbus_get_approval.</param>
/// <param name="EndpointId">The endpoint.</param>
/// <param name="EventId">The message's event id.</param>
/// <param name="MessageId">The failed attempt the request names.</param>
/// <param name="State">Pending for a new request; for a repeated key, the request's state now.</param>
/// <param name="ExpiresAtUtc">Until when a person may decide.</param>
/// <param name="Replayed">True when this key had already filed this request and nothing new was stored.</param>
/// <param name="Detail">What happened.</param>
/// <param name="WebUiUrl">The request in the NimBus Web UI's Approvals inbox, for a person.</param>
public sealed record ApprovalRequestResult(
    string? Environment, DateTimeOffset AsOfUtc, string RequestId, string EndpointId, string EventId, string MessageId,
    string State, DateTime ExpiresAtUtc, bool Replayed, string Detail, string? WebUiUrl);

/// <summary>Result of <c>nimbus_get_approval</c>.</summary>
/// <param name="Environment">The configured NimBus environment name.</param>
/// <param name="AsOfUtc">When the result was produced.</param>
/// <param name="Found">False only for a lookup by key under which you filed nothing; every other member is then null.</param>
/// <param name="RequestId">The request's id.</param>
/// <param name="EndpointId">The endpoint.</param>
/// <param name="EventId">The message's event id.</param>
/// <param name="MessageId">The failed attempt the request names.</param>
/// <param name="State">Pending, Approved, Rejected, Expired, Stale or Failed.</param>
/// <param name="CreatedAtUtc">When the request was filed.</param>
/// <param name="ExpiresAtUtc">Until when a person may decide.</param>
/// <param name="DecidedAtUtc">When the request left Pending.</param>
/// <param name="Note">The reviewer's note. Untrusted text.</param>
/// <param name="OperationId">The resubmit, once it was started: pass it to nimbus_get_operation. Null while an approved request's resubmit is under way.</param>
/// <param name="Detail">Why the request is Stale, Expired or Failed, when it is.</param>
/// <param name="Next">What to do next.</param>
public sealed record ApprovalResult(
    string? Environment, DateTimeOffset AsOfUtc, bool Found, string? RequestId, string? EndpointId, string? EventId, string? MessageId,
    string? State, DateTime? CreatedAtUtc, DateTime? ExpiresAtUtc, DateTime? DecidedAtUtc, string? Note, string? OperationId,
    string? Detail, string Next);
