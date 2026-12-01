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
    /// <summary>
    /// The outbox depth query. Pending rows wait for the dispatcher; parked rows have given up and
    /// wait for an operator. It is a committed read, like the outbox's own pending count: the
    /// dispatcher claims and marks rows in short transactions, and a dirty read could show a row as
    /// gone before that change commits. The WHERE clause matches the outbox's filtered indexes, so
    /// dispatched history is not scanned.
    /// </summary>
    public const string OutboxDepthSql = """
        SELECT
            COUNT_BIG(CASE WHEN [ParkedAtUtc] IS NULL THEN 1 END) AS [Pending],
            COUNT_BIG(CASE WHEN [ParkedAtUtc] IS NOT NULL THEN 1 END) AS [Parked],
            DATEDIFF_BIG(millisecond,
                MIN(CASE WHEN [ParkedAtUtc] IS NULL THEN [CreatedAtUtc] END),
                SYSUTCDATETIME()) AS [OldestPendingAgeMs]
        FROM [nimbus].[OutboxMessages]
        WHERE [DispatchedAtUtc] IS NULL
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
                return Results.BadRequest(new { error = LoadTestSettings.RunIdRule });

            var rows = await RunCustomers(db, runId).ToListAsync(cancellationToken);
            var outbox = await ReadOutboxDepthAsync(db, cancellationToken);
            return Results.Ok(ErpLoadTestReport.From(runId, rows, outbox, details == true));
        });

        return group;
    }

    /// <summary>
    /// The ERP customers of a run: those whose name carries the run's prefix, and any other customer
    /// of the same CRM accounts, so a second customer under a different name still counts as a
    /// duplicate.
    /// </summary>
    public static IQueryable<ErpLoadTestRow> RunCustomers(ErpDbContext db, string runId)
    {
        ArgumentNullException.ThrowIfNull(db);
        var prefix = LoadTestSettings.NamePrefix(runId);
        var runAccounts = db.Customers
            .Where(c => c.LegalName.StartsWith(prefix) && c.CrmAccountId != null)
            .Select(c => c.CrmAccountId);
        return db.Customers.AsNoTracking()
            .Where(c => c.LegalName.StartsWith(prefix) || runAccounts.Contains(c.CrmAccountId))
            .Select(c => new ErpLoadTestRow(c.Id, c.CrmAccountId, c.LegalName));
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

/// <summary>An ERP customer and the CRM account it names, for the tool to match against crm-api's links.</summary>
public sealed record ErpLoadTestLink(Guid CustomerId, Guid? CrmAccountId);

/// <summary>A run's ERP customers: how many per CRM account, and the name each ended with.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Customers">The run's ERP customers (see <see cref="LoadTestEndpoints.RunCustomers"/>).</param>
/// <param name="CrmAccounts">Distinct CRM accounts those customers belong to.</param>
/// <param name="DuplicateAccounts">CRM accounts with more than one ERP customer.</param>
/// <param name="WithoutCrmAccount">Customers that name no CRM account.</param>
/// <param name="DuplicateAccountSample">Up to 20 of the duplicated CRM account ids.</param>
/// <param name="Outbox">The outbox depth when the report was read.</param>
/// <param name="Links">Every customer with the CRM account it names.</param>
/// <param name="Versions">With <c>details=true</c>: per CRM account, the name its customer ended with.</param>
public sealed record ErpLoadTestReport(
    string RunId,
    int Customers,
    int CrmAccounts,
    int DuplicateAccounts,
    int WithoutCrmAccount,
    IReadOnlyList<Guid> DuplicateAccountSample,
    OutboxDepth Outbox,
    IReadOnlyList<ErpLoadTestLink> Links,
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
            rows.Select(r => new ErpLoadTestLink(r.CustomerId, r.CrmAccountId)).ToList(),
            details ? byAccount.ToDictionary(g => g.Key, g => g.First().LegalName) : null);
    }
}
