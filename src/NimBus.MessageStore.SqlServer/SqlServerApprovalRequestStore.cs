using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.MessageStore.SqlServer;

/// <summary>
/// SQL Server implementation of <see cref="IApprovalRequestStore"/>: one row per request in
/// <c>ApprovalRequests</c> (migration 0035). The primary key finds a repeated request, and the
/// filtered unique index <c>UX_ApprovalRequests_Pending</c> lets a message hold one pending
/// request. <c>Version</c> is a GUID rewritten on every update and compared in the <c>WHERE</c>
/// clause.
/// </summary>
internal sealed class SqlServerApprovalRequestStore : IApprovalRequestStore
{
    private const int PrimaryKeyViolation = 2627;
    private const int UniqueIndexViolation = 2601;
    private const int CreateAttempts = 3;

    private const string Columns =
        "RequestId, EndpointId, EventId, SessionId, EventTypeId, MessageId, TenantId, Caller, ClientId, IsWorkload, " +
        "RequestedBy, IdempotencyKey, ContentHash, Summary, FieldsJson, State, CreatedAtUtc, UpdatedAtUtc, ExpiresAtUtc, " +
        "DecidedBy, DecidedAtUtc, Note, ValuesJson, OperationId, LeaseUntilUtc, Detail, PurgeAtUtc, Version";

    private readonly SqlServerStoreContext _context;

    public SqlServerApprovalRequestStore(SqlServerStoreContext context) => _context = context;

    private string Table => _context.Table("ApprovalRequests");

    public async Task<ApprovalRequestCreateResult> TryCreateApprovalRequest(ApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RequestId);

        for (var attempt = 0; attempt < CreateAttempts; attempt++)
        {
            // The same id takes precedence over the pending rule, so it is looked up first: an
            // insert that broke both rules would report only one of them.
            if (await GetApprovalRequest(request.RequestId) is { } same)
                return new ApprovalRequestCreateResult(ApprovalRequestCreateOutcome.Exists, same);

            var version = NewVersion();
            try
            {
                await using var conn = await _context.Open();
                await conn.ExecuteAsync(
                    $"INSERT INTO {Table} ({Columns}) VALUES ({string.Join(", ", Columns.Split(", ").Select(c => "@" + c))})",
                    Parameters(request, version),
                    commandTimeout: _context.CommandTimeout);
            }
            catch (SqlException e) when (e.Number == PrimaryKeyViolation)
            {
                // The same id raced in; the next pass returns it.
                continue;
            }
            catch (SqlException e) when (e.Number == UniqueIndexViolation)
            {
                if (await GetPending(request.EndpointId, request.EventId) is { } pending)
                    return new ApprovalRequestCreateResult(ApprovalRequestCreateOutcome.PendingExists, pending);

                // The pending request was decided meanwhile; try again.
                continue;
            }

            request.Version = version;
            return new ApprovalRequestCreateResult(ApprovalRequestCreateOutcome.Created, request.Clone());
        }

