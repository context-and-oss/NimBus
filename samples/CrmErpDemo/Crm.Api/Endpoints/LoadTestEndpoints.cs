using CrmErpDemo.Contracts.LoadTest;
using Microsoft.EntityFrameworkCore;

namespace Crm.Api.Endpoints;

/// <summary>
/// crm-api's load-test route, mapped only with <c>LoadTest:Enabled</c>:
/// <c>GET /api/admin/load-test/{runId}</c> answers how many accounts a run created, how many came
/// back linked to an ERP customer, and the round-trip latency of each. It scans the accounts table,
/// so the tool reads it once, after the run has drained.
/// </summary>
public static class LoadTestEndpoints
{
    /// <summary>Maps the routes when the switch is on; returns null and maps nothing otherwise.</summary>
    public static RouteGroupBuilder? MapCrmLoadTestEndpoints(this IEndpointRouteBuilder routes, IConfiguration configuration)
    {
        var group = routes.MapLoadTestGroup(configuration, "crm-api");
        if (group is null) return null;

        group.MapGet("/{runId}", async (string runId, CrmDbContext db, CancellationToken cancellationToken) =>
        {
            if (!LoadTestSettings.IsValidRunId(runId))
                return Results.BadRequest(new { error = "runId must be 1 to 32 letters or digits." });

            var prefix = LoadTestSettings.NamePrefix(runId);
            var rows = await db.Accounts.AsNoTracking()
                .Where(a => a.LegalName.StartsWith(prefix))
                .Select(a => new CrmLoadTestRow(a.LegalName, a.CreatedAt, a.UpdatedAt, a.ErpCustomerId))
                .ToListAsync(cancellationToken);
            return Results.Ok(CrmLoadTestReport.From(runId, rows));
        });

        return group;
    }
}

/// <summary>One CRM account a load-test run created.</summary>
public sealed record CrmLoadTestRow(string LegalName, DateTimeOffset CreatedAt, DateTimeOffset? UpdatedAt, Guid? ErpCustomerId);

/// <summary>The round-trip latency of one linked account: <c>UpdatedAt - CreatedAt</c>, both crm-api's clock.</summary>
/// <param name="Sequence">The transaction number from the account name.</param>
/// <param name="LatencyMs">Milliseconds from the account's insert to its ERP link.</param>
public sealed record CrmLoadTestLatency(long Sequence, double LatencyMs);

/// <summary>A run's CRM side: created, linked, and the latency of each linked account.</summary>
public sealed record CrmLoadTestReport(string RunId, int Created, int Linked, IReadOnlyList<CrmLoadTestLatency> Latencies)
{
    /// <summary>
    /// Builds the report. An account counts as linked once it has an ERP customer id; the link
    /// (<c>link-erp</c>) is the only write that sets <c>UpdatedAt</c> on a load-test account.
    /// </summary>
    public static CrmLoadTestReport From(string runId, IReadOnlyCollection<CrmLoadTestRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var latencies = new List<CrmLoadTestLatency>();
        var linked = 0;
        foreach (var row in rows)
        {
            if (row.ErpCustomerId is null) continue;
            linked++;
            if (row.UpdatedAt is { } updatedAt && LoadTestSettings.TryParseSequence(runId, row.LegalName, out var sequence))
                latencies.Add(new CrmLoadTestLatency(sequence, (updatedAt - row.CreatedAt).TotalMilliseconds));
        }

        latencies.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));
        return new CrmLoadTestReport(runId, rows.Count, linked, latencies);
    }
}
