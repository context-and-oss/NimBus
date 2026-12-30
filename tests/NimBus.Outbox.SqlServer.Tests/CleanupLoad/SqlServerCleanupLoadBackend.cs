#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using NimBus.Outbox.SqlServer;

namespace NimBus.Outbox.SqlServer.Tests.CleanupLoad;

/// <summary>
/// Live SQL Server backend for <see cref="CleanupLoadRunner"/>: random schema (or dedicated random DB
/// for explicit RCSI runs), set-based seeding + <c>UPDATE STATISTICS</c> before every arm, and external
/// observation via <c>SqlClientDiagnosticListener</c>, <c>sys.dm_db_index_operational_stats</c>,
/// <c>sys.dm_db_log_space_usage</c>, and 25 ms polling of <c>sys.dm_tran_locks</c>/<c>sys.dm_os_waiting_tasks</c>.
/// </summary>
internal sealed class SqlServerCleanupLoadBackend : ICleanupLoadBackend
{
    private const string TableName = "OutboxMessages";
    private readonly string _baseConnectionString;
    private readonly bool? _createDedicatedDbWithRcsi;
    private readonly string _runToken = Guid.NewGuid().ToString("N")[..8];
    private string _schema = null!, _activeConn = null!, _workConn = null!, _cleanConn = null!, _workApp = null!;
    private string? _createdDatabaseName;

    public SqlServerCleanupLoadBackend(string connectionString, bool allowAzure, bool? createDedicatedDbWithRcsi = null)
    {
        CleanupLoadGuard.EnsureSafeTarget(connectionString, allowAzure);
        _baseConnectionString = connectionString;
        _createDedicatedDbWithRcsi = createDedicatedDbWithRcsi;
    }

    private string FullTableName => $"[{_schema}].[{TableName}]";

    public async Task<EnvironmentMetadata> InitializeAsync(CleanupLoadOptions options, CancellationToken ct)
    {
        _schema = $"nimbus_obx_cl_{_runToken}";
        _workApp = $"nimbus-cl-work-{_runToken}";
        if (_createDedicatedDbWithRcsi.HasValue)
        {
            _createdDatabaseName = $"nimbus_obx_cl_{_runToken}";
            await ExecuteAsync(_baseConnectionString, $"CREATE DATABASE [{_createdDatabaseName}]; ALTER DATABASE [{_createdDatabaseName}] SET READ_COMMITTED_SNAPSHOT {(_createDedicatedDbWithRcsi.Value ? "ON" : "OFF")};", ct);
            _activeConn = new SqlConnectionStringBuilder(_baseConnectionString) { InitialCatalog = _createdDatabaseName }.ConnectionString;
        }
        else
        {
            _activeConn = _baseConnectionString;
        }

        _workConn = new SqlConnectionStringBuilder(_activeConn) { ApplicationName = _workApp }.ConnectionString;
        _cleanConn = new SqlConnectionStringBuilder(_activeConn) { ApplicationName = $"nimbus-cl-purge-{_runToken}" }.ConnectionString;
        await new SqlServerOutbox(CreateOutboxOptions(_workConn, options.PurgeBatchSize, true)).EnsureTableExistsAsync(ct);

        await using var conn = new SqlConnection(_activeConn);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT @@VERSION, d.is_read_committed_snapshot_on, DB_NAME() FROM sys.databases d WHERE d.database_id = DB_ID();", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        var scope = _createdDatabaseName is not null ? $"dedicated DB [{_createdDatabaseName}], schema [{_schema}]" : $"DB [{r.GetString(2)}], schema [{_schema}]";
        return CleanupLoadRunner.CreateEnvironmentMetadata("sql-server", r.GetString(0).Split('\n')[0].Trim(), r.GetBoolean(1), scope);
    }

