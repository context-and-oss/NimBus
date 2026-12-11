using System;
using System.Text.RegularExpressions;

namespace NimBus.WebApp.Services.AzureCost;

/// <summary>
/// Configuration options for optional Azure Cost Management visibility, bound from
/// <c>NimBus:AzureCost</c>. Disabled by default.
/// </summary>
public sealed partial class AzureCostOptions
{
    /// <summary>Configuration section path.</summary>
    public const string SectionName = "NimBus:AzureCost";

    /// <summary>Default cache lifetime in hours for successful cost snapshots.</summary>
    public const int DefaultCacheTtlHours = 6;

    /// <summary>Minimum permitted cache lifetime in hours.</summary>
    public const int MinCacheTtlHours = 1;

    /// <summary>Maximum permitted cache lifetime in hours.</summary>
    public const int MaxCacheTtlHours = 24;

    /// <summary>Supported Azure Cost Management cost type: actual invoiced/accrued cost.</summary>
    public const string ActualCostType = "ActualCost";

    /// <summary>Supported Azure Cost Management cost type: amortized reservations/savings plans.</summary>
    public const string AmortizedCostType = "AmortizedCost";

    /// <summary>Fixed Azure Resource Manager base URL (not user-configurable).</summary>
    internal const string ArmBaseUrl = "https://management.azure.com";

    /// <summary>Whether Azure cost visibility is enabled. Defaults to <c>false</c>.</summary>
    public bool Enabled { get; set; }

    /// <summary>Azure subscription GUID to query.</summary>
    public string? SubscriptionId { get; set; }

    /// <summary>Azure resource group name to query.</summary>
    public string? ResourceGroupName { get; set; }

    /// <summary><c>ActualCost</c> (default) or <c>AmortizedCost</c>.</summary>
    public string? CostType { get; set; } = ActualCostType;

    /// <summary>Cache lifetime in hours for successful snapshots (clamped to 1..24, default 6).</summary>
    public int CacheTtlHours { get; set; } = DefaultCacheTtlHours;

    /// <summary>Returns the effective cache lifetime clamped to <see cref="MinCacheTtlHours"/>..<see cref="MaxCacheTtlHours"/>.</summary>
    public int EffectiveCacheTtlHours => Math.Clamp(CacheTtlHours, MinCacheTtlHours, MaxCacheTtlHours);

    /// <summary>Returns the effective cost type (<c>ActualCost</c> or <c>AmortizedCost</c>).</summary>
    public string EffectiveCostType =>
        string.Equals(CostType?.Trim(), AmortizedCostType, StringComparison.OrdinalIgnoreCase)
            ? AmortizedCostType
            : ActualCostType;

    /// <summary>Returns <c>true</c> when <see cref="CostType"/> was supplied with an unrecognized value.</summary>
    internal bool HasInvalidCostType =>
        !string.IsNullOrWhiteSpace(CostType)
        && !string.Equals(CostType.Trim(), ActualCostType, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(CostType.Trim(), AmortizedCostType, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Validates <see cref="SubscriptionId"/> and <see cref="ResourceGroupName"/> and returns
    /// normalized values when both are valid.
    /// </summary>
    public bool TryGetValidatedScope(out string subscriptionId, out string resourceGroupName, out string? error)
    {
        subscriptionId = string.Empty;
        resourceGroupName = string.Empty;
        error = null;

        var rawSub = SubscriptionId?.Trim();
        if (string.IsNullOrEmpty(rawSub) || !Guid.TryParseExact(rawSub, "D", out var parsedGuid))
        {
            error = "NimBus:AzureCost:SubscriptionId must be a valid hyphenated GUID (xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx).";
            return false;
        }

        var rawRg = ResourceGroupName?.Trim();
        if (string.IsNullOrEmpty(rawRg)
            || rawRg.Length > 90
            || rawRg.EndsWith('.')
            || !ResourceGroupNamePattern().IsMatch(rawRg))
        {
            error = "NimBus:AzureCost:ResourceGroupName must be 1–90 valid Azure resource group characters and cannot end with a period.";
            return false;
        }

        subscriptionId = parsedGuid.ToString("D");
        resourceGroupName = rawRg;
        return true;
    }

    [GeneratedRegex(@"^[-\w\._\(\)]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ResourceGroupNamePattern();
}
