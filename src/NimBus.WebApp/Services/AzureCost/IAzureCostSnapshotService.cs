using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace NimBus.WebApp.Services.AzureCost;

/// <summary>
/// Manages cached Azure Cost Management snapshots with a 6-hour default TTL, single-flight
/// request coalescing, bounded stale fallback, rate-limit-aware manual refresh cooldown,
/// and persisted per-resource exclusion filtering.
/// </summary>
public interface IAzureCostSnapshotService
{
    /// <summary>
    /// Returns the lightweight configuration status without making any outbound ARM call.
    /// </summary>
    AzureCostFeatureStatus GetStatus();

    /// <summary>
    /// Returns the cached cost snapshot projected with the saved resource exclusion filter,
    /// triggering a single-flight ARM refresh when the cache has expired or no snapshot exists yet.
    /// </summary>
    Task<AzureCostSnapshot> GetSummaryAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Attempts a manual refresh, respecting both the 15-minute cooldown and any longer active
    /// Azure throttle backoff window.
    /// </summary>
    Task<AzureCostRefreshResult> RefreshAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Persists the platform-wide list of excluded ARM resource IDs and returns the re-projected
    /// snapshot without issuing an extra ARM query.
    /// </summary>
    Task<AzureCostSnapshot> SetExcludedResourcesAsync(
        IReadOnlyCollection<string> excludedResourceIds,
        CancellationToken cancellationToken);
}
