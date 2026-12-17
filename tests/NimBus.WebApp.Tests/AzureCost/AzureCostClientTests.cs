#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.WebApp.Services.AzureCost;

namespace NimBus.WebApp.Tests.AzureCost;

[TestClass]
public class AzureCostClientTests
{
    private const string SubId = "11111111-2222-3333-4444-555555555555";
    private const string RgName = "rg-nimbus-prod";
    private static readonly DateTimeOffset MidMonthNow = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task FetchResourceGroupCostAsync_ParsesSingleCombinedUsageQueryAndForecastAndSetsClientType()
    {
        var queryCalls = 0;
        var clientTypeHeaders = new List<string?>();

        var handler = new StubHttpHandler((req, _) =>
        {
            clientTypeHeaders.Add(req.Headers.TryGetValues("ClientType", out var vals) ? vals.FirstOrDefault() : null);

            var url = req.RequestUri!.ToString();
            if (url.Contains("/forecast?", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """
                {
                  "properties": {
                    "columns": [
                      { "name": "PreTaxCost" },
                      { "name": "UsageDate" },
                      { "name": "Currency" }
                    ],
                    "rows": [
                      [200.50, 20261211, "USD"],
                      [207.70, 20261231, "USD"]
                    ]
                  }
                }
                """);
            }

            queryCalls++;
            var body = req.Content!.ReadAsStringAsync(CancellationToken.None).Result;
            Assert.IsTrue(body.Contains("\"granularity\":\"Daily\"", StringComparison.Ordinal));
            Assert.IsTrue(body.Contains("\"name\":\"ResourceId\"", StringComparison.Ordinal));
            Assert.IsTrue(body.Contains("\"name\":\"ServiceName\"", StringComparison.Ordinal));

            // One row in settled window (2026-11-20), one in MTD+settled (2026-12-05), one in lag window (2026-12-11)
            return JsonResponse(HttpStatusCode.OK, """
            {
              "properties": {
                "columns": [
                  { "name": "PreTaxCost" },
                  { "name": "UsageDate" },
                  { "name": "ResourceId" },
                  { "name": "ServiceName" },
                  { "name": "Currency" }
                ],
                "rows": [
                  [50.00, 20261120, "/subscriptions/11111111-2222-3333-4444-555555555555/resourceGroups/rg-nimbus-prod/providers/Microsoft.ServiceBus/namespaces/sb-nimbus-prod", "Service Bus", "USD"],
                  [30.00, 20261205, "/subscriptions/11111111-2222-3333-4444-555555555555/resourceGroups/rg-nimbus-prod/providers/Microsoft.Sql/servers/sql-nimbus/databases/MessageDatabase", "SQL Database", "USD"],
                  [10.00, 20261211, "/subscriptions/11111111-2222-3333-4444-555555555555/resourceGroups/rg-nimbus-prod/providers/Microsoft.ServiceBus/namespaces/sb-nimbus-prod", "Service Bus", "USD"]
                ]
              }
            }
            """);
        });

        var client = CreateClient(handler);
        var result = await client.FetchResourceGroupCostAsync(SubId, RgName, "ActualCost", MidMonthNow, CancellationToken.None);

        Assert.AreEqual(1, queryCalls, "Usage should be fetched in a single combined query.");
        Assert.IsTrue(clientTypeHeaders.Count == 2 && clientTypeHeaders.All(h => h == AzureCostClient.ClientTypeHeaderValue));
        Assert.AreEqual(AzureCostStatusKind.Ok, result.Status);
        Assert.IsTrue(result.HasData);
        Assert.IsFalse(result.Truncated);
        Assert.AreEqual("USD", result.Currency);
        Assert.AreEqual(40.00m, result.MonthToDate);      // Dec 5 (30) + Dec 11 (10)
        Assert.AreEqual(90.00m, result.Last30DaysTotal);  // Nov 20 (50) + Dec 5 (30) + Dec 11 (10)
        Assert.AreEqual(80.00m, result.SettledWindowCost); // Nov 20 (50) + Dec 5 (30), excludes Dec 10 & Dec 11
        Assert.AreEqual(28, result.SettledWindowDays);
        Assert.AreEqual(408.20m, result.ForecastMonthEnd);
        Assert.AreEqual(30, result.DailySeries.Count);
        Assert.AreEqual(2, result.ByService.Count);
        Assert.AreEqual("Service Bus", result.ByService[0].ServiceName);
        Assert.AreEqual(AzureCostCategories.ServiceBus, result.ByService[0].Category);
        Assert.AreEqual(2, result.ByResource.Count);
        Assert.AreEqual("sb-nimbus-prod", result.ByResource[0].ResourceName);
        Assert.AreEqual("Microsoft.ServiceBus/namespaces", result.ByResource[0].ResourceType);
        Assert.AreEqual(60.00m, result.ByResource[0].Last30Days);
        Assert.AreEqual(10.00m, result.ByResource[0].MonthToDate);
        Assert.IsFalse(result.ByResource[0].Excluded);
        Assert.AreEqual("MessageDatabase", result.ByResource[1].ResourceName);
        Assert.AreEqual("Microsoft.Sql/servers/databases", result.ByResource[1].ResourceType);
        Assert.AreEqual(30.00m, result.ByResource[1].Last30Days);
        Assert.AreEqual(30.00m, result.ByResource[1].MonthToDate);
        Assert.IsNotNull(result.UsageEntries);
        Assert.AreEqual(3, result.UsageEntries.Count);
        Assert.AreEqual(new DateOnly(2026, 12, 11), result.AsOfUtcDate);
    }

