using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NimBus.WebApp.Services.AzureCost;

/// <summary>
/// Pure projection that rolls up daily per-resource usage rows into dashboard totals, daily
/// series, service breakdown, and resource breakdown, optionally excluding a set of ARM resource IDs.
/// </summary>
internal static class AzureCostProjector
{
    internal sealed record ProjectedUsage(
        decimal MonthToDate,
        decimal Last30DaysTotal,
        decimal SettledWindowCost,
        IReadOnlyList<AzureCostDailyPoint> DailySeries,
        IReadOnlyList<AzureCostServiceItem> ByService,
        IReadOnlyList<AzureCostResourceItem> ByResource);

    public static ProjectedUsage Project(
        IReadOnlyList<AzureCostUsageEntry> entries,
        DateOnly utcToday,
        IReadOnlySet<string>? excludedResourceIds = null)
    {
        var firstOfMonth = new DateOnly(utcToday.Year, utcToday.Month, 1);
        var thirtyDaysStart = utcToday.AddDays(-29); // 30 inclusive UTC days: T-29 .. T-0
        var settledStart = thirtyDaysStart;           // T-29
        var settledEndInclusive = utcToday.AddDays(-2); // T-2 (28 complete settled UTC days)

        var dailyTotals = new SortedDictionary<DateOnly, Dictionary<string, decimal>>();
        var serviceTotals = new Dictionary<string, (decimal Mtd, decimal Last30)>(StringComparer.OrdinalIgnoreCase);
        var resourceAccumulators = new Dictionary<string, ResourceAccumulator>(StringComparer.OrdinalIgnoreCase);

        decimal monthToDate = 0m;
        decimal last30DaysTotal = 0m;
        decimal settledWindowCost = 0m;

        foreach (var entry in entries)
        {
            var serviceName = string.IsNullOrWhiteSpace(entry.ServiceName) ? "Other" : entry.ServiceName;
            var category = AzureCostCategories.MapService(serviceName);
            var inMtd = entry.Date >= firstOfMonth && entry.Date <= utcToday;
            var inLast30 = entry.Date >= thirtyDaysStart && entry.Date <= utcToday;
            var inSettled = entry.Date >= settledStart && entry.Date <= settledEndInclusive;

            var resourceId = entry.ResourceId;
            var isExcluded = !string.IsNullOrEmpty(resourceId)
                && excludedResourceIds is not null
                && excludedResourceIds.Contains(resourceId);

            // Track every resource seen in the window (both included and excluded) so the UI
            // can display excluded resources and let Site Owners toggle them back on.
            if (resourceId is not null && (inMtd || inLast30))
            {
                if (!resourceAccumulators.TryGetValue(resourceId, out var acc))
                {
                    acc = new ResourceAccumulator(resourceId, isExcluded);
                    resourceAccumulators[resourceId] = acc;
                }

                acc.Add(serviceName, inMtd ? entry.Amount : 0m, inLast30 ? entry.Amount : 0m);
            }

            if (isExcluded)
                continue;

            if (inMtd)
                monthToDate += entry.Amount;

            if (inLast30)
            {
                last30DaysTotal += entry.Amount;

                if (!dailyTotals.TryGetValue(entry.Date, out var dayBuckets))
                {
                    dayBuckets = new Dictionary<string, decimal>(StringComparer.Ordinal);
                    dailyTotals[entry.Date] = dayBuckets;
                }

                dayBuckets[category] = dayBuckets.TryGetValue(category, out var existing)
                    ? existing + entry.Amount
                    : entry.Amount;
            }

            if (inSettled)
                settledWindowCost += entry.Amount;

            if (inMtd || inLast30)
            {
                var prev = serviceTotals.TryGetValue(serviceName, out var st) ? st : (0m, 0m);
                serviceTotals[serviceName] = (
                    prev.Item1 + (inMtd ? entry.Amount : 0m),
                    prev.Item2 + (inLast30 ? entry.Amount : 0m));
            }
        }

        // Build continuous 30-day daily series (oldest -> newest).
        var dailySeries = new List<AzureCostDailyPoint>(30);
        for (var d = thirtyDaysStart; d <= utcToday; d = d.AddDays(1))
        {
            if (dailyTotals.TryGetValue(d, out var byCat))
            {
                var rounded = byCat.ToDictionary(
                    kvp => kvp.Key,
                    kvp => Math.Round(kvp.Value, 2, MidpointRounding.AwayFromZero),
                    StringComparer.Ordinal);
                var daySum = Math.Round(byCat.Values.Sum(), 2, MidpointRounding.AwayFromZero);
                dailySeries.Add(new AzureCostDailyPoint(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), daySum, rounded));
            }
            else
            {
                dailySeries.Add(new AzureCostDailyPoint(
                    d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    0m,
                    new Dictionary<string, decimal>(StringComparer.Ordinal)));
            }
        }

