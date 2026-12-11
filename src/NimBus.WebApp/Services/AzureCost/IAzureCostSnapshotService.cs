using System.Threading;
using System.Threading.Tasks;

namespace NimBus.WebApp.Services.AzureCost;

/// <summary>
/// Manages cached Azure Cost Management snapshots with a 6-hour default TTL, single-flight
/// request coalescing, bounded stale fallback, and rate-limit-aware manual refresh cooldown.
/// </summary>
public interface IAzureCostSnapshotService
{
    /// <summary>
    /// Returns the lightweight configuration status without making any outbound ARM call.
    /// </summary>
    AzureCostFeatureStatus GetStatus();

    /// <summary>
    /// Returns the cached cost snapshot, triggering a single-flight ARM refresh when the cache
    /// has expired or no snapshot exists yet.
    /// </summary>
    Task<AzureCostSnapshot> GetSummaryAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Attempts a manual refresh, respecting both the 15-minute cooldown and any longer active
    /// Azure throttle backoff window.
    /// </summary>
    Task<AzureCostRefreshResult> RefreshAsync(CancellationToken cancellationToken);
}
