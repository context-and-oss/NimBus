using Microsoft.AspNetCore.Mvc;
using NimBus.MessageStore;
using NimBus.MessageStore.States;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Approvals;
using Api = NimBus.WebApp.ManagementApi;

namespace NimBus.WebApp.Controllers.ApiContract;

/// <summary>
/// The Approvals inbox (Spec 051 §3.5, §3.6): the approval requests on the endpoints a person may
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

    /// <summary>Creates the implementation for one request.</summary>
    public ApprovalsImplementation(
        ApprovalRequestService approvals,
        IEndpointAuthorizationService authorization,
        IAuditLogService audit,
        IHttpContextAccessor accessor)
    {
        _approvals = approvals;
        _authorization = authorization;
        _audit = audit;
        _context = accessor.HttpContext!;
    }

    /// <inheritdoc />
    public async Task<ActionResult<Api.ApprovalList>> GetApprovalsAsync(string state)
    {
        if (!_approvals.HasStore)
            return Unavailable();

        ApprovalRequestState[] decided =
            [ApprovalRequestState.Approved, ApprovalRequestState.Rejected, ApprovalRequestState.Expired, ApprovalRequestState.Stale, ApprovalRequestState.Failed];
        ApprovalRequestState[]? states = (string.IsNullOrWhiteSpace(state) ? "pending" : state.Trim().ToLowerInvariant()) switch
        {
            "pending" => [ApprovalRequestState.Pending],
            "decided" => decided,
            "all" => [],
            _ => null,
        };
        if (states is null)
            return new BadRequestObjectResult("state must be pending, decided or all.");

        var pending = await MayActOnAsync(await _approvals.ListAsync([ApprovalRequestState.Pending], null, ListLimit));
        var listed = states is [ApprovalRequestState.Pending]
            ? pending
            : await MayActOnAsync(await _approvals.ListAsync(states, null, ListLimit));
        return new Api.ApprovalList
        {
            // Pending requests oldest first, as they expire in that order; decided ones newest first.
            Items = (states is [ApprovalRequestState.Pending]
                    ? listed.AsEnumerable()
                    : listed.OrderByDescending(r => r.DecidedAtUtc ?? r.CreatedAtUtc))
                .Select(r => Fill(new Api.ApprovalSummary(), r)).ToList(),
            Pending = pending.Count,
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
        var detail = Fill(new Api.ApprovalDetail(), request);
        detail.Note = request.Note;
        detail.OperationId = request.OperationId;
        detail.Detail = request.Detail;
        detail.MessageAvailable = view.MessageAvailable;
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

    private static T Fill<T>(T summary, ApprovalRequest request)
        where T : Api.ApprovalSummary
    {
        summary.RequestId = request.RequestId;
        summary.EndpointId = request.EndpointId;
        summary.EventId = request.EventId;
        summary.EventTypeId = request.EventTypeId;
        summary.MessageId = request.MessageId;
        summary.State = request.State.ToString();
        summary.Summary = request.Summary;
        summary.RequestedBy = request.RequestedBy;
        summary.ClientId = request.ClientId;
        summary.IsWorkload = request.IsWorkload;
        summary.FieldCount = request.Fields.Count;
        summary.CreatedAtUtc = Utc(request.CreatedAtUtc);
        summary.ExpiresAtUtc = Utc(request.ExpiresAtUtc);
        summary.DecidedBy = request.DecidedBy;
        summary.DecidedAtUtc = request.DecidedAtUtc is { } decided ? Utc(decided) : null;
        return summary;
    }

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
