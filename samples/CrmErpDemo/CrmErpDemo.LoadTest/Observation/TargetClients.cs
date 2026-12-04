using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CrmErpDemo.Contracts.LoadTest;
using CrmErpDemo.Contracts.Security;
using CrmErpDemo.LoadTest.Targets;

namespace CrmErpDemo.LoadTest.Observation;

/// <summary>HttpClients for a profile's three services.</summary>
internal static class TargetHttp
{
    /// <summary>The header nimbus-ops reads a dashboard token from.</summary>
    public const string DashboardTokenHeader = "X-NimBus-Dashboard-Token";

    /// <summary>JSON as the ASP.NET Core services write it: camelCase, case-insensitive.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// A client with a bounded connection pool: at most <paramref name="maxConnections"/> connections,
    /// so the tool cannot open sockets without limit when the target slows down.
    /// </summary>
    public static HttpClient Create(Uri baseAddress, int maxConnections, TimeSpan timeout, string? headerName = null, string? headerValue = null)
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = maxConnections,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        var client = new HttpClient(handler, disposeHandler: true) { BaseAddress = baseAddress, Timeout = timeout };
        if (headerName is not null && !string.IsNullOrEmpty(headerValue))
            client.DefaultRequestHeaders.Add(headerName, headerValue);
        return client;
    }

    /// <summary>A client for crm-api or erp-api, presenting the demo service key when the profile has one.</summary>
    public static HttpClient ForApi(Uri baseAddress, TargetProfile profile, int maxConnections, TimeSpan timeout) =>
        Create(baseAddress, maxConnections, timeout, DemoSignIn.ServiceKeyHeader, profile.ServiceKey);

    /// <summary>A client for nimbus-ops, presenting the dashboard token when the profile has one.</summary>
    public static HttpClient ForNimbusOps(TargetProfile profile) =>
        Create(profile.NimbusOps, 4, TimeSpan.FromSeconds(30), DashboardTokenHeader, profile.DashboardToken);
}

/// <summary>The Monitor feed's current state.</summary>
internal sealed record MonitorStatus(string? Environment, bool Stale, IReadOnlyList<EndpointOutcome> Endpoints);

/// <summary>One minute of the Monitor feed's last-hour series.</summary>
internal sealed record MonitorMinute(DateTimeOffset Timestamp, long Published, long Handled, long Failed);

/// <summary>The nimbus-ops Monitor feed (<c>/api/v1/monitor/feed/*</c>).</summary>
internal sealed class MonitorFeedClient(HttpClient http)
{
    /// <summary>Reads <c>/api/v1/monitor/feed/status</c>.</summary>
    public async Task<MonitorStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var dto = await GetAsync<StatusDto>("api/v1/monitor/feed/status", cancellationToken);
        var endpoints = (dto.Endpoints ?? [])
            .Where(e => e.Status?.EndpointId is not null)
            .Select(e => new EndpointOutcome(
                e.Status!.EndpointId!,
                (long)e.Status.FailedCount,
                (long)e.Status.DeferredCount,
                (long)e.Status.PendingCount,
                (long)e.Status.DeadletterCount,
                e.BlockedSessionCount))
            .ToList();
        return new MonitorStatus(dto.Environment, dto.Stale, endpoints);
    }

    /// <summary>Reads the per-minute series of <c>/api/v1/monitor/feed/metrics</c>.</summary>
    public async Task<(DateTimeOffset GeneratedAt, IReadOnlyList<MonitorMinute> LastHour)> GetMetricsAsync(CancellationToken cancellationToken)
    {
        var dto = await GetAsync<MetricsDto>("api/v1/monitor/feed/metrics", cancellationToken);
        var minutes = (dto.LastHour ?? [])
            .Select(p => DateTimeOffset.TryParse(p.Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                ? new MonitorMinute(at, p.Published, p.Handled, p.Failed)
                : null)
            .OfType<MonitorMinute>()
            .ToList();
        return (dto.GeneratedAtUtc, minutes);
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri(path, UriKind.Relative), cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new LoadTestException(
                $"nimbus-ops answered {(int)response.StatusCode} for the Monitor feed. Locally it needs the sign-in bypass " +
                "(the default AppHost run); in Azure set the profile's DashboardToken.");
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(TargetHttp.Json, cancellationToken)
            ?? throw new LoadTestException($"nimbus-ops returned an empty body for {path}.");
    }

    private sealed record StatusDto(string? Environment, bool Stale, List<EndpointDto>? Endpoints);

    private sealed record EndpointDto(StatusCountDto? Status, long? BlockedSessionCount);

    private sealed record StatusCountDto(string? EndpointId, double FailedCount, double DeferredCount, double PendingCount, double DeadletterCount);

    private sealed record MetricsDto(DateTimeOffset GeneratedAtUtc, List<PointDto>? LastHour);

    private sealed record PointDto(string? Timestamp, long Published, long Handled, long Failed);
}

