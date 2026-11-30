using CrmErpDemo.Contracts.LoadTest;
using Microsoft.EntityFrameworkCore;

namespace Erp.Api.Endpoints;

/// <summary>
/// erp-api's load-test routes, mapped only with <c>LoadTest:Enabled</c>:
/// <c>GET /api/admin/load-test/outbox</c> (polled every 5 s) and
/// <c>GET /api/admin/load-test/{runId}</c> (read once, after the run has drained).
/// </summary>
public static class LoadTestEndpoints
{
    // Pending rows wait for the dispatcher; parked rows have given up and wait for an operator.
    // NOLOCK: a gauge polled every 5 s must neither wait behind nor skip the dispatcher's claims.
    private const string OutboxDepthSql = """
        SELECT
            CAST(COUNT_BIG(CASE WHEN [DispatchedAtUtc] IS NULL AND [ParkedAtUtc] IS NULL THEN 1 END) AS BIGINT) AS [Pending],
            CAST(COUNT_BIG(CASE WHEN [DispatchedAtUtc] IS NULL AND [ParkedAtUtc] IS NOT NULL THEN 1 END) AS BIGINT) AS [Parked],
            DATEDIFF_BIG(millisecond,
                MIN(CASE WHEN [DispatchedAtUtc] IS NULL AND [ParkedAtUtc] IS NULL THEN [CreatedAtUtc] END),
                SYSUTCDATETIME()) AS [OldestPendingAgeMs]
        FROM [nimbus].[OutboxMessages] WITH (NOLOCK)
        """;

    /// <summary>Maps the routes when the switch is on; returns null and maps nothing otherwise.</summary>
    public static RouteGroupBuilder? MapErpLoadTestEndpoints(this IEndpointRouteBuilder routes, IConfiguration configuration)
    {
        var group = routes.MapLoadTestGroup(configuration, "erp-api");
        if (group is null) return null;

        group.MapGet("/outbox", async (ErpDbContext db, CancellationToken cancellationToken) =>
            Results.Ok(await ReadOutboxDepthAsync(db, cancellationToken)));

        group.MapGet("/{runId}", async (string runId, bool? details, ErpDbContext db, CancellationToken cancellationToken) =>
        {
            if (!LoadTestSettings.IsValidRunId(runId))
                return Results.BadRequest(new { error = "runId must be 1 to 32 letters or digits." });

            var prefix = LoadTestSettings.NamePrefix(runId);
            var rows = await db.Customers.AsNoTracking()
                .Where(c => c.LegalName.StartsWith(prefix))
                .Select(c => new ErpLoadTestRow(c.Id, c.CrmAccountId, c.LegalName))
                .ToListAsync(cancellationToken);
            var outbox = await ReadOutboxDepthAsync(db, cancellationToken);
            return Results.Ok(ErpLoadTestReport.From(runId, rows, outbox, details == true));
        });

        return group;
    }

    private static async Task<OutboxDepth> ReadOutboxDepthAsync(ErpDbContext db, CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQueryRaw<OutboxDepthRow>(OutboxDepthSql).ToListAsync(cancellationToken);
        var row = rows[0];
        return new OutboxDepth(row.Pending, row.Parked, row.OldestPendingAgeMs);
    }

    // A plain class with setters: the shape EF Core's SqlQueryRaw maps an unmapped result type to.
    private sealed class OutboxDepthRow
    {
        public long Pending { get; set; }

        public long Parked { get; set; }

        public long? OldestPendingAgeMs { get; set; }
    }
}

/// <summary>Rows in erp-api's outbox that have not reached the broker.</summary>
/// <param name="Pending">Rows the dispatcher has yet to send.</param>
/// <param name="Parked">Rows the dispatcher gave up on.</param>
/// <param name="OldestPendingAgeMs">Age of the oldest pending row, or null when none is pending.</param>
public sealed record OutboxDepth(long Pending, long Parked, long? OldestPendingAgeMs);

/// <summary>One ERP customer a load-test run created.</summary>
public sealed record ErpLoadTestRow(Guid CustomerId, Guid? CrmAccountId, string LegalName);

/// <summary>A run's ERP customers: how many per CRM account, and the name each ended with.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Customers">ERP customers whose name carries the run's prefix.</param>
/// <param name="CrmAccounts">Distinct CRM accounts those customers belong to.</param>
/// <param name="DuplicateAccounts">CRM accounts with more than one ERP customer.</param>
/// <param name="WithoutCrmAccount">Customers that name no CRM account.</param>
/// <param name="DuplicateAccountSample">Up to 20 of the duplicated CRM account ids.</param>
/// <param name="Outbox">The outbox depth when the report was read.</param>
/// <param name="Versions">With <c>details=true</c>: per CRM account, the name its customer ended with.</param>
public sealed record ErpLoadTestReport(
    string RunId,
    int Customers,
    int CrmAccounts,
    int DuplicateAccounts,
    int WithoutCrmAccount,
    IReadOnlyList<Guid> DuplicateAccountSample,
    OutboxDepth Outbox,
    IReadOnlyDictionary<Guid, string>? Versions)
{
    /// <summary>Builds the report from the run's customer rows.</summary>
    public static ErpLoadTestReport From(string runId, IReadOnlyCollection<ErpLoadTestRow> rows, OutboxDepth outbox, bool details)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var byAccount = rows.Where(r => r.CrmAccountId is not null).GroupBy(r => r.CrmAccountId!.Value).ToList();
        var duplicates = byAccount.Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        return new ErpLoadTestReport(
            runId,
            rows.Count,
            byAccount.Count,
            duplicates.Count,
            rows.Count(r => r.CrmAccountId is null),
            duplicates.Take(20).ToList(),
            outbox,
            details ? byAccount.ToDictionary(g => g.Key, g => g.First().LegalName) : null);
    }
}
