using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NimBus.MessageStore;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.AzureCost;
using Api = NimBus.WebApp.ManagementApi;

namespace NimBus.WebApp.Controllers.ApiContract;

/// <summary>
/// Manage → Cost API (<c>/api/v1/admin/cost/*</c>). Site Owner only, matching every other
/// <c>/api/v1/admin/*</c> operation. Backed by <see cref="IAzureCostSnapshotService"/>.
/// </summary>
public class CostImplementation : Api.ICostApiController
{
    private readonly IAzureCostSnapshotService _costService;
    private readonly IEndpointAuthorizationService _authorizationService;
    private readonly IHttpContextAccessor? _httpContextAccessor;

    /// <summary>Creates the controller implementation.</summary>
    public CostImplementation(
        IAzureCostSnapshotService costService,
        IEndpointAuthorizationService authorizationService,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        _costService = costService ?? throw new ArgumentNullException(nameof(costService));
        _authorizationService = authorizationService ?? throw new ArgumentNullException(nameof(authorizationService));
        _httpContextAccessor = httpContextAccessor;
    }

    private CancellationToken RequestAborted =>
        _httpContextAccessor?.HttpContext?.RequestAborted ?? CancellationToken.None;

    /// <inheritdoc />
    public async Task<ActionResult<Api.AzureCostFeatureStatus>> GetAdminCostStatusAsync()
    {
        if (!await IsSiteOwnerAsync().ConfigureAwait(false))
            return new ForbidResult();

        var status = _costService.GetStatus();
        return new OkObjectResult(new Api.AzureCostFeatureStatus
        {
            Enabled = status.Enabled,
            Configured = status.Configured,
            CacheTtlHours = status.CacheTtlHours,
            ResourceGroupName = status.ResourceGroupName,
        });
    }

    /// <inheritdoc />
    public async Task<ActionResult<Api.AzureCostSummary>> GetAdminCostSummaryAsync()
    {
        if (!await IsSiteOwnerAsync().ConfigureAwait(false))
            return new ForbidResult();

        var snapshot = await _costService.GetSummaryAsync(RequestAborted).ConfigureAwait(false);
        return new OkObjectResult(ToApi(snapshot));
    }

    /// <inheritdoc />
    public async Task<ActionResult<Api.AzureCostSummary>> PostAdminCostRefreshAsync()
    {
        if (!await IsSiteOwnerAsync().ConfigureAwait(false))
            return new ForbidResult();

        var result = await _costService.RefreshAsync(RequestAborted).ConfigureAwait(false);
        if (result.CooldownActive)
        {
            var conflict = new Api.AzureCostRefreshConflict
            {
                Title = "Cost refresh is on cooldown",
                Status = StatusCodes.Status409Conflict,
                Detail = "A refresh or Azure throttle backoff is still active. Wait until nextRefreshAllowedAtUtc before retrying.",
                NextRefreshAllowedAtUtc = result.NextRefreshAllowedAtUtc?.UtcDateTime,
            };
            return new ConflictObjectResult(conflict);
        }

        return new OkObjectResult(ToApi(result.Snapshot!));
    }

    /// <inheritdoc />
    public async Task<ActionResult<Api.AzureCostSummary>> PutAdminCostFilterAsync(Api.AzureCostFilterUpdate body)
    {
        if (!await IsSiteOwnerAsync().ConfigureAwait(false))
            return new ForbidResult();

        if (body is null)
        {
            return new BadRequestObjectResult(new ProblemDetails
            {
                Title = "Invalid resource filter",
                Status = StatusCodes.Status400BadRequest,
                Detail = "Request body is required.",
            });
        }

        try
        {
            var excluded = body.ExcludedResourceIds?.ToList() ?? [];
            var snapshot = await _costService.SetExcludedResourcesAsync(excluded, RequestAborted).ConfigureAwait(false);
            return new OkObjectResult(ToApi(snapshot));
        }
        catch (ArgumentException ex)
        {
            return new BadRequestObjectResult(new ProblemDetails
            {
                Title = "Invalid resource filter",
                Status = StatusCodes.Status400BadRequest,
                Detail = ex.Message,
            });
        }
    }