/// <summary>Rows in erp-api's outbox that have not reached the broker.</summary>
internal sealed record OutboxDepth(long Pending, long Parked, long? OldestPendingAgeMs);

/// <summary>The round-trip latency of one linked account.</summary>
internal sealed record CrmLatency(long Sequence, double LatencyMs);

/// <summary>A CRM account of the run and the ERP customer crm-api has linked it to (null when unlinked).</summary>
internal sealed record CrmLink(Guid AccountId, Guid? ErpCustomerId);

/// <summary>An ERP customer of the run and the CRM account erp-api holds for it (null when it names none).</summary>
internal sealed record ErpLink(Guid CustomerId, Guid? CrmAccountId);

/// <summary>crm-api's view of a run.</summary>
internal sealed record CrmRunReport(
    string RunId, int Created, int Linked, IReadOnlyList<CrmLatency> Latencies, IReadOnlyList<CrmLink> Links);

/// <summary>erp-api's view of a run.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Customers">The run's ERP customers.</param>
/// <param name="CrmAccounts">Distinct CRM accounts those customers belong to.</param>
/// <param name="DuplicateAccounts">CRM accounts with more than one ERP customer.</param>
/// <param name="WithoutCrmAccount">Customers that name no CRM account.</param>
/// <param name="DuplicateAccountSample">Some of the duplicated CRM account ids.</param>
/// <param name="Outbox">The outbox depth when the report was read.</param>
/// <param name="Links">Every customer with the CRM account it names.</param>
/// <param name="Versions">When asked for: per CRM account, the name its customer ended with.</param>
internal sealed record ErpRunReport(
    string RunId, int Customers, int CrmAccounts, int DuplicateAccounts, int WithoutCrmAccount,
    IReadOnlyList<Guid> DuplicateAccountSample, OutboxDepth Outbox, IReadOnlyList<ErpLink> Links,
    IReadOnlyDictionary<Guid, string>? Versions = null);

/// <summary>The load-test routes on crm-api and erp-api, and their demo reset.</summary>
internal sealed class TargetApiClient(HttpClient crm, HttpClient erp)
{
    private static readonly Uri InfoPath = new(LoadTestSettings.RoutePrefix.TrimStart('/'), UriKind.Relative);

    /// <summary>
    /// Reads <c>GET /api/admin/load-test</c> from both APIs. A 404 means the AppHost runs without
    /// <c>NIMBUS_LOADTEST=true</c>, and the tool refuses to run.
    /// </summary>
    public async Task<LoadTestTargetInfo> EnsureEnabledAsync(CancellationToken cancellationToken)
    {
        var info = await GetInfoAsync(crm, "crm-api", cancellationToken);
        await GetInfoAsync(erp, "erp-api", cancellationToken);
        return info;
    }

    /// <summary>erp-api's outbox depth (polled every sample).</summary>
    public async Task<OutboxDepth> GetOutboxAsync(CancellationToken cancellationToken) =>
        await erp.GetFromJsonAsync<OutboxDepth>($"{RouteBase}/outbox", TargetHttp.Json, cancellationToken)
            ?? throw new LoadTestException("erp-api returned an empty outbox depth.");