    public async Task<ArmContext> PrepareArmAsync(int armIndex, CleanupLoadOptions options, CancellationToken ct)
    {
        var workOpts = CreateOutboxOptions(_workConn, options.PurgeBatchSize, true);
        var workOutbox = new SqlServerOutbox(workOpts);
        var cleanOutbox = new SqlServerOutbox(CreateOutboxOptions(_cleanConn, options.PurgeBatchSize, false));
        await workOutbox.EnsureTableExistsAsync(ct);
        var sentinels = await ResetAndSeedArmTableAsync(armIndex, options, ct);
        var observer = new SqlServerArmObserver(_activeConn, FullTableName, _workApp);
        return new ArmContext(workOutbox, workOutbox, cleanOutbox, observer, sentinels, ReadSnapshotsAsync, CountRowsWithPrefixAsync, workOpts.ClaimLockTimeout, _ => observer.DisposeAsync().AsTask());
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        if (_createdDatabaseName is not null)
        {
            await ExecuteAsync(_baseConnectionString, $"IF DB_ID(N'{_createdDatabaseName}') IS NOT NULL BEGIN ALTER DATABASE [{_createdDatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_createdDatabaseName}]; END;", CancellationToken.None);
            return;
        }

        if (!string.IsNullOrEmpty(_schema) && !string.IsNullOrEmpty(_activeConn))
        {
            await ExecuteAsync(_activeConn, $"DROP TABLE IF EXISTS [{_schema}].[{TableName}]; DROP SEQUENCE IF EXISTS [{_schema}].[{TableName}_SequenceNumber]; IF EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'{_schema}') EXEC(N'DROP SCHEMA [{_schema}]');", CancellationToken.None);
        }
    }

    private SqlServerOutboxOptions CreateOutboxOptions(string conn, int purgeBatchSize, bool autoCreate) =>
        new() { ConnectionString = conn, Schema = _schema, TableName = TableName, PurgeBatchSize = purgeBatchSize, AutoCreateTable = autoCreate };

