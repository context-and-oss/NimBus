using Microsoft.AspNetCore.Mvc;
using NimBus.MessageStore;
using NimBus.MessageStore.States;
using NimBus.WebApp.Mcp;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Approvals;
using Api = NimBus.WebApp.ManagementApi;

namespace NimBus.WebApp.Controllers.ApiContract;

/// <summary>
/// The Approvals inbox: the approval requests on the endpoints a person may
/// act on, and their decisions. A request, with its evidence, is shown only to people who hold
/// Contributor on its endpoint, which is what resubmit with changes needs; to anyone else it
/// answers as if it did not exist. The role is checked against fresh access-control lists when a
/// person decides.
/// </summary>
public class ApprovalsImplementation : Api.IApprovalsApiController
{
    private const int ListLimit = 200;

    private readonly ApprovalRequestService _approvals;
    private readonly IEndpointAuthorizationService _authorization;
    private readonly IAuditLogService _audit;
    private readonly HttpContext _context;
    private readonly McpOperatorRuntime _mcpRuntime;
    private readonly IMcpAccessPolicyProvider? _mcpPolicies;

    /// <summary>Creates the implementation for one request.</summary>
    /// <param name="approvals">The approval requests.</param>
    /// <param name="authorization">The caller's endpoint roles.</param>
    /// <param name="audit">The audit log.</param>
    /// <param name="accessor">The current request.</param>
    /// <param name="mcpRuntime">Whether the deployment serves <c>/mcp</c>.</param>
    /// <param name="mcpPolicies">The site Owner's MCP access policy; none when the deployment doesn't serve <c>/mcp</c>.</param>
    public ApprovalsImplementation(
        ApprovalRequestService approvals,
        IEndpointAuthorizationService authorization,
        IAuditLogService audit,
        IHttpContextAccessor accessor,
        McpOperatorRuntime mcpRuntime,
        IEnumerable<IMcpAccessPolicyProvider> mcpPolicies)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(mcpRuntime);
        ArgumentNullException.ThrowIfNull(mcpPolicies);
        _approvals = approvals;
        _authorization = authorization;
        _audit = audit;
        _context = accessor.HttpContext!;
        _mcpRuntime = mcpRuntime;
        _mcpPolicies = mcpPolicies.FirstOrDefault();
    }

    // Approval requests are filed only over the operator MCP endpoint, so it is on when the
    // deployment serves /mcp and the site Owner's policy has it enabled.
    private async Task<bool> McpEnabledAsync()
    {
        if (_mcpRuntime.Mode == McpAuthenticationMode.Disabled || _mcpPolicies is null)
            return false;
        var policy = await _mcpPolicies.GetAsync();
        return policy?.Enabled == true;
    }

    /// <inheritdoc />
    public async Task<ActionResult<Api.ApprovalList>> GetApprovalsAsync(string state)
    {
        if (!_approvals.HasStore)
            return Unavailable();

        var filter = string.IsNullOrWhiteSpace(state) ? "pending" : state.Trim().ToLowerInvariant();
        if (filter is not ("pending" or "decided" or "all"))
            return new BadRequestObjectResult("state must be pending, decided or all.");

        // Only the endpoints the person may act on are read, so another endpoint's requests
        // never crowd theirs out of the listing.
        var endpoints = await ActableEndpointsAsync();
        // Pending requests oldest first, as they expire in that order; decided ones newest first.
        var pending = await MayActOnAsync(await _approvals.ListAsync([ApprovalRequestState.Pending], endpoints, ListLimit));
        var decided = filter == "pending" ? [] : await MayActOnAsync(await _approvals.ListDecidedAsync(endpoints, ListLimit));
        var listed = filter switch
        {
            "pending" => pending,
            "decided" => decided,
            _ => [.. pending, .. decided],
        };
        return new Api.ApprovalList
        {
            Items = listed.Select(Summary).ToList(),
            Pending = pending.Count,
            McpEnabled = await McpEnabledAsync(),
        };
    }

    /// <inheritdoc />
    public async Task<ActionResult<Api.ApprovalDetail>> GetApprovalAsync(string requestId)
    {
        if (!_approvals.HasStore)
            return Unavailable();

        var request = await _approvals.GetAsync(requestId);
        if (request is null || !await _authorization.HasRoleAsync(AccessRole.Contributor, request.EndpointId))
            return NotFound(requestId);
        return await DetailAsync(request);
    }

    /// <inheritdoc />
    public async Task<ActionResult<Api.ApprovalDetail>> PostApprovalApproveAsync(string requestId, Api.ApprovalDecision body)
    {
        var (request, refusal) = await RequireDeciderAsync(requestId, "Approved");
        if (request is null)
            return refusal!;
        if (body?.Note?.Length > ApprovalText.MaxNoteLength)
            return new BadRequestObjectResult($"The note is at most {ApprovalText.MaxNoteLength} characters.");

        var values = (body?.Values ?? [])
            .Where(v => v is not null)
            .Select(v => new ApprovalFieldValue { Path = v.Path ?? string.Empty, Value = v.Value ?? string.Empty })
            .ToList();
        return await ResultAsync(requestId, await _approvals.ApproveAsync(request.RequestId, values, body?.Note, Decider()));
    }

    /// <inheritdoc />
    public async Task<ActionResult<Api.ApprovalDetail>> PostApprovalRejectAsync(string requestId, Api.ApprovalRejection body)
    {
        var (request, refusal) = await RequireDeciderAsync(requestId, "Rejected");
        if (request is null)
            return refusal!;
        if (body?.Note?.Length > ApprovalText.MaxNoteLength)
            return new BadRequestObjectResult($"The note is at most {ApprovalText.MaxNoteLength} characters.");

        return await ResultAsync(requestId, await _approvals.RejectAsync(request.RequestId, body?.Note, Decider()));
    }

    // A decision needs what resubmit with changes needs on the endpoint today: Contributor,
    // checked now and against fresh access-control lists, not when the request was filed.
    private async Task<(ApprovalRequest? Request, ActionResult? Refusal)> RequireDeciderAsync(string requestId, string decision)
    {
        if (!_approvals.IsAvailable)
            return (null, Unavailable());

        var request = await _approvals.GetAsync(requestId);
        if (request is null || !await _authorization.HasRoleAsync(AccessRole.Contributor, request.EndpointId))
            return (null, NotFound(requestId));

        if (!await _authorization.HasRoleFreshAsync(AccessRole.Contributor, request.EndpointId))
        {
            await _audit.LogAuditAsync(MessageAuditType.ApprovalDecided, _context, accessDenied: true,
                data: System.Text.Json.JsonSerializer.Serialize(new { requestId = request.RequestId, outcome = decision }),
                eventId: request.EventId, endpointId: request.EndpointId, eventTypeId: request.EventTypeId);
            return (null, new ForbidResult());
        }

        return (request, null);
    }

    private async Task<ActionResult<Api.ApprovalDetail>> ResultAsync(string requestId, ApprovalDecisionResult result)
    {
        switch (result.Outcome)
        {
            case ApprovalDecisionOutcome.Decided:
                return await DetailAsync(result.Request!);
            case ApprovalDecisionOutcome.NotFound:
                return NotFound(requestId);
            case ApprovalDecisionOutcome.Invalid:
                return new BadRequestObjectResult(result.Detail);
            case ApprovalDecisionOutcome.Expired:
                return Conflict("Expired", "The request expired before it was decided. Nothing was sent.");
            case ApprovalDecisionOutcome.Stale:
                return Conflict("Stale", "The message changed since the request was filed: it was resubmitted, skipped or failed again. Nothing was sent.");
            default:
                return Conflict("AlreadyDecided", result.Request is { } current
                    ? $"The request is already {current.State}{(current.DecidedBy is null ? string.Empty : $" by {current.DecidedBy}")}."
                    : "The request is already decided.");
        }
    }

    private string Decider() => AuditLogService.ResolveAuditorName(_context);

    // Contributor site-wide is every endpoint (null); otherwise the endpoints with that grant.
    private async Task<IReadOnlyCollection<string>?> ActableEndpointsAsync()
    {
        var access = await _authorization.GetCurrentUserAccessAsync();
        return access.SiteRole >= AccessRole.Contributor
            ? null
            : access.EndpointRoles.Where(grant => grant.Value >= AccessRole.Contributor).Select(grant => grant.Key).ToList();
    }

    private async Task<List<ApprovalRequest>> MayActOnAsync(IReadOnlyList<ApprovalRequest> requests)
    {
        var allowed = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ApprovalRequest>(requests.Count);
        foreach (var request in requests)
        {
            if (!allowed.TryGetValue(request.EndpointId, out var may))
                allowed[request.EndpointId] = may = await _authorization.HasRoleAsync(AccessRole.Contributor, request.EndpointId);
            if (may)
                result.Add(request);
        }

        return result;
    }

    private async Task<Api.ApprovalDetail> DetailAsync(ApprovalRequest request)
    {
        var view = await _approvals.DescribeAsync(request);
        // The detail repeats the summary's members (see ApprovalDetail in api-spec.yaml).
        var summary = Summary(request);
        var detail = new Api.ApprovalDetail
        {
            RequestId = summary.RequestId,
            EndpointId = summary.EndpointId,
            EventId = summary.EventId,
            EventTypeId = summary.EventTypeId,
            MessageId = summary.MessageId,
            State = summary.State,
            Summary = summary.Summary,
            RequestedBy = summary.RequestedBy,
            ClientId = summary.ClientId,
            IsWorkload = summary.IsWorkload,
            FieldCount = summary.FieldCount,
            CreatedAtUtc = summary.CreatedAtUtc,
            ExpiresAtUtc = summary.ExpiresAtUtc,
            DecidedBy = summary.DecidedBy,
            DecidedAtUtc = summary.DecidedAtUtc,
            Note = request.Note,
            OperationId = request.OperationId,
            Detail = request.Detail,
            MessageAvailable = view.MessageAvailable,
        };
        detail.Fields = view.Fields.Select(field => new Api.ApprovalField
        {
            Path = field.Field.Path,
            Reason = field.Field.Reason,
            CurrentValue = field.CurrentValue,
            ValueKind = field.Kind.ToString().ToLowerInvariant(),
            Evidence = field.Field.EvidenceValue is null
                ? null
                : new Api.ApprovalEvidence
                {
                    Entity = field.Field.EvidenceEntity,
                    Field = field.Field.EvidenceField,
                    RecordPath = field.Field.EvidenceRecordPath,
                    Value = field.Field.EvidenceValue,
                    ReadAtUtc = field.Field.EvidenceReadAtUtc is { } readAt ? Utc(readAt) : null,
                },
            EnteredValue = field.EnteredValue,
        }).ToList();
        return detail;
    }

    private static Api.ApprovalSummary Summary(ApprovalRequest request) => new()
    {
        RequestId = request.RequestId,
        EndpointId = request.EndpointId,
        EventId = request.EventId,
        EventTypeId = request.EventTypeId,
        MessageId = request.MessageId,
        State = request.State.ToString(),
        Summary = request.Summary,
        RequestedBy = request.RequestedBy,
        ClientId = request.ClientId,
        IsWorkload = request.IsWorkload,
        FieldCount = request.Fields.Count,
        CreatedAtUtc = Utc(request.CreatedAtUtc),
        ExpiresAtUtc = Utc(request.ExpiresAtUtc),
        DecidedBy = request.DecidedBy,
        DecidedAtUtc = request.DecidedAtUtc is { } decided ? Utc(decided) : null,
    };

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static NotFoundObjectResult NotFound(string requestId) => new($"No approval request '{requestId}' that you may act on.");

    private static ObjectResult Conflict(string code, string detail)
        => new(new Api.ProblemDetails { Code = code, Detail = detail }) { StatusCode = StatusCodes.Status409Conflict };

    private static ObjectResult Unavailable()
        => new("This deployment does not take approval requests: its storage provider has no approval store or no operation journal.")
        {
            StatusCode = StatusCodes.Status501NotImplemented,
        };
}