    /// <summary>crm-api's view of a run (one table scan; read once, after the drain).</summary>
    public async Task<CrmRunReport> GetCrmRunAsync(string runId, CancellationToken cancellationToken) =>
        await crm.GetFromJsonAsync<CrmRunReport>($"{RouteBase}/{runId}", TargetHttp.Json, cancellationToken)
            ?? throw new LoadTestException("crm-api returned an empty run report.");

    /// <summary>erp-api's view of a run; with <paramref name="versions"/>, also the name each customer ended with.</summary>
    public async Task<ErpRunReport> GetErpRunAsync(string runId, CancellationToken cancellationToken, bool versions = false) =>
        await erp.GetFromJsonAsync<ErpRunReport>($"{RouteBase}/{runId}{(versions ? "?details=true" : "")}", TargetHttp.Json, cancellationToken)
            ?? throw new LoadTestException("erp-api returned an empty run report.");

    /// <summary>
    /// Turns erp-api's error mode on or off (<c>PUT /api/admin/error-mode</c>, the demo's own switch):
    /// while it is on, the ERP adapter fails the given share of the messages it handles.
    /// </summary>
    public Task SetErpErrorModeAsync(bool enabled, string? reason, double? failureRate, CancellationToken cancellationToken) =>
        PutErpSwitchAsync("api/admin/error-mode", new { enabled, reason, failureRate }, cancellationToken);

    /// <summary>
    /// Turns erp-api's processing delay on or off (<c>PUT /api/admin/processing-delay</c>): while it
    /// is on, the ERP adapter holds every message for <paramref name="delayMs"/> before handling it.
    /// </summary>
    public Task SetErpProcessingDelayAsync(bool enabled, int delayMs, CancellationToken cancellationToken) =>
        PutErpSwitchAsync("api/admin/processing-delay", new { enabled, delayMs }, cancellationToken);

    private async Task PutErpSwitchAsync(string path, object body, CancellationToken cancellationToken)
    {
        using var response = await erp.PutAsJsonAsync(new Uri(path, UriKind.Relative), body, TargetHttp.Json, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new LoadTestException(
                $"erp-api answered {(int)response.StatusCode} to PUT {path}: {await response.Content.ReadAsStringAsync(cancellationToken)}");
        }
    }

    /// <summary>Calls the existing demo reset, <c>DELETE /api/admin/data</c>, on both APIs.</summary>
    public async Task<(string Crm, string Erp)> ResetAsync(CancellationToken cancellationToken)
    {
        return (await DeleteAsync(crm, "crm-api"), await DeleteAsync(erp, "erp-api"));

        async Task<string> DeleteAsync(HttpClient client, string service)
        {
            using var response = await client.DeleteAsync(new Uri("api/admin/data", UriKind.Relative), cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new LoadTestException($"{service} answered {(int)response.StatusCode} to the reset: {body}");
            return body;
        }
    }

    private static string RouteBase => LoadTestSettings.RoutePrefix.TrimStart('/');

    private static async Task<LoadTestTargetInfo> GetInfoAsync(HttpClient client, string service, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await client.GetAsync(InfoPath, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            throw new LoadTestException($"{service} is unreachable at {client.BaseAddress}: {exception.Message}", exception);
        }

        using (response)
        {
            // Where the API serves its web UI (Azure), an unmapped route falls back to index.html.
            var isJson = response.Content.Headers.ContentType?.MediaType?.EndsWith("json", StringComparison.OrdinalIgnoreCase) == true;
            if (response.StatusCode == HttpStatusCode.NotFound || (response.IsSuccessStatusCode && !isJson))
            {
                throw new LoadTestException(
                    $"{service} has no load-test routes ({(int)response.StatusCode} {response.Content.Headers.ContentType?.MediaType} at {client.BaseAddress}{InfoPath}). " +
                    "Start the AppHost with NIMBUS_LOADTEST=true.");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new LoadTestException($"{service} answered {(int)response.StatusCode}: check the profile's ServiceKey.");

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<LoadTestTargetInfo>(TargetHttp.Json, cancellationToken)
                ?? throw new LoadTestException($"{service} returned an empty load-test info.");
        }
    }
}
