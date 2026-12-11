using System;
using System.Threading;
using System.Threading.Tasks;

namespace NimBus.WebApp.Services.AzureCost;

/// <summary>
/// Queries Azure Cost Management (usage and forecast) for a single Azure resource group.
/// </summary>
public interface IAzureCostClient
{
    /// <summary>
    /// Fetches daily service cost, trailing 30-day resource breakdown, and best-effort month-end
    /// forecast for the specified resource group as of <paramref name="utcNow"/>.
    /// </summary>
    Task<AzureCostFetchResult> FetchResourceGroupCostAsync(
        string subscriptionId,
        string resourceGroupName,
        string costType,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken);
}