    [TestMethod]
    public async Task FetchResourceGroupCostAsync_SkipsForecastOnLastDayOfMonth()
    {
        var forecastCalled = false;
        var handler = new StubHttpHandler((req, _) =>
        {
            if (req.RequestUri!.ToString().Contains("/forecast?", StringComparison.Ordinal))
            {
                forecastCalled = true;
                return JsonResponse(HttpStatusCode.InternalServerError, "{}");
            }
            var body = req.Content!.ReadAsStringAsync(CancellationToken.None).Result;
            if (body.Contains("\"granularity\":\"Daily\"", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """
                {
                  "properties": {
                    "columns": [{ "name": "PreTaxCost" }, { "name": "UsageDate" }, { "name": "ServiceName" }, { "name": "Currency" }],
                    "rows": [[125.00, 20261231, "Service Bus", "EUR"]]
                  }
                }
                """);
            }
            return JsonResponse(HttpStatusCode.OK, """
            {
              "properties": {
                "columns": [{ "name": "PreTaxCost" }, { "name": "ResourceId" }, { "name": "ServiceName" }, { "name": "Currency" }],
                "rows": []
              }
            }
            """);
        });

        var lastDay = new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero);
        var result = await CreateClient(handler).FetchResourceGroupCostAsync(SubId, RgName, "ActualCost", lastDay, CancellationToken.None);

