using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace NimBus.WebApp.Services.AzureCost;

/// <summary>
/// Typed HTTP client for Azure Cost Management Query and Forecast APIs pinned to
/// <c>https://management.azure.com</c>.
/// </summary>
internal sealed partial class AzureCostClient : IAzureCostClient
{
    internal const string ApiVersion = "2023-11-01";
    internal const string ClientTypeHeaderValue = "NimBus-WebApp";
    internal const int MaxPages = 5;
    internal static readonly TimeSpan PerRequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly string[] CostManagementRetryHeaders =
    [
        "x-ms-ratelimit-microsoft.costmanagement-entity-retry-after",
        "x-ms-ratelimit-microsoft.costmanagement-tenant-retry-after",
        "x-ms-ratelimit-microsoft.costmanagement-clienttype-retry-after",
        "x-ms-ratelimit-microsoft.costmanagement-client-retry-after",
    ];

    private readonly HttpClient _http;
    private readonly ILogger<AzureCostClient> _logger;

    public AzureCostClient(HttpClient http, ILogger<AzureCostClient> logger)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<AzureCostFetchResult> FetchResourceGroupCostAsync(
        string subscriptionId,
        string resourceGroupName,
        string costType,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken)
    {
        var utcToday = DateOnly.FromDateTime(utcNow.UtcDateTime);
        var firstOfMonth = new DateOnly(utcToday.Year, utcToday.Month, 1);
        var lastOfMonth = new DateOnly(utcToday.Year, utcToday.Month, DateTime.DaysInMonth(utcToday.Year, utcToday.Month));
        var thirtyDaysStart = utcToday.AddDays(-29); // 30 inclusive UTC days: T-29 .. T-0
        var dailyQueryStart = firstOfMonth < thirtyDaysStart ? firstOfMonth : thirtyDaysStart;
        var settledStart = thirtyDaysStart;           // T-29
        var settledEndInclusive = utcToday.AddDays(-2); // T-2 (28 complete settled UTC days)

        var escapedRg = Uri.EscapeDataString(resourceGroupName);
        var scopeBase = $"{AzureCostOptions.ArmBaseUrl}/subscriptions/{subscriptionId}/resourceGroups/{escapedRg}/providers/Microsoft.CostManagement";
        var queryUrl = $"{scopeBase}/query?api-version={ApiVersion}";
        var forecastUrl = $"{scopeBase}/forecast?api-version={ApiVersion}";

        // Single usage query: Daily × ResourceId + ServiceName (fits in one 5,000-row page for
        // typical resource groups and halves Microsoft.CostManagement/query QPU/entity quota usage).
        var usagePayload = BuildUsagePayload(costType, dailyQueryStart, utcToday, granularity: "Daily", ["ResourceId", "ServiceName"]);
        var usageResp = await ExecutePagedQueryAsync(queryUrl, usagePayload, costType, isBestEffort: false, cancellationToken).ConfigureAwait(false);
        if (usageResp.Failure is not null)
            return usageResp.Failure;

        var currency = new CurrencyTracker();
        var hasData = false;
        var truncated = usageResp.Truncated;

        // Roll up daily series, service breakdown, and trailing-30-day resource breakdown in one pass.
        var dailyTotals = new SortedDictionary<DateOnly, Dictionary<string, decimal>>();
        var serviceTotals = new Dictionary<string, (decimal Mtd, decimal Last30)>(StringComparer.OrdinalIgnoreCase);
        var resourceTotals = new Dictionary<string, (string ServiceName, decimal Amount)>(StringComparer.OrdinalIgnoreCase);
        decimal monthToDate = 0m;
        decimal last30DaysTotal = 0m;
        decimal settledWindowCost = 0m;

        foreach (var page in usageResp.Pages)
        {
            var costIdx = FindColumnIndex(page.Columns, "PreTaxCost", "Cost");
            var dateIdx = FindColumnIndex(page.Columns, "UsageDate");
            var serviceIdx = FindColumnIndex(page.Columns, "ServiceName");
            var resourceIdx = FindColumnIndex(page.Columns, "ResourceId");
            var currencyIdx = FindColumnIndex(page.Columns, "Currency");

            if (costIdx < 0 || dateIdx < 0 || serviceIdx < 0)
            {
                LogUsageResponseMissingColumns(_logger);
                return AzureCostFetchResult.Failure(AzureCostStatusKind.Error, costType);
            }

            foreach (var row in page.Rows)
            {
                if (!TryReadDecimal(row, costIdx, out var amount)
                    || !TryReadUsageDate(row, dateIdx, out var date))
                {
                    continue;
                }

                if (currencyIdx >= 0 && !currency.TryAccept(ReadString(row, currencyIdx)))
                {
                    LogMultipleCurrencies(_logger, resourceGroupName);
                    return AzureCostFetchResult.Failure(AzureCostStatusKind.Error, costType);
                }

                hasData = true;
                var serviceName = ReadString(row, serviceIdx);
                if (string.IsNullOrWhiteSpace(serviceName))
                    serviceName = "Other";

                var category = AzureCostCategories.MapService(serviceName);
                var inMtd = date >= firstOfMonth && date <= utcToday;
                var inLast30 = date >= thirtyDaysStart && date <= utcToday;

                if (inMtd)
                    monthToDate += amount;

                if (inLast30)
                {
                    last30DaysTotal += amount;

                    if (!dailyTotals.TryGetValue(date, out var dayBuckets))
                    {
                        dayBuckets = new Dictionary<string, decimal>(StringComparer.Ordinal);
                        dailyTotals[date] = dayBuckets;
                    }
                    dayBuckets[category] = dayBuckets.TryGetValue(category, out var existing) ? existing + amount : amount;

                    if (resourceIdx >= 0)
                    {
                        var resourceId = ReadString(row, resourceIdx) ?? string.Empty;
                        if (resourceTotals.TryGetValue(resourceId, out var existingResource))
                        {
                            resourceTotals[resourceId] = (existingResource.ServiceName, existingResource.Amount + amount);
                        }
                        else
                        {
                            resourceTotals[resourceId] = (serviceName, amount);
                        }
                    }
                }

                if (date >= settledStart && date <= settledEndInclusive)
                    settledWindowCost += amount;

                var prev = serviceTotals.TryGetValue(serviceName, out var st) ? st : (0m, 0m);
                var nextMtd = prev.Item1 + (inMtd ? amount : 0m);
                var next30 = prev.Item2 + (inLast30 ? amount : 0m);
                serviceTotals[serviceName] = (nextMtd, next30);
            }
        }

        // Query 3: Best-effort month-end forecast (skipped on last UTC day of the month).
        decimal? forecastMonthEnd;
        if (utcToday == lastOfMonth)
        {
            forecastMonthEnd = hasData ? Math.Round(monthToDate, 2, MidpointRounding.AwayFromZero) : null;
        }
        else
        {
            forecastMonthEnd = await TryFetchForecastAsync(forecastUrl, costType, firstOfMonth, lastOfMonth, currency, cancellationToken)
                .ConfigureAwait(false);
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
            .ThenBy(s => s.ServiceName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var byResource = resourceTotals
            .Select(kvp =>
            {
                var (name, type) = ParseArmResourceId(kvp.Key);
                return new AzureCostResourceItem(
                    kvp.Key,
                    name,
                    type,
                    kvp.Value.ServiceName,
                    AzureCostCategories.MapService(kvp.Value.ServiceName),
                    Math.Round(kvp.Value.Amount, 2, MidpointRounding.AwayFromZero));
            })
            .OrderByDescending(r => r.Last30Days)
            .ThenBy(r => r.ResourceName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new AzureCostFetchResult(
            AzureCostStatusKind.Ok,
            HasData: hasData,
            Truncated: truncated,
            Currency: currency.Currency,
            CostType: costType,
            MonthToDate: Math.Round(monthToDate, 2, MidpointRounding.AwayFromZero),
            ForecastMonthEnd: forecastMonthEnd.HasValue ? Math.Round(forecastMonthEnd.Value, 2, MidpointRounding.AwayFromZero) : null,
            Last30DaysTotal: Math.Round(last30DaysTotal, 2, MidpointRounding.AwayFromZero),
            SettledWindowCost: settledWindowCost,
            SettledWindowDays: 28,
            DailySeries: dailySeries,
            ByService: byService,
            ByResource: byResource);
    }

    private async Task<decimal?> TryFetchForecastAsync(
        string forecastUrl,
        string costType,
        DateOnly firstOfMonth,
        DateOnly lastOfMonth,
        CurrencyTracker currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var payload = BuildForecastPayload(costType, firstOfMonth, lastOfMonth);
            var response = await ExecutePagedQueryAsync(forecastUrl, payload, costType, isBestEffort: true, cancellationToken).ConfigureAwait(false);
            if (response.Failure is not null)
            {
                LogForecastNonOkStatus(_logger, response.Failure.Status);
                return null;
            }

            decimal total = 0m;
            var anyRow = false;

            foreach (var page in response.Pages)
            {
                var costIdx = FindColumnIndex(page.Columns, "PreTaxCost", "Cost");
                var currencyIdx = FindColumnIndex(page.Columns, "Currency");
                if (costIdx < 0)
                    return null;

                foreach (var row in page.Rows)
                {
                    if (!TryReadDecimal(row, costIdx, out var amount))
                        continue;

                    if (currencyIdx >= 0 && !currency.TryAccept(ReadString(row, currencyIdx)))
                        return null;

                    anyRow = true;
                    total += amount;
                }
            }

            return anyRow ? total : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogForecastFailed(_logger, ex);
            return null;
        }
    }

    private async Task<PagedQueryOutcome> ExecutePagedQueryAsync(
        string initialUrl,
        string jsonPayload,
        string costType,
        bool isBestEffort,
        CancellationToken cancellationToken)
    {
        var pages = new List<ParsedTablePage>();
        var currentUrl = initialUrl;

        for (var pageIndex = 0; pageIndex < MaxPages; pageIndex++)
        {
            using var perRequestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            perRequestCts.CancelAfter(PerRequestTimeout);

            HttpResponseMessage response;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, currentUrl)
                {
                    Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json"),
                };
                // Azure Cost Management places requests without a ClientType header in a tiny
                // shared default bucket (~1-2 reqs) that throttles immediately on back-to-back calls.
                request.Headers.TryAddWithoutValidation("ClientType", ClientTypeHeaderValue);
                response = await _http.SendAsync(request, perRequestCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogRequestFailed(_logger, ex);
                return PagedQueryOutcome.Failed(AzureCostFetchResult.Failure(AzureCostStatusKind.Error, costType));
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(perRequestCts.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    var mapped = MapErrorResponse(response, body, costType);
                    if (!isBestEffort)
                    {
                        LogQueryHttpFailure(_logger, (int)response.StatusCode, mapped.Status, mapped.RetryAfter?.TotalSeconds);
                    }
                    return PagedQueryOutcome.Failed(mapped);
                }

                if (!TryParseTablePage(body, out var page))
                {
                    LogPayloadParseFailed(_logger);
                    return PagedQueryOutcome.Failed(AzureCostFetchResult.Failure(AzureCostStatusKind.Error, costType));
                }

                pages.Add(page);

                if (string.IsNullOrWhiteSpace(page.NextLink))
                {
                    return PagedQueryOutcome.Success(pages, truncated: false);
                }

                if (!IsAllowedArmNextLink(page.NextLink))
                {
                    LogDisallowedNextLink(_logger);
                    return PagedQueryOutcome.Failed(AzureCostFetchResult.Failure(AzureCostStatusKind.Error, costType));
                }

                if (pageIndex == MaxPages - 1)
                {
                    return PagedQueryOutcome.Success(pages, truncated: true);
                }

                currentUrl = page.NextLink;
            }
        }

        return PagedQueryOutcome.Success(pages, truncated: true);
    }

    internal static bool IsAllowedArmNextLink(string nextLink) =>
        Uri.TryCreate(nextLink, UriKind.Absolute, out var uri)
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.Host, "management.azure.com", StringComparison.OrdinalIgnoreCase)
        && uri.IsDefaultPort;

