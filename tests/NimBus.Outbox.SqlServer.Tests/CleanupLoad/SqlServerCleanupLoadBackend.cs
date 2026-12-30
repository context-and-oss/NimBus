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
using Microsoft.Extensions.Logging;
using NimBus.Outbox.SqlServer;

namespace NimBus.Outbox.SqlServer.Tests.CleanupLoad;

internal sealed class SqlServerCleanupLoadBackend : ICleanupLoadBackend
{
    private const string TableName = "OutboxMessages";
    private readonly string _connectionString;
    private readonly bool _deterministicOverlap;
    private readonly string _runToken = Guid.NewGuid().ToString("N")[..8];
    private string _schema = null!, _workConn = null!, _cleanConn = null!, _workApp = null!, _cleanApp = null!;
    private bool _schemaCreated, _unsafeToDrop;

    public SqlServerCleanupLoadBackend(string connectionString, bool allowAzure, bool deterministicOverlap = false)
    {
        CleanupLoadGuard.EnsureSafeTarget(connectionString, allowAzure);
        _connectionString = connectionString;
        _deterministicOverlap = deterministicOverlap;
    }

    public string TargetDescription => $"schema [{_schema}]";
    private string FullTableName => $"[{_schema}].[{TableName}]";
    public void MarkUnsafeToDrop(string reason) => _unsafeToDrop = true;

    public async Task<EnvironmentMetadata> InitializeAsync(CleanupLoadOptions options, CancellationToken ct)
    {
        (_schema, _workApp, _cleanApp) = ($"nimbus_obx_cl_{_runToken}", $"nimbus-cl-work-{_runToken}", $"nimbus-cl-purge-{_runToken}");
        _workConn = new SqlConnectionStringBuilder(_connectionString) { ApplicationName = _workApp }.ConnectionString;
        _cleanConn = new SqlConnectionStringBuilder(_connectionString) { ApplicationName = _cleanApp }.ConnectionString;
        await ExecuteAsync(_connectionString, $"CREATE SCHEMA [{_schema}];", ct);
        _schemaCreated = true;
        await new SqlServerOutbox(CreateOutboxOptions(_workConn, options.PurgeBatchSize, true)).EnsureTableExistsAsync(ct);
        await using var conn = new SqlConnection(_connectionString); await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT @@VERSION, d.is_read_committed_snapshot_on, DB_NAME() FROM sys.databases d WHERE d.database_id = DB_ID();", conn) { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync(ct); await r.ReadAsync(ct);
        return CleanupLoadRunner.CreateEnvironmentMetadata("sql-server", r.GetString(0).Split('\n')[0].Trim(), r.GetBoolean(1), $"DB [{r.GetString(2)}], schema [{_schema}]");
    }