        throw new InvalidOperationException($"Approval request '{request.RequestId}' could not be stored: its message's pending request kept changing.");
    }

    public async Task<ApprovalRequest?> GetApprovalRequest(string requestId)
    {
        await using var conn = await _context.Open();
        var row = await conn.QuerySingleOrDefaultAsync<Row>(
            $"SELECT {Columns} FROM {Table} WHERE RequestId = @RequestId",
            new { RequestId = requestId },
            commandTimeout: _context.CommandTimeout);
        return row?.ToRequest();
    }

    public async Task<bool> TryUpdateApprovalRequest(ApprovalRequest request, string expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(request);
        var version = NewVersion();
        var parameters = Parameters(request, version);
        parameters.Add("ExpectedVersion", expectedVersion);

        var assignments = string.Join(", ", Columns.Split(", ").Where(c => c != "RequestId").Select(c => $"{c} = @{c}"));
        await using var conn = await _context.Open();
        var rows = await conn.ExecuteAsync(
            $"UPDATE {Table} SET {assignments} WHERE RequestId = @RequestId AND Version = @ExpectedVersion",
            parameters,
            commandTimeout: _context.CommandTimeout);
        if (rows == 0)
            return false;

        request.Version = version;
        return true;
    }

    public async Task<IReadOnlyList<ApprovalRequest>> ListApprovalRequests(ApprovalRequestQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit <= 0 || query.EndpointIds is { Count: 0 })
            return [];

        var where = new StringBuilder("1 = 1");
        var parameters = new DynamicParameters();
        parameters.Add("Limit", query.Limit);
        if (query.States.Count > 0)
        {
            where.Append(" AND State IN @States");
            parameters.Add("States", query.States.Select(s => s.ToString()).ToArray());
        }

        if (query.EndpointIds is { } endpoints)
        {
            where.Append(" AND EndpointId IN @EndpointIds");
            parameters.Add("EndpointIds", endpoints.ToArray());
        }

        if (query.EventId is not null)
        {
            where.Append(" AND EventId = @EventId");
            parameters.Add("EventId", query.EventId);
        }

        if (query.HasOperation is { } hasOperation)
            where.Append(hasOperation ? " AND OperationId IS NOT NULL" : " AND OperationId IS NULL");

        if (query.DecidedFromUtc is { } decidedFrom)
        {
            where.Append(" AND DecidedAtUtc >= @DecidedFrom");
            parameters.Add("DecidedFrom", decidedFrom, DbType.DateTime2);
        }

        if (query.AfterCreatedAtUtc is { } after)
        {
            // The keyset of the listing's order, with the tie-break in the collation it sorts by.
            where.Append(" AND (CreatedAtUtc > @AfterAt OR (CreatedAtUtc = @AfterAt AND RequestId COLLATE Latin1_General_BIN2 > @AfterId))");
            parameters.Add("AfterAt", after, DbType.DateTime2);
            parameters.Add("AfterId", query.AfterRequestId ?? string.Empty);
        }

        await using var conn = await _context.Open();
        // A binary collation orders ties by request id as the other providers do: ordinally.
        var rows = await conn.QueryAsync<Row>(
            $@"SELECT TOP (@Limit) {Columns} FROM {Table}
               WHERE {where}
               ORDER BY CreatedAtUtc, RequestId COLLATE Latin1_General_BIN2",
            parameters,
            commandTimeout: _context.CommandTimeout);
        return rows.Select(r => r.ToRequest()).ToList();
    }

    public async Task<bool> DeleteApprovalRequest(string requestId)
    {
        await using var conn = await _context.Open();
        return await conn.ExecuteAsync(
            $"DELETE FROM {Table} WHERE RequestId = @RequestId",
            new { RequestId = requestId },
            commandTimeout: _context.CommandTimeout) > 0;
    }

    public async Task<int> PurgeExpiredApprovalRequests(DateTime nowUtc, int limit)
    {
        if (limit <= 0)
            return 0;

        var parameters = new DynamicParameters();
        parameters.Add("Limit", limit);
        parameters.Add("Now", nowUtc, DbType.DateTime2);
        await using var conn = await _context.Open();
        return await conn.ExecuteAsync(
            $"DELETE TOP (@Limit) FROM {Table} WHERE PurgeAtUtc < @Now",
            parameters,
            commandTimeout: _context.CommandTimeout);
    }

    private async Task<ApprovalRequest?> GetPending(string endpointId, string eventId)
    {
        await using var conn = await _context.Open();
        var row = await conn.QueryFirstOrDefaultAsync<Row>(
            $"SELECT {Columns} FROM {Table} WHERE EndpointId = @EndpointId AND EventId = @EventId AND State = N'Pending'",
            new { EndpointId = endpointId, EventId = eventId },
            commandTimeout: _context.CommandTimeout);
        return row?.ToRequest();
    }

    private static DynamicParameters Parameters(ApprovalRequest r, string version)
    {
        var p = new DynamicParameters();
        p.Add("RequestId", r.RequestId);
        p.Add("EndpointId", r.EndpointId ?? string.Empty);
        p.Add("EventId", r.EventId ?? string.Empty);
        p.Add("SessionId", r.SessionId);
        p.Add("EventTypeId", r.EventTypeId ?? string.Empty);
        p.Add("MessageId", r.MessageId ?? string.Empty);
        p.Add("TenantId", r.TenantId ?? string.Empty);
        p.Add("Caller", r.Caller ?? string.Empty);
        p.Add("ClientId", r.ClientId);
        p.Add("IsWorkload", r.IsWorkload);
        p.Add("RequestedBy", r.RequestedBy);
        p.Add("IdempotencyKey", r.IdempotencyKey ?? string.Empty);
        p.Add("ContentHash", r.ContentHash ?? string.Empty);
        p.Add("Summary", r.Summary ?? string.Empty);
        p.Add("FieldsJson", JsonConvert.SerializeObject(r.Fields ?? []));
        p.Add("State", r.State.ToString());
        // Explicit DateTime2: SqlClient otherwise binds DateTime as legacy DATETIME (~3.33 ms rounding).
        p.Add("CreatedAtUtc", r.CreatedAtUtc, DbType.DateTime2);
        p.Add("UpdatedAtUtc", r.UpdatedAtUtc, DbType.DateTime2);
        p.Add("ExpiresAtUtc", r.ExpiresAtUtc, DbType.DateTime2);
        p.Add("DecidedBy", r.DecidedBy);
        p.Add("DecidedAtUtc", r.DecidedAtUtc, DbType.DateTime2);
        p.Add("Note", r.Note);
        p.Add("ValuesJson", r.Values is null ? null : JsonConvert.SerializeObject(r.Values));
        p.Add("OperationId", r.OperationId);
        p.Add("LeaseUntilUtc", r.LeaseUntilUtc, DbType.DateTime2);
        p.Add("Detail", r.Detail);
        p.Add("PurgeAtUtc", r.PurgeAtUtc, DbType.DateTime2);
        p.Add("Version", version);
        return p;
    }

    private static string NewVersion() => Guid.NewGuid().ToString("N");

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTime? Utc(DateTime? value) => value is null ? null : Utc(value.Value);

    // Stored JSON holds UTC times; read them as UTC whatever their offset notation.
    private static readonly JsonSerializerSettings JsonSettings = new() { DateTimeZoneHandling = DateTimeZoneHandling.Utc };

    private sealed class Row
    {
        public string RequestId { get; set; } = string.Empty;
        public string EndpointId { get; set; } = string.Empty;
        public string EventId { get; set; } = string.Empty;
        public string? SessionId { get; set; }
        public string EventTypeId { get; set; } = string.Empty;
        public string MessageId { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public string Caller { get; set; } = string.Empty;
        public string? ClientId { get; set; }
        public bool IsWorkload { get; set; }
        public string? RequestedBy { get; set; }
        public string IdempotencyKey { get; set; } = string.Empty;
        public string ContentHash { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public string FieldsJson { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public DateTime CreatedAtUtc { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
        public string? DecidedBy { get; set; }
        public DateTime? DecidedAtUtc { get; set; }
        public string? Note { get; set; }
        public string? ValuesJson { get; set; }
        public string? OperationId { get; set; }
        public DateTime? LeaseUntilUtc { get; set; }
        public string? Detail { get; set; }
        public DateTime PurgeAtUtc { get; set; }
        public string Version { get; set; } = string.Empty;

        // datetime2 reads back as DateTimeKind.Unspecified; the columns hold UTC.
        public ApprovalRequest ToRequest() => new()
        {
            RequestId = RequestId,
            EndpointId = EndpointId,
            EventId = EventId,
            SessionId = SessionId,
            EventTypeId = EventTypeId,
            MessageId = MessageId,
            TenantId = TenantId,
            Caller = Caller,
            ClientId = ClientId,
            IsWorkload = IsWorkload,
            RequestedBy = RequestedBy,
            IdempotencyKey = IdempotencyKey,
            ContentHash = ContentHash,
            Summary = Summary,
            Fields = string.IsNullOrEmpty(FieldsJson)
                ? []
                : JsonConvert.DeserializeObject<List<ApprovalSuspectField>>(FieldsJson, JsonSettings) ?? [],
            State = Enum.Parse<ApprovalRequestState>(State),
            CreatedAtUtc = Utc(CreatedAtUtc),
            UpdatedAtUtc = Utc(UpdatedAtUtc),
            ExpiresAtUtc = Utc(ExpiresAtUtc),
            DecidedBy = DecidedBy,
            DecidedAtUtc = Utc(DecidedAtUtc),
            Note = Note,
            Values = string.IsNullOrEmpty(ValuesJson)
                ? null
                : JsonConvert.DeserializeObject<List<ApprovalFieldValue>>(ValuesJson, JsonSettings),
            OperationId = OperationId,
            LeaseUntilUtc = Utc(LeaseUntilUtc),
            Detail = Detail,
            PurgeAtUtc = Utc(PurgeAtUtc),
            Version = Version,
        };
    }
}