    internal static AzureCostFetchResult MapErrorResponse(HttpResponseMessage response, string body, string costType)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAfter = ParseRetryAfter(response);
            return AzureCostFetchResult.Failure(AzureCostStatusKind.Throttled, costType, retryAfter);
        }

        var errorCode = TryReadArmErrorCode(body);

        if (!string.IsNullOrWhiteSpace(errorCode))
        {
            if (errorCode.Equals("MissingSubscriptionRegistration", StringComparison.OrdinalIgnoreCase))
                return AzureCostFetchResult.Failure(AzureCostStatusKind.ProviderNotRegistered, costType);

            if (errorCode.Equals("AccountCostDisabled", StringComparison.OrdinalIgnoreCase)
                || errorCode.Equals("BillingAccountCostDisabled", StringComparison.OrdinalIgnoreCase)
                || errorCode.Equals("UnsupportedOffer", StringComparison.OrdinalIgnoreCase)
                || errorCode.Equals("InvalidSubscriptionOffer", StringComparison.OrdinalIgnoreCase)
                || errorCode.Contains("CostDisabled", StringComparison.OrdinalIgnoreCase)
                || errorCode.Contains("CSP", StringComparison.OrdinalIgnoreCase))
            {
                return AzureCostFetchResult.Failure(AzureCostStatusKind.CostDisabled, costType);
            }

            if (errorCode.Equals("RBACAccessDenied", StringComparison.OrdinalIgnoreCase)
                || errorCode.Equals("AuthorizationFailed", StringComparison.OrdinalIgnoreCase)
                || errorCode.Equals("AuthenticationFailed", StringComparison.OrdinalIgnoreCase))
            {
                return AzureCostFetchResult.Failure(AzureCostStatusKind.Forbidden, costType);
            }
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // Some CSP offers return 401/403 with "Unauthorized" and a message mentioning CSP / offer visibility.
            if (body.Contains("CSP", StringComparison.OrdinalIgnoreCase)
                || body.Contains("AccountCostDisabled", StringComparison.OrdinalIgnoreCase)
                || body.Contains("cost visibility", StringComparison.OrdinalIgnoreCase))
            {
                return AzureCostFetchResult.Failure(AzureCostStatusKind.CostDisabled, costType);
            }

            return AzureCostFetchResult.Failure(AzureCostStatusKind.Forbidden, costType);
        }

        return AzureCostFetchResult.Failure(AzureCostStatusKind.Error, costType);
    }

    internal static TimeSpan? ParseRetryAfter(HttpResponseMessage response)
    {
        TimeSpan? max = null;

        foreach (var headerName in CostManagementRetryHeaders)
        {
            if (!response.Headers.TryGetValues(headerName, out var values))
                continue;

            foreach (var raw in values)
            {
                if (int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
                {
                    var candidate = TimeSpan.FromSeconds(seconds);
                    if (max is null || candidate > max)
                        max = candidate;
                }
            }
        }

        if (response.Headers.RetryAfter is { } standard)
        {
            TimeSpan? candidate = null;
            if (standard.Delta is { } delta && delta > TimeSpan.Zero)
                candidate = delta;
            else if (standard.Date is { } date)
            {
                var diff = date - DateTimeOffset.UtcNow;
                if (diff > TimeSpan.Zero)
                    candidate = diff;
            }

            if (candidate is not null && (max is null || candidate > max))
                max = candidate;
        }

        return max;
    }

    private static string? TryReadArmErrorCode(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            if (doc.RootElement.TryGetProperty("error", out var errorObj) && errorObj.ValueKind == JsonValueKind.Object)
            {
                if (errorObj.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.String)
                    return codeEl.GetString();
            }

            if (doc.RootElement.TryGetProperty("code", out var topCode) && topCode.ValueKind == JsonValueKind.String)
                return topCode.GetString();
        }
        catch (JsonException)
        {
            // Non-JSON error body; fall back to HTTP status mapping.
        }

        return null;
    }

    private static string BuildUsagePayload(string costType, DateOnly from, DateOnly to, string granularity, string[] dimensions)
    {
        var grouping = dimensions.Select(d => new { type = "Dimension", name = d }).ToArray();
        var body = new
        {
            type = costType,
            timeframe = "Custom",
            timePeriod = new
            {
                from = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00Z",
                to = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T23:59:59Z",
            },
            dataset = new
            {
                granularity,
                aggregation = new
                {
                    totalCost = new
                    {
                        name = "PreTaxCost",
                        function = "Sum",
                    },
                },
                grouping,
            },
        };
        return JsonSerializer.Serialize(body);
    }

    private static string BuildForecastPayload(string costType, DateOnly from, DateOnly to)
    {
        var body = new
        {
            type = costType,
            timeframe = "Custom",
            timePeriod = new
            {
                from = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00Z",
                to = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T23:59:59Z",
            },
            dataset = new
            {
                granularity = "Daily",
                aggregation = new
                {
                    totalCost = new
                    {
                        name = "PreTaxCost",
                        function = "Sum",
                    },
                },
            },
            includeActualCost = true,
            includeFreshPartialCost = false,
        };
        return JsonSerializer.Serialize(body);
    }

    private static bool TryParseTablePage(string body, out ParsedTablePage page)
    {
        page = default!;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
                return false;

            var columns = new List<string>();
            if (props.TryGetProperty("columns", out var colsEl) && colsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var col in colsEl.EnumerateArray())
                {
                    columns.Add(col.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty);
                }
            }

            var rows = new List<JsonElement[]>();
            if (props.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in rowsEl.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Array)
                        continue;

                    var cells = new JsonElement[row.GetArrayLength()];
                    var i = 0;
                    foreach (var cell in row.EnumerateArray())
                        cells[i++] = cell.Clone();

                    rows.Add(cells);
                }
            }

            string? nextLink = null;
            if (props.TryGetProperty("nextLink", out var nextEl) && nextEl.ValueKind == JsonValueKind.String)
                nextLink = nextEl.GetString();

            page = new ParsedTablePage(columns, rows, nextLink);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static int FindColumnIndex(IReadOnlyList<string> columns, params string[] names)
    {
        foreach (var name in names)
        {
            for (var i = 0; i < columns.Count; i++)
            {
                if (string.Equals(columns[i], name, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        return -1;
    }

    private static bool TryReadDecimal(JsonElement[] row, int index, out decimal value)
    {
        value = 0m;
        if (index < 0 || index >= row.Length)
            return false;

        var cell = row[index];
        if (cell.ValueKind == JsonValueKind.Number)
        {
            if (cell.TryGetDecimal(out value))
                return true;
            if (cell.TryGetDouble(out var dbl) && !double.IsNaN(dbl) && !double.IsInfinity(dbl))
            {
                value = (decimal)dbl;
                return true;
            }
        }
        else if (cell.ValueKind == JsonValueKind.String)
        {
            return decimal.TryParse(cell.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        return false;
    }

    private static bool TryReadUsageDate(JsonElement[] row, int index, out DateOnly date)
    {
        date = default;
        if (index < 0 || index >= row.Length)
            return false;

        var cell = row[index];
        if (cell.ValueKind == JsonValueKind.Number && cell.TryGetInt32(out var yyyymmdd))
        {
            var year = yyyymmdd / 10000;
            var month = (yyyymmdd / 100) % 100;
            var day = yyyymmdd % 100;
            if (year >= 2000 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month))
            {
                date = new DateOnly(year, month, day);
                return true;
            }
        }
        else if (cell.ValueKind == JsonValueKind.String)
        {
            var s = cell.GetString();
            if (!string.IsNullOrWhiteSpace(s))
            {
                if (DateOnly.TryParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                    return true;
                if (DateOnly.TryParseExact(s[..Math.Min(10, s.Length)], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                    return true;
            }
        }

        return false;
    }

    private static string? ReadString(JsonElement[] row, int index)
    {
        if (index < 0 || index >= row.Length)
            return null;

        var cell = row[index];
        return cell.ValueKind == JsonValueKind.String ? cell.GetString() : cell.ToString();
    }

    internal static (string ResourceName, string ResourceType) ParseArmResourceId(string resourceId)
    {
        if (string.IsNullOrWhiteSpace(resourceId))
            return ("Unknown", "Unknown");

        var segments = resourceId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var name = segments.Length > 0 ? segments[^1] : resourceId;

        var providersIdx = Array.FindIndex(segments, s => s.Equals("providers", StringComparison.OrdinalIgnoreCase));
        if (providersIdx >= 0 && providersIdx + 2 < segments.Length)
        {
            // e.g. providers / Microsoft.Sql / servers / myserver / databases / mydb
            // -> Microsoft.Sql/servers/databases
            var ns = segments[providersIdx + 1];
            var typeParts = new List<string> { ns };
            for (var i = providersIdx + 2; i < segments.Length; i += 2)
            {
                typeParts.Add(segments[i]);
            }
            return (name, string.Join('/', typeParts));
        }

        return (name, "Azure resource");
    }

    private sealed class CurrencyTracker
    {
        public string? Currency { get; private set; }

        public bool TryAccept(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return true;

            var trimmed = candidate.Trim().ToUpperInvariant();
            if (Currency is null)
            {
                Currency = trimmed;
                return true;
            }

            return string.Equals(Currency, trimmed, StringComparison.Ordinal);
        }
    }

    private sealed record ParsedTablePage(
        IReadOnlyList<string> Columns,
        IReadOnlyList<JsonElement[]> Rows,
        string? NextLink);

    private sealed record PagedQueryOutcome(
        IReadOnlyList<ParsedTablePage> Pages,
        bool Truncated,
        AzureCostFetchResult? Failure)
    {
        public static PagedQueryOutcome Success(IReadOnlyList<ParsedTablePage> pages, bool truncated) =>
            new(pages, truncated, null);

        public static PagedQueryOutcome Failed(AzureCostFetchResult failure) =>
            new([], false, failure);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Azure Cost Management usage query response is missing expected columns.")]
    private static partial void LogUsageResponseMissingColumns(ILogger logger);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Azure Cost Management returned multiple currencies for resource group {ResourceGroup}.")]
    private static partial void LogMultipleCurrencies(ILogger logger, string resourceGroup);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "Azure Cost Management forecast returned non-OK status {Status}; continuing without forecast.")]
    private static partial void LogForecastNonOkStatus(ILogger logger, AzureCostStatusKind status);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Azure Cost Management forecast failed; continuing without forecast.")]
    private static partial void LogForecastFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Azure Cost Management request failed.")]
    private static partial void LogRequestFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "Azure Cost Management query returned HTTP {StatusCode} (status={MappedStatus}, retryAfterSeconds={RetryAfterSeconds}).")]
    private static partial void LogQueryHttpFailure(ILogger logger, int statusCode, AzureCostStatusKind mappedStatus, double? retryAfterSeconds);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "Failed to parse Azure Cost Management response payload.")]
    private static partial void LogPayloadParseFailed(ILogger logger);

    [LoggerMessage(EventId = 8, Level = LogLevel.Warning, Message = "Rejected Azure Cost Management nextLink pointing to disallowed host or scheme.")]
    private static partial void LogDisallowedNextLink(ILogger logger);
}