    public async Task<ArmContext> PrepareArmAsync(int armIndex, CleanupLoadOptions options, Action<EventKind> recordRetriedDeadlock, CancellationToken ct)
    {
        var workOutbox = new SqlServerOutbox(CreateOutboxOptions(_workConn, options.PurgeBatchSize, true), new DeadlockEventLogger(() => recordRetriedDeadlock(EventKind.RetriedDeadlock)));
        var cleanOutbox = new SqlServerOutbox(CreateOutboxOptions(_cleanConn, options.PurgeBatchSize, false), new DeadlockEventLogger(() => recordRetriedDeadlock(EventKind.CleanupRetriedDeadlock)));
        await workOutbox.EnsureTableExistsAsync(ct);
        var (sentinels, stampedTicks) = await ResetAndSeedArmTableAsync(armIndex, options, ct);
        var observer = new SqlServerArmObserver(_connectionString, FullTableName, _workApp, _cleanApp);
        Func<Func<CancellationToken, Task>, Func<CancellationToken, Task<int?>>, CancellationToken, Task<int?>>? overlapHook =
            _deterministicOverlap && options.OldRowCount > 0 ? (ov, purge, token) => RunPurgeWithRowLockPauseAsync($"{sentinels.OldRowPrefix}{Math.Max(1, options.OldRowCount / 2):D7}", ov, purge, token) : null;
        return new ArmContext(workOutbox, workOutbox, cleanOutbox, observer, sentinels, stampedTicks, ReadSnapshotsAsync, CountRowsWithPrefixAsync, overlapHook);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_schemaCreated || _unsafeToDrop) return;
        SqlConnection.ClearAllPools();
        await ExecuteAsync(_connectionString, $"DROP TABLE IF EXISTS [{_schema}].[{TableName}]; DROP SEQUENCE IF EXISTS [{_schema}].[{TableName}_SequenceNumber]; DROP SCHEMA IF EXISTS [{_schema}];", CancellationToken.None);
        _schemaCreated = false;
    }

    private SqlServerOutboxOptions CreateOutboxOptions(string conn, int purgeBatchSize, bool autoCreate) =>
        new() { ConnectionString = conn, Schema = _schema, TableName = TableName, PurgeBatchSize = purgeBatchSize, AutoCreateTable = autoCreate };

    private async Task<(SentinelSet Sentinels, long StampedTicks)> ResetAndSeedArmTableAsync(int armIndex, CleanupLoadOptions options, CancellationToken ct)
    {
        var (oldPrefix, appCutoff) = ($"old-a{armIndex}-", DateTime.UtcNow - options.RetentionPeriod);
        await using var conn = new SqlConnection(_connectionString); await conn.OpenAsync(ct);
        await using (var tr = new SqlCommand($"TRUNCATE TABLE {FullTableName};", conn) { CommandTimeout = 120 }) await tr.ExecuteNonQueryAsync(ct);
        if (options.OldRowCount > 0)
        {
            var bulkSql = $@";WITH e0(n) AS (SELECT 1 UNION ALL SELECT 1 UNION ALL SELECT 1 UNION ALL SELECT 1), e1(n) AS (SELECT 1 FROM e0 a CROSS JOIN e0 b), e2(n) AS (SELECT 1 FROM e1 a CROSS JOIN e1 b), e3(n) AS (SELECT 1 FROM e2 a CROSS JOIN e2 b), e4(n) AS (SELECT 1 FROM e3 a CROSS JOIN e3 b), nums(n) AS (SELECT TOP (@RowCount) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM e4)
                INSERT INTO {FullTableName} ([Id],[MessageId],[To],[EventTypeId],[SessionId],[CorrelationId],[Payload],[EnqueueDelayMinutes],[CreatedAtUtc],[DispatchedAtUtc],[SequenceNumber])
                SELECT CONCAT(@Prefix, RIGHT(CONCAT('0000000', CAST(n AS VARCHAR(10))), 7)), CONCAT(@Prefix, RIGHT(CONCAT('0000000', CAST(n AS VARCHAR(10))), 7)), N'CleanupLoadEndpoint', N'CleanupLoadEvent', CONCAT(N'old-s', n % 64), CONCAT(N'old-c', n % 64), N'{{""seed"":true,""body"":""0123456789abcdef0123456789abcdef""}}', 0, DATEADD(SECOND, -(7200 + (n % 86400)), @AppCutoff), DATEADD(SECOND, -(3600 + (n % 86400)), @AppCutoff), n FROM nums;";
            await using var cmd = new SqlCommand(bulkSql, conn) { CommandTimeout = 300 };
            cmd.Parameters.Add("@RowCount", SqlDbType.Int).Value = options.OldRowCount;
            cmd.Parameters.Add("@Prefix", SqlDbType.NVarChar, 64).Value = oldPrefix;
            cmd.Parameters.Add("@AppCutoff", SqlDbType.DateTime2).Value = appCutoff;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var st = new SqlCommand($"UPDATE STATISTICS {FullTableName} WITH FULLSCAN;", conn) { CommandTimeout = 180 }) await st.ExecuteNonQueryAsync(ct);
        var stampedTicks = Stopwatch.GetTimestamp();
        return (new SentinelSet(await InsertSentinelsAsync(conn, armIndex, options.RetentionPeriod, ct), oldPrefix, options.OldRowCount), stampedTicks);
    }

    private async Task<IReadOnlyDictionary<SentinelGroup, IReadOnlyList<string>>> InsertSentinelsAsync(SqlConnection conn, int armIndex, TimeSpan retention, CancellationToken ct)
    {
        var (nowApp, appCutoff, map) = (DateTime.UtcNow, DateTime.UtcNow - retention, new Dictionary<SentinelGroup, IReadOnlyList<string>>());
        async Task PutAsync(SentinelGroup g, string suffix, string sess, DateTime created, DateTime? disp = null, int? att = null, int? nextRetryH = null, string? err = null, DateTime? park = null, int? leaseH = null, string? by = null)
        {
            var id = $"sent-a{armIndex}-{suffix}";
            var msg = CleanupLoadRunner.CreateOutboxMessage(id, sess, created);
            var sql = $@"INSERT INTO {FullTableName} ([Id],[MessageId],[To],[EventTypeId],[SessionId],[CorrelationId],[Payload],[EnqueueDelayMinutes],[ScheduledEnqueueTimeUtc],[CreatedAtUtc],[DispatchedAtUtc],[TraceParent],[TraceState],[AttemptCount],[NextAttemptAtUtc],[LastError],[ParkedAtUtc],[LeaseUntilUtc],[ClaimedBy])
                         VALUES (@Id,@MsgId,@To,@Ev,@Sess,@Corr,@Pay,0,NULL,@Cr,@Disp,@Tp,@Ts,@Att,CASE WHEN @NextH IS NULL THEN NULL ELSE DATEADD(HOUR,@NextH,SYSUTCDATETIME()) END,@Err,@Park,CASE WHEN @LeaseH IS NULL THEN NULL ELSE DATEADD(HOUR,@LeaseH,SYSUTCDATETIME()) END,@By);";
            await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
            void P(string n, SqlDbType t, int sz, object? v) => (sz == 0 ? cmd.Parameters.Add(n, t) : cmd.Parameters.Add(n, t, sz)).Value = v ?? DBNull.Value;
            P("@Id", SqlDbType.NVarChar, 128, id); P("@MsgId", SqlDbType.NVarChar, 512, msg.MessageId); P("@To", SqlDbType.NVarChar, 256, msg.To); P("@Ev", SqlDbType.NVarChar, 256, msg.EventTypeId); P("@Sess", SqlDbType.NVarChar, 256, sess); P("@Corr", SqlDbType.NVarChar, 256, sess);
            P("@Pay", SqlDbType.NVarChar, -1, msg.Payload); P("@Cr", SqlDbType.DateTime2, 0, created); P("@Disp", SqlDbType.DateTime2, 0, disp); P("@Tp", SqlDbType.NVarChar, 55, "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"); P("@Ts", SqlDbType.NVarChar, 256, "nimbus=sentinel");
            P("@Att", SqlDbType.Int, 0, att); P("@NextH", SqlDbType.Int, 0, nextRetryH); P("@Err", SqlDbType.NVarChar, 2000, err); P("@Park", SqlDbType.DateTime2, 0, park); P("@LeaseH", SqlDbType.Int, 0, leaseH); P("@By", SqlDbType.NVarChar, 256, by);
            await cmd.ExecuteNonQueryAsync(ct);
            map[g] = map.TryGetValue(g, out var ex) ? [.. ex, id] : [id];
        }
        // Boundary rows sit +/- 60s from appCutoff so prep/warmup (<30s) never shifts them across the limit.
        for (var i = 0; i < 2; i++)
        {
            await PutAsync(SentinelGroup.Parked, $"parked-{i}", "sentinel-blocked", appCutoff.AddHours(-48), att: 20, err: "poison-sentinel", park: appCutoff.AddHours(-24));
            await PutAsync(SentinelGroup.NotSent, $"notsent-{i}", "sentinel-blocked", appCutoff.AddHours(-48));
            await PutAsync(SentinelGroup.ClaimedExpiredLease, $"expired-{i}", "sentinel-blocked", appCutoff.AddHours(-48), leaseH: -2, by: "sentinel-expired-owner");
            await PutAsync(SentinelGroup.ClaimedLiveLease, $"livelease-{i}", $"sentinel-live-{i}", appCutoff.AddHours(-48), leaseH: 2, by: "sentinel-live-owner");
            await PutAsync(SentinelGroup.WaitingForRetry, $"retry-{i}", $"sentinel-retry-{i}", appCutoff.AddHours(-48), att: 2, nextRetryH: 2, err: "transient-sentinel");
            await PutAsync(SentinelGroup.SentNotConfirmed, $"inflight-{i}", $"sentinel-inflight-{i}", nowApp.AddMinutes(-5));
            await PutAsync(SentinelGroup.DispatchedRecent, $"recent-{i}", $"sentinel-recent-{i}", nowApp.AddMinutes(-10), disp: nowApp.AddMinutes(-1));
            await PutAsync(SentinelGroup.DispatchedJustInsideLimit, $"inside-{i}", $"sentinel-inside-{i}", appCutoff.AddMinutes(-5), disp: appCutoff.AddSeconds(60));
            await PutAsync(SentinelGroup.DispatchedJustOutsideLimit, $"outside-{i}", $"sentinel-outside-{i}", appCutoff.AddMinutes(-10), disp: appCutoff.AddSeconds(-60));
        }
        return map;
    }

    private async Task<int?> RunPurgeWithRowLockPauseAsync(string holdRowId, Func<CancellationToken, Task> runOverlapAsync, Func<CancellationToken, Task<int?>> runPurgeAsync, CancellationToken ct)
    {
        await using var helper = new SqlConnection(_connectionString); await helper.OpenAsync(ct);
        int helperSpid;
        await using (var spidCmd = new SqlCommand("SELECT @@SPID;", helper) { CommandTimeout = 15 }) helperSpid = Convert.ToInt32(await spidCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await using var tx = (SqlTransaction)await helper.BeginTransactionAsync(ct);
        using var purgeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<int?>? purgeTask = null;
        try
        {
            await using (var lockCmd = new SqlCommand($"SELECT TOP 1 1 FROM {FullTableName} WITH (XLOCK, ROWLOCK) WHERE [Id]=@Id;", helper, tx) { CommandTimeout = 30 }) { lockCmd.Parameters.Add("@Id", SqlDbType.NVarChar, 128).Value = holdRowId; await lockCmd.ExecuteScalarAsync(ct); }
            purgeTask = Task.Run(() => runPurgeAsync(purgeCts.Token), purgeCts.Token);
            var (blocked, deadline) = (false, Stopwatch.StartNew());
            while (!purgeTask.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                await using var checkConn = new SqlConnection(_connectionString); await checkConn.OpenAsync(ct);
                await using var checkCmd = new SqlCommand("SELECT COUNT(*) FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id=r.session_id WHERE s.program_name=@App AND r.blocking_session_id=@Spid;", checkConn) { CommandTimeout = 15 };
                checkCmd.Parameters.Add("@App", SqlDbType.NVarChar, 128).Value = _cleanApp; checkCmd.Parameters.Add("@Spid", SqlDbType.Int).Value = helperSpid;
                if (Convert.ToInt32(await checkCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0) { blocked = true; break; }
                await Task.Delay(20, ct);
            }
            if (!blocked)
            {
                if (purgeTask.IsCompletedSuccessfully && await purgeTask is null) return null;
                throw new InvalidOperationException($"Short check failed: helper session {helperSpid} holding '{holdRowId}' did not observe blocking purge '{_cleanApp}' (purgeCompleted={purgeTask.IsCompleted}).");
            }
            await runOverlapAsync(ct); await tx.RollbackAsync(ct); return await purgeTask;
        }
        finally { try { await tx.RollbackAsync(CancellationToken.None); } catch { } if (purgeTask is not null && !purgeTask.IsCompleted) { await purgeCts.CancelAsync(); try { await purgeTask; } catch { } } }
    }

    private async Task<IReadOnlyDictionary<string, OutboxRowSnapshot>> ReadSnapshotsAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var (list, result) = (ids.Distinct(StringComparer.Ordinal).ToList(), new Dictionary<string, OutboxRowSnapshot>(StringComparer.Ordinal));
        if (list.Count == 0) return result;
        await using var conn = new SqlConnection(_connectionString); await conn.OpenAsync(ct);
        for (var offset = 0; offset < list.Count; offset += 500)
        {
            var chunk = list.GetRange(offset, Math.Min(500, list.Count - offset));
            await using var cmd = new SqlCommand { Connection = conn, CommandTimeout = 60 };
            var names = new string[chunk.Count];
            for (var i = 0; i < chunk.Count; i++) { names[i] = $"@Id{i.ToString(CultureInfo.InvariantCulture)}"; cmd.Parameters.Add(names[i], SqlDbType.NVarChar, 128).Value = chunk[i]; }
            cmd.CommandText = $"SELECT [Id],[MessageId],[To],[EventTypeId],[SessionId],[CorrelationId],[Payload],[EnqueueDelayMinutes],[ScheduledEnqueueTimeUtc],[CreatedAtUtc],[DispatchedAtUtc],[TraceParent],[TraceState],[SequenceNumber],[AttemptCount],[NextAttemptAtUtc],[LastError],[ParkedAtUtc],[LeaseUntilUtc],[ClaimedBy] FROM {FullTableName} WHERE [Id] IN ({string.Join(",", names)});";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                result[r.GetString(0)] = new(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetString(6), r.GetInt32(7), r.IsDBNull(8) ? null : r.GetDateTime(8), r.GetDateTime(9), r.IsDBNull(10) ? null : r.GetDateTime(10), r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12), r.IsDBNull(13) ? null : r.GetInt64(13), r.IsDBNull(14) ? null : r.GetInt32(14), r.IsDBNull(15) ? null : r.GetDateTime(15), r.IsDBNull(16) ? null : r.GetString(16), r.IsDBNull(17) ? null : r.GetDateTime(17), r.IsDBNull(18) ? null : r.GetDateTime(18), r.IsDBNull(19) ? null : r.GetString(19));
        }
        return result;
    }

    private async Task<long> CountRowsWithPrefixAsync(string prefix, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString); await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand($"SELECT COUNT_BIG(*) FROM {FullTableName} WHERE [Id] LIKE @Prefix;", conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@Prefix", SqlDbType.NVarChar, 128).Value = prefix + "%";
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task ExecuteAsync(string connStr, string sql, CancellationToken ct) { await using var conn = new SqlConnection(connStr); await conn.OpenAsync(ct); await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 }; await cmd.ExecuteNonQueryAsync(ct); }

    private sealed class DeadlockEventLogger(Action onDeadlockRetry) : ILogger<SqlServerOutbox>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Debug;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? ex, Func<TState, Exception?, string> formatter) { if (logLevel == LogLevel.Debug && formatter(state, ex).Contains("chosen as deadlock victim", StringComparison.Ordinal)) onDeadlockRetry(); }
    }

    internal static long? ComputeMonotonicDelta(long? before, long? after) => before.HasValue && after.HasValue && after.Value >= before.Value ? after.Value - before.Value : null;
    internal static long? ComputePeakLogBytes(long? openingLog, long? closingLog, long? sampledPeakLog, bool anyReadFailed)
    {
        if (anyReadFailed || !openingLog.HasValue || !closingLog.HasValue) return null;
        var peak = Math.Max(openingLog.Value, closingLog.Value);
        return sampledPeakLog.HasValue ? Math.Max(peak, sampledPeakLog.Value) : peak;
    }

    private sealed class SqlServerArmObserver(string connStr, string fullTableName, string workApp, string cleanApp) : IArmObserver
    {
        private readonly ConcurrentQueue<double> _batchDurationsMs = new();
        private readonly ConcurrentQueue<string> _notes = new();
        private SqlClientBatchListener? _listener;
        private IDisposable? _diagSub;
        private CancellationTokenSource? _samplerCts;
        private Task? _samplerTask;
        private DmvSnapshot? _before;
        private long _logPeak, _maxWaitMs;
        private int _peakTotalLocks, _blockedSamples, _locksOk, _waitsOk, _logOk, _logFailed, _samplerFailed;

        public async Task StartAsync(CancellationToken ct)
        {
            _listener = new SqlClientBatchListener(fullTableName, _batchDurationsMs);
            _diagSub = DiagnosticListener.AllListeners.Subscribe(_listener);
            _before = await TryReadDmvSnapshotAsync(ct);
            if (_before?.LogUsedBytes is null) Interlocked.Exchange(ref _logFailed, 1);
            _samplerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _samplerTask = Task.Run(() => SampleLoopAsync(_samplerCts.Token), _samplerCts.Token);
        }

        public async Task<CleanupObservation> StopAsync(TimeSpan shutdownTimeout, CancellationToken ct)
        {
            await StopSamplerAsync(shutdownTimeout);
            _diagSub?.Dispose(); _listener?.Dispose(); _diagSub = null; _listener = null;
            var after = await TryReadDmvSnapshotAsync(ct);
            if (after?.LogUsedBytes is null) Interlocked.Exchange(ref _logFailed, 1);
            var (promos, failed, batches) = (ComputeMonotonicDelta(_before?.Promos, after?.Promos), Volatile.Read(ref _samplerFailed) > 0, _batchDurationsMs.ToArray());
            var logPeak = ComputePeakLogBytes(_before?.LogUsedBytes, after?.LogUsedBytes, Volatile.Read(ref _logOk) > 0 ? Volatile.Read(ref _logPeak) : null, failed || Volatile.Read(ref _logFailed) > 0);
            return new CleanupObservation(batches.Length, batches, LoadStats.ComputePercentiles(batches), promos, ComputeMonotonicDelta(_before?.RowWaitMs, after?.RowWaitMs), ComputeMonotonicDelta(_before?.PageWaitMs, after?.PageWaitMs), !failed && Volatile.Read(ref _locksOk) > 0 ? Volatile.Read(ref _peakTotalLocks) : null, promos.HasValue ? promos.Value > 0 : null, !failed && Volatile.Read(ref _waitsOk) > 0 ? Volatile.Read(ref _blockedSamples) : null, !failed && Volatile.Read(ref _waitsOk) > 0 ? Volatile.Read(ref _maxWaitMs) : null, logPeak, _notes.ToArray());
        }

        public async ValueTask DisposeAsync() { try { await StopSamplerAsync(TimeSpan.FromSeconds(5)); } catch { } _diagSub?.Dispose(); _listener?.Dispose(); _samplerCts?.Dispose(); }
        private async Task StopSamplerAsync(TimeSpan timeout) { if (_samplerCts is null) return; await _samplerCts.CancelAsync(); if (_samplerTask is not null) { try { await _samplerTask.WaitAsync(timeout); } catch (TimeoutException) { throw new TimeoutException($"Task 'sampler' did not stop within {timeout.TotalSeconds:F1}s."); } finally { if (_samplerTask.IsCompleted) _samplerTask = null; } } }

        private async Task SampleLoopAsync(CancellationToken ct)
        {
            try { await using var conn = new SqlConnection(connStr); await conn.OpenAsync(ct); while (!ct.IsCancellationRequested) { await SampleOnceAsync(conn, ct); await Task.Delay(25, ct); } }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (SqlException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { Interlocked.Exchange(ref _samplerFailed, 1); _notes.Enqueue($"DMV sampler failed (sampled metrics marked not available): {ex.Message}"); }
        }

        private async Task SampleOnceAsync(SqlConnection conn, CancellationToken ct)
        {
            const string sql = @"DECLARE @ObjId INT = OBJECT_ID(@TableName);
                SELECT COUNT(*) FROM sys.dm_tran_locks tl JOIN sys.dm_exec_sessions s ON s.session_id=tl.request_session_id LEFT JOIN sys.partitions p ON tl.resource_type IN (N'KEY',N'PAGE',N'RID',N'HOBT') AND p.hobt_id=tl.resource_associated_entity_id
                WHERE tl.resource_database_id=DB_ID() AND tl.request_status=N'GRANT' AND s.program_name=@CleanApp AND ((tl.resource_type=N'OBJECT' AND tl.resource_associated_entity_id=@ObjId) OR p.object_id=@ObjId);
                SELECT wt.wait_duration_ms FROM sys.dm_os_waiting_tasks wt JOIN sys.dm_exec_sessions ws ON ws.session_id=wt.session_id JOIN sys.dm_exec_sessions bs ON bs.session_id=wt.blocking_session_id WHERE ws.program_name=@WorkApp AND bs.program_name=@CleanApp;
                SELECT used_log_space_in_bytes FROM sys.dm_db_log_space_usage;";
            await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 15 };
            cmd.Parameters.Add("@TableName", SqlDbType.NVarChar, 300).Value = fullTableName;
            cmd.Parameters.Add("@WorkApp", SqlDbType.NVarChar, 128).Value = workApp;
            cmd.Parameters.Add("@CleanApp", SqlDbType.NVarChar, 128).Value = cleanApp;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) { Interlocked.Exchange(ref _locksOk, 1); UpdateMax(ref _peakTotalLocks, r.GetInt32(0)); }
            if (await r.NextResultAsync(ct)) { Interlocked.Exchange(ref _waitsOk, 1); while (await r.ReadAsync(ct)) { Interlocked.Increment(ref _blockedSamples); UpdateMax(ref _maxWaitMs, r.IsDBNull(0) ? 0L : r.GetInt64(0)); } }
            if (await r.NextResultAsync(ct) && await r.ReadAsync(ct) && !r.IsDBNull(0)) { Interlocked.Exchange(ref _logOk, 1); UpdateMax(ref _logPeak, r.GetInt64(0)); }
            else Interlocked.Exchange(ref _logFailed, 1);
        }

        private async Task<DmvSnapshot?> TryReadDmvSnapshotAsync(CancellationToken ct)
        {
            try
            {
                await using var conn = new SqlConnection(connStr); await conn.OpenAsync(ct);
                const string sql = "SELECT ISNULL(SUM(index_lock_promotion_count),0),ISNULL(SUM(row_lock_wait_in_ms),0),ISNULL(SUM(page_lock_wait_in_ms),0),(SELECT used_log_space_in_bytes FROM sys.dm_db_log_space_usage) FROM sys.dm_db_index_operational_stats(DB_ID(),OBJECT_ID(@TableName),NULL,NULL);";
                await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 30 };
                cmd.Parameters.Add("@TableName", SqlDbType.NVarChar, 300).Value = fullTableName;
                await using var r = await cmd.ExecuteReaderAsync(ct);
                return await r.ReadAsync(ct) ? new DmvSnapshot(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3)) : null;
            }
            catch (Exception ex) { _notes.Enqueue($"dm_db_index_operational_stats/log snapshot unavailable: {ex.Message}"); return null; }
        }

        private static void UpdateMax(ref int target, int val) { int c; while (val > (c = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, val, c) != c) { } }
        private static void UpdateMax(ref long target, long val) { long c; while (val > (c = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, val, c) != c) { } }
        private sealed record DmvSnapshot(long Promos, long RowWaitMs, long PageWaitMs, long? LogUsedBytes);

        private sealed class SqlClientBatchListener(string tableName, ConcurrentQueue<double> batchDurationsMs) : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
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
                var t = ev.Value.GetType();
                if (ev.Key == "Microsoft.Data.SqlClient.WriteCommandBefore" && t.GetProperty("OperationId", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ev.Value) is Guid opId && t.GetProperty("Command", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ev.Value) is SqlCommand cmd && cmd.CommandText.StartsWith("DELETE TOP", StringComparison.OrdinalIgnoreCase) && cmd.CommandText.Contains(tableName, StringComparison.OrdinalIgnoreCase)) _inFlight[opId] = Stopwatch.GetTimestamp();
                else if (ev.Key is "Microsoft.Data.SqlClient.WriteCommandAfter" or "Microsoft.Data.SqlClient.WriteCommandError" && t.GetProperty("OperationId", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ev.Value) is Guid doneId && _inFlight.TryRemove(doneId, out var started)) batchDurationsMs.Enqueue(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        }
    }
}