        Assert.IsFalse(forecastCalled);
        Assert.AreEqual(AzureCostStatusKind.Ok, result.Status);
        Assert.AreEqual(125.00m, result.ForecastMonthEnd);
    }

    [TestMethod]
    public async Task FetchResourceGroupCostAsync_ForecastFailureStillReturnsUsage()
    {
        var handler = new StubHttpHandler((req, _) =>
        {
            if (req.RequestUri!.ToString().Contains("/forecast?", StringComparison.Ordinal))
                return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"code":"ForecastNotAvailable"}}""");

            var body = req.Content!.ReadAsStringAsync(CancellationToken.None).Result;
            if (body.Contains("\"granularity\":\"Daily\"", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """
                {
                  "properties": {
                    "columns": [{ "name": "PreTaxCost" }, { "name": "UsageDate" }, { "name": "ServiceName" }, { "name": "Currency" }],
                    "rows": [[25.00, 20261205, "Service Bus", "USD"]]
                  }
                }
                """);
            }
            return JsonResponse(HttpStatusCode.OK, """
            {
              "properties": {
                "columns": [{ "name": "PreTaxCost" }, { "name": "ResourceId" }, { "name": "ServiceName" }, { "name": "Currency" }],
                "rows": []
              }
            }
            """);
        });

        var result = await CreateClient(handler).FetchResourceGroupCostAsync(SubId, RgName, "ActualCost", MidMonthNow, CancellationToken.None);

        Assert.AreEqual(AzureCostStatusKind.Ok, result.Status);
        Assert.AreEqual(25.00m, result.MonthToDate);
        Assert.IsNull(result.ForecastMonthEnd);
    }

    [TestMethod]
    public async Task FetchResourceGroupCostAsync_EmptyRowsReturnsOkWithHasDataFalse()
    {
        var handler = new StubHttpHandler((_, _) => JsonResponse(HttpStatusCode.OK, """
        {
          "properties": {
            "columns": [{ "name": "PreTaxCost" }, { "name": "UsageDate" }, { "name": "ServiceName" }, { "name": "ResourceId" }, { "name": "Currency" }],
            "rows": []
          }
        }
        """));

        var result = await CreateClient(handler).FetchResourceGroupCostAsync(SubId, RgName, "ActualCost", MidMonthNow, CancellationToken.None);

        Assert.AreEqual(AzureCostStatusKind.Ok, result.Status);
        Assert.IsFalse(result.HasData);
        Assert.IsNull(result.Currency);
        Assert.AreEqual(0m, result.MonthToDate);
    }

    [TestMethod]
    public async Task FetchResourceGroupCostAsync_SetsTruncatedWhenExceedingMaxPages()
    {
        var pageCalls = 0;
        var handler = new StubHttpHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/forecast?", StringComparison.Ordinal))
                return JsonResponse(HttpStatusCode.OK, """{"properties":{"columns":[{"name":"PreTaxCost"}],"rows":[]}}""");

            var body = req.Content!.ReadAsStringAsync(CancellationToken.None).Result;
            if (body.Contains("\"granularity\":\"Daily\"", StringComparison.Ordinal))
            {
                pageCalls++;
                return JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "properties": {
                    "nextLink": "https://management.azure.com/subscriptions/{{SubId}}/resourceGroups/{{RgName}}/providers/Microsoft.CostManagement/query?api-version=2023-11-01&skip={{pageCalls}}",
                    "columns": [{ "name": "PreTaxCost" }, { "name": "UsageDate" }, { "name": "ServiceName" }, { "name": "Currency" }],
                    "rows": [[1.00, 20261205, "Service Bus", "USD"]]
                  }
                }
                """);
            }
            return JsonResponse(HttpStatusCode.OK, """{"properties":{"columns":[{"name":"PreTaxCost"},{"name":"ResourceId"},{"name":"ServiceName"},{"name":"Currency"}],"rows":[]}}""");
        });

        var result = await CreateClient(handler).FetchResourceGroupCostAsync(SubId, RgName, "ActualCost", MidMonthNow, CancellationToken.None);

        Assert.AreEqual(AzureCostClient.MaxPages, pageCalls);
        Assert.AreEqual(AzureCostStatusKind.Ok, result.Status);
        Assert.IsTrue(result.Truncated);
    }

    [TestMethod]
    public async Task FetchResourceGroupCostAsync_RejectsOffHostNextLink()
    {
        var handler = new StubHttpHandler((_, _) => JsonResponse(HttpStatusCode.OK, """
        {
          "properties": {
            "nextLink": "https://evil.example.com/steal-token",
            "columns": [{ "name": "PreTaxCost" }, { "name": "UsageDate" }, { "name": "ServiceName" }, { "name": "Currency" }],
            "rows": [[1.00, 20261205, "Service Bus", "USD"]]
          }
        }
        """));

        var result = await CreateClient(handler).FetchResourceGroupCostAsync(SubId, RgName, "ActualCost", MidMonthNow, CancellationToken.None);

        Assert.AreEqual(AzureCostStatusKind.Error, result.Status);
    }

    [TestMethod]
    public async Task FetchResourceGroupCostAsync_RejectsMixedCurrencies()
    {
        var handler = new StubHttpHandler((req, _) =>
        {
            var body = req.Content!.ReadAsStringAsync(CancellationToken.None).Result;
            if (body.Contains("\"granularity\":\"Daily\"", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """
                {
                  "properties": {
                    "columns": [{ "name": "PreTaxCost" }, { "name": "UsageDate" }, { "name": "ServiceName" }, { "name": "Currency" }],
                    "rows": [
                      [10.00, 20261205, "Service Bus", "USD"],
                      [10.00, 20261206, "SQL Database", "EUR"]
                    ]
                  }
                }
                """);
            }
            return JsonResponse(HttpStatusCode.OK, """{"properties":{"columns":[{"name":"PreTaxCost"},{"name":"ResourceId"}],"rows":[]}}""");
        });

        var result = await CreateClient(handler).FetchResourceGroupCostAsync(SubId, RgName, "ActualCost", MidMonthNow, CancellationToken.None);

        Assert.AreEqual(AzureCostStatusKind.Error, result.Status);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, """{"error":{"code":"RBACAccessDenied"}}""", AzureCostStatusKind.Forbidden)]
    [DataRow(HttpStatusCode.Forbidden, """{"error":{"code":"AuthorizationFailed"}}""", AzureCostStatusKind.Forbidden)]
    [DataRow(HttpStatusCode.Forbidden, """{"error":{"code":"AccountCostDisabled"}}""", AzureCostStatusKind.CostDisabled)]
    [DataRow(HttpStatusCode.BadRequest, """{"error":{"code":"Unauthorized","message":"CSP subscription cost visibility is disabled"}}""", AzureCostStatusKind.Error)]
    [DataRow(HttpStatusCode.Unauthorized, """{"error":{"code":"Unauthorized","message":"CSP subscription cost visibility is disabled"}}""", AzureCostStatusKind.CostDisabled)]
    [DataRow(HttpStatusCode.Conflict, """{"error":{"code":"MissingSubscriptionRegistration"}}""", AzureCostStatusKind.ProviderNotRegistered)]
    [DataRow(HttpStatusCode.InternalServerError, """{"error":{"code":"InternalError"}}""", AzureCostStatusKind.Error)]
    public async Task FetchResourceGroupCostAsync_MapsArmErrorCodes(HttpStatusCode statusCode, string body, AzureCostStatusKind expected)
    {
        var handler = new StubHttpHandler((_, _) => JsonResponse(statusCode, body));

        var result = await CreateClient(handler).FetchResourceGroupCostAsync(SubId, RgName, "ActualCost", MidMonthNow, CancellationToken.None);

        Assert.AreEqual(expected, result.Status);
    }

    [TestMethod]
    public async Task FetchResourceGroupCostAsync_ReadsCostManagementQpuAndClientTypeRetryAfterHeaders()
    {
        var handler = new StubHttpHandler((_, _) =>
        {
            var resp = JsonResponse(HttpStatusCode.TooManyRequests, """{"error":{"code":"429"}}""");
            resp.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.costmanagement-entity-retry-after", "600");
            resp.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.costmanagement-clienttype-retry-after", "2100");
            resp.Headers.TryAddWithoutValidation("Retry-After", "120");
            return resp;
        });

        var result = await CreateClient(handler).FetchResourceGroupCostAsync(SubId, RgName, "ActualCost", MidMonthNow, CancellationToken.None);

        Assert.AreEqual(AzureCostStatusKind.Throttled, result.Status);
        Assert.AreEqual(TimeSpan.FromSeconds(2100), result.RetryAfter);
    }

    [TestMethod]
    public async Task FetchResourceGroupCostAsync_Throttled_EmitsStructuredQueryHttpFailureWarning()
    {
        var handler = new StubHttpHandler((_, _) =>
        {
            var resp = JsonResponse(HttpStatusCode.TooManyRequests, """{"error":{"code":"429"}}""");
            resp.Headers.TryAddWithoutValidation("Retry-After", "120");
            return resp;
        });
        var logger = new CapturingLogger();
        var client = new AzureCostClient(new HttpClient(handler) { BaseAddress = new Uri(AzureCostOptions.ArmBaseUrl) }, logger);

        var result = await client.FetchResourceGroupCostAsync(SubId, RgName, "ActualCost", MidMonthNow, CancellationToken.None);

        Assert.AreEqual(AzureCostStatusKind.Throttled, result.Status);
        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.AreEqual(6, warning.EventId.Id);
        Assert.AreEqual(429, warning.GetProperty("StatusCode"));
        Assert.AreEqual(AzureCostStatusKind.Throttled, warning.GetProperty("MappedStatus"));
        Assert.AreEqual(120d, warning.GetProperty("RetryAfterSeconds"));
    }

    [TestMethod]
    [DataRow("Azure Container Apps", AzureCostCategories.Compute)]
    [DataRow("Container Registry", AzureCostCategories.Storage)]
    [DataRow("Service Bus", AzureCostCategories.ServiceBus)]
    [DataRow("SQL Database", AzureCostCategories.Database)]
    [DataRow("Log Analytics", AzureCostCategories.Observability)]
    [DataRow("Unmapped Service", AzureCostCategories.Other)]
    public void MapService_CategorizesContainerAppsAndCoreAzureServices(string serviceName, string expectedCategory)
    {
        Assert.AreEqual(expectedCategory, AzureCostCategories.MapService(serviceName));
    }

    private static AzureCostClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri(AzureCostOptions.ArmBaseUrl) }, NullLogger<AzureCostClient>.Instance);

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request, cancellationToken));
    }

    private sealed record LogRecord(LogLevel Level, EventId EventId, Exception? Exception, string Message, IReadOnlyList<KeyValuePair<string, object?>> Properties)
    {
        public object? GetProperty(string key) => Properties.LastOrDefault(kv => kv.Key == key).Value;
    }

    private sealed class CapturingLogger : ILogger<AzureCostClient>
    {
        public List<LogRecord> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var props = state is IEnumerable<KeyValuePair<string, object?>> pairs ? pairs.ToList() : [];
            Entries.Add(new LogRecord(logLevel, eventId, exception, formatter(state, exception), props));
        }
    }
}