    private Task<bool> IsSiteOwnerAsync() => _authorizationService.HasRoleAsync(AccessRole.Owner);

    private static Api.AzureCostSummary ToApi(AzureCostSnapshot snapshot) => new()
    {
        Status = ToWireStatus(snapshot.Status),
        Message = snapshot.Message,
        HasData = snapshot.HasData,
        Truncated = snapshot.Truncated,
        Currency = snapshot.Currency,
        CostType = snapshot.CostType,
        Scope = snapshot.Scope is null
            ? null
            : new Api.AzureCostScope
            {
                SubscriptionId = snapshot.Scope.SubscriptionId,
                ResourceGroupName = snapshot.Scope.ResourceGroupName,
            },
        FetchedAtUtc = snapshot.FetchedAtUtc?.UtcDateTime,
        ExpiresAtUtc = snapshot.ExpiresAtUtc?.UtcDateTime,
        NextRefreshAllowedAtUtc = snapshot.NextRefreshAllowedAtUtc?.UtcDateTime,
        Stale = snapshot.Stale,
        StaleReason = ToWireStaleReason(snapshot.StaleReason),
        MonthToDate = (double)snapshot.MonthToDate,
        ForecastMonthEnd = snapshot.ForecastMonthEnd.HasValue ? (double)snapshot.ForecastMonthEnd.Value : null,
        Last30DaysTotal = (double)snapshot.Last30DaysTotal,
        SettledWindowDays = snapshot.SettledWindowDays,
        HandledMessagesSettledWindow = snapshot.HandledMessagesSettledWindow,
        CostPerMillionMessages = snapshot.CostPerMillionMessages.HasValue ? (double)snapshot.CostPerMillionMessages.Value : null,
        UnitCostUnavailableReason = ToWireUnitCostReason(snapshot.UnitCostUnavailableReason),
        DailySeries = snapshot.DailySeries.Select(d => new Api.AzureCostDailyPoint
        {
            Date = d.Date,
            Total = (double)d.Total,
            ByCategory = d.ByCategory.ToDictionary(kvp => kvp.Key, kvp => (double)kvp.Value, StringComparer.Ordinal),
        }).ToList(),
        ByService = snapshot.ByService.Select(s => new Api.AzureCostServiceItem
        {
            ServiceName = s.ServiceName,
            Category = s.Category,
            MonthToDate = (double)s.MonthToDate,
            Last30Days = (double)s.Last30Days,
        }).ToList(),
        ByResource = snapshot.ByResource.Select(r => new Api.AzureCostResourceItem
        {
            ResourceId = r.ResourceId,
            ResourceName = r.ResourceName,
            ResourceType = r.ResourceType,
            ServiceName = r.ServiceName,
            Category = r.Category,
            MonthToDate = (double)r.MonthToDate,
            Last30Days = (double)r.Last30Days,
            Excluded = r.Excluded,
        }).ToList(),
        ExcludedResourceIds = snapshot.ExcludedResourceIds?.ToList() ?? [],
    };

    private static string ToWireStatus(AzureCostStatusKind status) => status switch
    {
        AzureCostStatusKind.Ok => "ok",
        AzureCostStatusKind.Disabled => "disabled",
        AzureCostStatusKind.NotConfigured => "not_configured",
        AzureCostStatusKind.Forbidden => "forbidden",
        AzureCostStatusKind.CostDisabled => "cost_disabled",
        AzureCostStatusKind.ProviderNotRegistered => "provider_not_registered",
        AzureCostStatusKind.Throttled => "throttled",
        _ => "error",
    };

    private static string? ToWireStaleReason(AzureCostStaleReason? reason) => reason switch
    {
        AzureCostStaleReason.Throttled => "throttled",
        AzureCostStaleReason.RefreshFailed => "refresh_failed",
        _ => null,
    };

    private static string? ToWireUnitCostReason(AzureUnitCostUnavailableReason? reason) => reason switch
    {
        AzureUnitCostUnavailableReason.BelowVolumeFloor => "below_volume_floor",
        AzureUnitCostUnavailableReason.RetentionShorterThanWindow => "retention_shorter_than_window",
        AzureUnitCostUnavailableReason.MetricsUnavailable => "metrics_unavailable",
        _ => null,
    };
}