    private async Task<SentinelSet> ResetAndSeedArmTableAsync(int armIndex, CleanupLoadOptions options, CancellationToken ct)
    {
        var oldPrefix = $"old-a{armIndex}-";
        await using var conn = new SqlConnection(_activeConn);
        await conn.OpenAsync(ct);
        await using (var tr = new SqlCommand($"TRUNCATE TABLE {FullTableName};", conn) { CommandTimeout = 120 }) await tr.ExecuteNonQueryAsync(ct);

        if (options.OldRowCount > 0)
        {
            var bulkSql = $@"
                ;WITH e0(n) AS (SELECT 1 UNION ALL SELECT 1 UNION ALL SELECT 1 UNION ALL SELECT 1),
                      e1(n) AS (SELECT 1 FROM e0 a CROSS JOIN e0 b), e2(n) AS (SELECT 1 FROM e1 a CROSS JOIN e1 b),
                      e3(n) AS (SELECT 1 FROM e2 a CROSS JOIN e2 b), e4(n) AS (SELECT 1 FROM e3 a CROSS JOIN e3 b),
                      nums(n) AS (SELECT TOP (@RowCount) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM e4)
                INSERT INTO {FullTableName}
                    ([Id], [MessageId], [To], [EventTypeId], [SessionId], [CorrelationId], [Payload], [EnqueueDelayMinutes], [CreatedAtUtc], [DispatchedAtUtc], [SequenceNumber])
                SELECT CONCAT(@Prefix, FORMAT(n, '0000000')), CONCAT(@Prefix, FORMAT(n, '0000000')), N'CleanupLoadEndpoint', N'CleanupLoadEvent',
                       CONCAT(N'old-s', n % 64), CONCAT(N'old-c', n % 64), N'{{""seed"":true,""body"":""0123456789abcdef0123456789abcdef""}}', 0,
                       DATEADD(SECOND, -(@RetentionSec + 7200 + (n % 86400)), SYSUTCDATETIME()),
                       DATEADD(SECOND, -(@RetentionSec + 3600 + (n % 86400)), SYSUTCDATETIME()), n
                FROM nums;";
            await using var cmd = new SqlCommand(bulkSql, conn) { CommandTimeout = 300 };
            cmd.Parameters.Add("@RowCount", SqlDbType.Int).Value = options.OldRowCount;
            cmd.Parameters.Add("@Prefix", SqlDbType.NVarChar, 64).Value = oldPrefix;
            cmd.Parameters.Add("@RetentionSec", SqlDbType.Int).Value = (int)options.RetentionPeriod.TotalSeconds;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // Update statistics on the bulk table BEFORE inserting sentinels so large-table stats time
        // never shifts boundary timestamps relative to PurgeDispatchedAsync's cutoff clock.
        await using (var st = new SqlCommand($"UPDATE STATISTICS {FullTableName} WITH FULLSCAN;", conn) { CommandTimeout = 180 }) await st.ExecuteNonQueryAsync(ct);
        var sentinels = await InsertSentinelsAsync(conn, armIndex, options, ct);
        return new SentinelSet(sentinels, oldPrefix, options.OldRowCount);
    }

    private async Task<IReadOnlyDictionary<SentinelGroup, IReadOnlyList<string>>> InsertSentinelsAsync(SqlConnection conn, int armIndex, CleanupLoadOptions options, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - options.RetentionPeriod;
        var justInsideAt = cutoff + options.WarmupDuration + TimeSpan.FromSeconds(5);
        var justOutsideAt = cutoff - TimeSpan.FromSeconds(5);
        const string blocked = "sentinel-blocked";
        var map = new Dictionary<SentinelGroup, IReadOnlyList<string>>();

        async Task PutAsync(SentinelGroup g, string suffix, string sess, DateTime created, DateTime? disp = null, int? att = null, DateTime? next = null, string? err = null, DateTime? park = null, DateTime? lease = null, string? by = null)
        {
            var id = $"sent-a{armIndex}-{suffix}";
            var msg = CleanupLoadRunner.CreateOutboxMessage(id, sess, created);
            var sql = $@"INSERT INTO {FullTableName} ([Id],[MessageId],[To],[EventTypeId],[SessionId],[CorrelationId],[Payload],[EnqueueDelayMinutes],[ScheduledEnqueueTimeUtc],[CreatedAtUtc],[DispatchedAtUtc],[TraceParent],[TraceState],[AttemptCount],[NextAttemptAtUtc],[LastError],[ParkedAtUtc],[LeaseUntilUtc],[ClaimedBy])
                         VALUES (@Id,@MsgId,@To,@Ev,@Sess,@Corr,@Pay,0,NULL,@Cr,@Disp,@Tp,@Ts,@Att,@Next,@Err,@Park,@Lease,@By);";
            await using var cmd = new SqlCommand(sql, conn);
            void P(string n, SqlDbType t, int sz, object? v) => (sz == 0 ? cmd.Parameters.Add(n, t) : cmd.Parameters.Add(n, t, sz)).Value = v ?? DBNull.Value;
            P("@Id", SqlDbType.NVarChar, 128, id); P("@MsgId", SqlDbType.NVarChar, 512, msg.MessageId); P("@To", SqlDbType.NVarChar, 256, msg.To);
            P("@Ev", SqlDbType.NVarChar, 256, msg.EventTypeId); P("@Sess", SqlDbType.NVarChar, 256, sess); P("@Corr", SqlDbType.NVarChar, 256, sess);
            P("@Pay", SqlDbType.NVarChar, -1, msg.Payload); P("@Cr", SqlDbType.DateTime2, 0, created); P("@Disp", SqlDbType.DateTime2, 0, disp);
            P("@Tp", SqlDbType.NVarChar, 55, "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"); P("@Ts", SqlDbType.NVarChar, 256, "nimbus=sentinel");
            P("@Att", SqlDbType.Int, 0, att); P("@Next", SqlDbType.DateTime2, 0, next); P("@Err", SqlDbType.NVarChar, 2000, err);
            P("@Park", SqlDbType.DateTime2, 0, park); P("@Lease", SqlDbType.DateTime2, 0, lease); P("@By", SqlDbType.NVarChar, 256, by);
            await cmd.ExecuteNonQueryAsync(ct);
            var list = map.TryGetValue(g, out var ex) ? new List<string>(ex) : [];
            list.Add(id);
            map[g] = list;
        }

        for (var i = 0; i < 2; i++)
        {
            await PutAsync(SentinelGroup.Parked, $"parked-{i}", blocked, cutoff.AddHours(-48), att: 20, err: "poison-sentinel", park: cutoff.AddHours(-24));
            await PutAsync(SentinelGroup.NotSent, $"notsent-{i}", blocked, cutoff.AddHours(-48));
            await PutAsync(SentinelGroup.ClaimedExpiredLease, $"expired-{i}", blocked, cutoff.AddHours(-48), lease: now.AddHours(-2), by: "sentinel-expired-owner");
            await PutAsync(SentinelGroup.ClaimedLiveLease, $"livelease-{i}", $"sentinel-live-{i}", cutoff.AddHours(-48), lease: now.AddHours(2), by: "sentinel-live-owner");
            await PutAsync(SentinelGroup.WaitingForRetry, $"retry-{i}", $"sentinel-retry-{i}", cutoff.AddHours(-48), att: 2, next: now.AddHours(2), err: "transient-sentinel");
            await PutAsync(SentinelGroup.SentNotConfirmed, $"inflight-{i}", $"sentinel-inflight-{i}", now.AddMinutes(-5));
            await PutAsync(SentinelGroup.DispatchedRecent, $"recent-{i}", $"sentinel-recent-{i}", now.AddMinutes(-10), disp: now.AddMinutes(-1));
            await PutAsync(SentinelGroup.DispatchedJustInsideLimit, $"inside-{i}", $"sentinel-inside-{i}", cutoff.AddMinutes(-5), disp: justInsideAt);
            await PutAsync(SentinelGroup.DispatchedJustOutsideLimit, $"outside-{i}", $"sentinel-outside-{i}", cutoff.AddMinutes(-10), disp: justOutsideAt);
        }

        return map;
    }

    private async Task<IReadOnlyDictionary<string, OutboxRowSnapshot>> ReadSnapshotsAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var list = ids.Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, OutboxRowSnapshot>(StringComparer.Ordinal);
        if (list.Count == 0) return result;
        await using var conn = new SqlConnection(_activeConn);
        await conn.OpenAsync(ct);

        for (var offset = 0; offset < list.Count; offset += 500)
        {
            var chunk = list.GetRange(offset, Math.Min(500, list.Count - offset));
            await using var cmd = new SqlCommand { Connection = conn };
            var names = new string[chunk.Count];
            for (var i = 0; i < chunk.Count; i++)
            {
                names[i] = $"@Id{i.ToString(CultureInfo.InvariantCulture)}";
                cmd.Parameters.Add(names[i], SqlDbType.NVarChar, 128).Value = chunk[i];
            }

            cmd.CommandText = $@"SELECT [Id],[MessageId],[To],[EventTypeId],[SessionId],[CorrelationId],[Payload],[EnqueueDelayMinutes],[ScheduledEnqueueTimeUtc],[CreatedAtUtc],[DispatchedAtUtc],[TraceParent],[TraceState],[SequenceNumber],[AttemptCount],[NextAttemptAtUtc],[LastError],[ParkedAtUtc],[LeaseUntilUtc],[ClaimedBy] FROM {FullTableName} WHERE [Id] IN ({string.Join(",", names)});";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var row = new OutboxRowSnapshot(
                    r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetString(6), r.GetInt32(7),
                    r.IsDBNull(8) ? null : r.GetDateTime(8), r.GetDateTime(9), r.IsDBNull(10) ? null : r.GetDateTime(10),
                    r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12), r.IsDBNull(13) ? null : r.GetInt64(13),
                    r.IsDBNull(14) ? null : r.GetInt32(14), r.IsDBNull(15) ? null : r.GetDateTime(15), r.IsDBNull(16) ? null : r.GetString(16),
                    r.IsDBNull(17) ? null : r.GetDateTime(17), r.IsDBNull(18) ? null : r.GetDateTime(18), r.IsDBNull(19) ? null : r.GetString(19));
                result[row.Id] = row;
            }
        }

        return result;
    }

    private async Task<long> CountRowsWithPrefixAsync(string prefix, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_activeConn);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand($"SELECT COUNT_BIG(*) FROM {FullTableName} WHERE [Id] LIKE @Prefix;", conn);
        cmd.Parameters.Add("@Prefix", SqlDbType.NVarChar, 128).Value = prefix + "%";
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task ExecuteAsync(string connStr, string sql, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connStr);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private sealed class SqlServerArmObserver(string connStr, string fullTableName, string workApp) : IArmObserver
    {
        private readonly ConcurrentQueue<double> _batchDurationsMs = new();
        private readonly ConcurrentDictionary<string, int> _peakLocks = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _waitTypes = new(StringComparer.Ordinal);
        private readonly List<string> _notes = [];
        private SqlClientBatchListener? _listener;
        private IDisposable? _diagSub;
        private CancellationTokenSource? _samplerCts;
        private Task? _samplerTask;
        private DmvSnapshot? _before;
        private long _logPeak, _maxWaitMs;
        private int _peakTotalLocks, _tableEscalation, _blockedSamples;

        public async Task StartAsync(CancellationToken ct)
        {
            _listener = new SqlClientBatchListener(fullTableName, _batchDurationsMs);
            _diagSub = DiagnosticListener.AllListeners.Subscribe(_listener);
            _before = await TryReadDmvSnapshotAsync(ct);
            _logPeak = _before?.LogUsedBytes ?? 0;
            _samplerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _samplerTask = Task.Run(() => SampleLoopAsync(_samplerCts.Token), _samplerCts.Token);
        }

        public async Task<CleanupObservation> StopAsync(CancellationToken ct)
        {
            if (_samplerCts is not null)
            {
                await _samplerCts.CancelAsync();
                if (_samplerTask is not null) { try { await _samplerTask; } catch (OperationCanceledException) { } }
            }

            _diagSub?.Dispose();
            _listener?.Dispose();
            _diagSub = null;
            _listener = null;

            var after = await TryReadDmvSnapshotAsync(ct);
            long? Delta(Func<DmvSnapshot, long> sel) => _before is not null && after is not null ? Math.Max(0, sel(after) - sel(_before)) : null;
            var promos = Delta(static s => s.Promos);
            var batches = _batchDurationsMs.ToArray();
            long? logGrowth = _before?.LogUsedBytes is long b && after?.LogUsedBytes is long a ? Math.Max(a, Volatile.Read(ref _logPeak)) - b : null;

            return new CleanupObservation(
                batches.Length, batches, LoadStats.ComputePercentiles(batches), Delta(static s => s.PromoAttempts), promos,
                Delta(static s => s.RowWaits), Delta(static s => s.RowWaitMs), Delta(static s => s.PageWaits), Delta(static s => s.PageWaitMs),
                Volatile.Read(ref _peakTotalLocks), new Dictionary<string, int>(_peakLocks, StringComparer.Ordinal),
                Volatile.Read(ref _tableEscalation) > 0 || (promos ?? 0) > 0, Volatile.Read(ref _blockedSamples), Volatile.Read(ref _maxWaitMs),
                _waitTypes.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray(), logGrowth, _notes.ToArray());
        }

        public ValueTask DisposeAsync()
        {
            _diagSub?.Dispose();
            _listener?.Dispose();
            _samplerCts?.Dispose();
            return ValueTask.CompletedTask;
        }

        private async Task SampleLoopAsync(CancellationToken ct)
        {
            try { await using var conn = new SqlConnection(connStr); await conn.OpenAsync(ct); while (!ct.IsCancellationRequested) { await SampleOnceAsync(conn, ct); await Task.Delay(25, ct); } }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { _notes.Add($"Sampler stopped: {ex.Message}"); }
        }

        private async Task SampleOnceAsync(SqlConnection conn, CancellationToken ct)
        {
            const string sql = @"
                DECLARE @ObjId INT = OBJECT_ID(@TableName);
                SELECT tl.resource_type, tl.request_mode, COUNT(*)
                FROM sys.dm_tran_locks tl
                LEFT JOIN sys.partitions p ON tl.resource_type IN (N'KEY',N'PAGE',N'RID',N'HOBT') AND p.hobt_id = tl.resource_associated_entity_id
                WHERE (tl.resource_type = N'OBJECT' AND tl.resource_associated_entity_id = @ObjId) OR p.object_id = @ObjId
                GROUP BY tl.resource_type, tl.request_mode;
                SELECT wt.wait_type, wt.wait_duration_ms
                FROM sys.dm_os_waiting_tasks wt JOIN sys.dm_exec_sessions s ON s.session_id = wt.session_id
                WHERE s.program_name = @WorkApp AND wt.blocking_session_id IS NOT NULL AND wt.blocking_session_id <> wt.session_id;
                SELECT used_log_space_in_bytes FROM sys.dm_db_log_space_usage;";
            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.Add("@TableName", SqlDbType.NVarChar, 300).Value = fullTableName;
            cmd.Parameters.Add("@WorkApp", SqlDbType.NVarChar, 128).Value = workApp;
            await using var r = await cmd.ExecuteReaderAsync(ct);

            var totalLocks = 0;
            while (await r.ReadAsync(ct))
            {
                var (type, mode, cnt) = (r.GetString(0), r.GetString(1), r.GetInt32(2));
                totalLocks += cnt;
                _peakLocks.AddOrUpdate($"{type}:{mode}", cnt, (_, prev) => Math.Max(prev, cnt));
                if (type.Equals("OBJECT", StringComparison.OrdinalIgnoreCase) && (mode.Equals("X", StringComparison.OrdinalIgnoreCase) || mode.Equals("S", StringComparison.OrdinalIgnoreCase)))
                    Interlocked.Exchange(ref _tableEscalation, 1);
            }

            UpdateMax(ref _peakTotalLocks, totalLocks);
            if (await r.NextResultAsync(ct))
                while (await r.ReadAsync(ct)) { Interlocked.Increment(ref _blockedSamples); _waitTypes[r.IsDBNull(0) ? "UNKNOWN" : r.GetString(0)] = 0; UpdateMax(ref _maxWaitMs, r.IsDBNull(1) ? 0L : r.GetInt64(1)); }
            if (await r.NextResultAsync(ct) && await r.ReadAsync(ct) && !r.IsDBNull(0)) UpdateMax(ref _logPeak, r.GetInt64(0));
        }

        private async Task<DmvSnapshot?> TryReadDmvSnapshotAsync(CancellationToken ct)
        {
            try
            {
                await using var conn = new SqlConnection(connStr);
                await conn.OpenAsync(ct);
                const string sql = "SELECT ISNULL(SUM(index_lock_promotion_attempt_count),0),ISNULL(SUM(index_lock_promotion_count),0),ISNULL(SUM(row_lock_wait_count),0),ISNULL(SUM(row_lock_wait_in_ms),0),ISNULL(SUM(page_lock_wait_count),0),ISNULL(SUM(page_lock_wait_in_ms),0),(SELECT used_log_space_in_bytes FROM sys.dm_db_log_space_usage) FROM sys.dm_db_index_operational_stats(DB_ID(),OBJECT_ID(@TableName),NULL,NULL);";
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.Add("@TableName", SqlDbType.NVarChar, 300).Value = fullTableName;
                await using var r = await cmd.ExecuteReaderAsync(ct);
                return await r.ReadAsync(ct) ? new DmvSnapshot(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.IsDBNull(6) ? null : r.GetInt64(6)) : null;
            }
            catch (Exception ex) { _notes.Add($"DMV snapshot unavailable: {ex.Message}"); return null; }
        }

        private static void UpdateMax(ref int target, int val) { int c; while (val > (c = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, val, c) != c) { } }
        private static void UpdateMax(ref long target, long val) { long c; while (val > (c = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, val, c) != c) { } }
        private sealed record DmvSnapshot(long PromoAttempts, long Promos, long RowWaits, long RowWaitMs, long PageWaits, long PageWaitMs, long? LogUsedBytes);

        private sealed class SqlClientBatchListener(string tableName, ConcurrentQueue<double> batchDurationsMs)
            : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
        {
            private readonly ConcurrentDictionary<Guid, long> _inFlight = new();
            private IDisposable? _innerSub;

            public void OnNext(DiagnosticListener listener) { if (listener.Name == "SqlClientDiagnosticListener") _innerSub = listener.Subscribe(this); }
            public void Dispose() => _innerSub?.Dispose();
            public void OnCompleted() => Dispose();
            public void OnError(Exception error) { }

            public void OnNext(KeyValuePair<string, object?> ev)
            {
                if (ev.Value is null) return;
                if (ev.Key == "Microsoft.Data.SqlClient.WriteCommandBefore")
                {
                    var t = ev.Value.GetType();
                    if (t.GetProperty("OperationId", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ev.Value) is Guid opId
                        && t.GetProperty("Command", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ev.Value) is SqlCommand cmd
                        && cmd.CommandText.StartsWith("DELETE TOP", StringComparison.OrdinalIgnoreCase)
                        && cmd.CommandText.Contains(tableName, StringComparison.OrdinalIgnoreCase))
                    {
                        _inFlight[opId] = Stopwatch.GetTimestamp();
                    }
                }
                else if (ev.Key is "Microsoft.Data.SqlClient.WriteCommandAfter" or "Microsoft.Data.SqlClient.WriteCommandError"
                    && ev.Value.GetType().GetProperty("OperationId", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ev.Value) is Guid doneId
                    && _inFlight.TryRemove(doneId, out var started))
                {
                    batchDurationsMs.Enqueue(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
            }
        }
    }
}