        var byService = serviceTotals
            .Select(kvp => new AzureCostServiceItem(
                kvp.Key,
                AzureCostCategories.MapService(kvp.Key),
                Math.Round(kvp.Value.Mtd, 2, MidpointRounding.AwayFromZero),
                Math.Round(kvp.Value.Last30, 2, MidpointRounding.AwayFromZero)))
            .OrderByDescending(s => s.Last30Days)
            .ThenByDescending(s => s.MonthToDate)
            .ThenBy(s => s.ServiceName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var byResource = resourceAccumulators.Values
            .Select(acc =>
            {
                var (name, type) = AzureCostClient.ParseArmResourceId(acc.ResourceId);
                var primaryService = acc.GetPrimaryServiceName();
                return new AzureCostResourceItem(
                    acc.ResourceId,
                    name,
                    type,
                    primaryService,
                    AzureCostCategories.MapService(primaryService),
                    Math.Round(acc.Last30Days, 2, MidpointRounding.AwayFromZero),
                    Math.Round(acc.MonthToDate, 2, MidpointRounding.AwayFromZero),
                    acc.Excluded);
            })
            .OrderBy(r => r.Excluded)
            .ThenByDescending(r => r.Last30Days)
            .ThenByDescending(r => r.MonthToDate)
            .ThenBy(r => r.ResourceName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ProjectedUsage(
            MonthToDate: Math.Round(monthToDate, 2, MidpointRounding.AwayFromZero),
            Last30DaysTotal: Math.Round(last30DaysTotal, 2, MidpointRounding.AwayFromZero),
            SettledWindowCost: settledWindowCost,
            DailySeries: dailySeries,
            ByService: byService,
            ByResource: byResource);
    }

    private sealed class ResourceAccumulator(string resourceId, bool excluded)
    {
        private readonly Dictionary<string, decimal> _spendByService = new(StringComparer.OrdinalIgnoreCase);

        public string ResourceId { get; } = resourceId;
        public bool Excluded { get; } = excluded;
        public decimal MonthToDate { get; private set; }
        public decimal Last30Days { get; private set; }

        public void Add(string serviceName, decimal mtdAmount, decimal last30Amount)
        {
            MonthToDate += mtdAmount;
            Last30Days += last30Amount;
            var weight = last30Amount != 0m ? last30Amount : mtdAmount;
            _spendByService[serviceName] = _spendByService.TryGetValue(serviceName, out var existing)
                ? existing + weight
                : weight;
        }

        public string GetPrimaryServiceName()
        {
            string? bestService = null;
            decimal bestSpend = decimal.MinValue;
            foreach (var (service, spend) in _spendByService)
            {
                if (bestService is null
                    || spend > bestSpend
                    || (spend == bestSpend && string.Compare(service, bestService, StringComparison.OrdinalIgnoreCase) < 0))
                {
                    bestService = service;
                    bestSpend = spend;
                }
            }

            return bestService ?? "Other";
        }
    }
}
