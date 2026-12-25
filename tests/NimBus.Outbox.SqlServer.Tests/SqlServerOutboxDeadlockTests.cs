#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Outbox;
using NimBus.Outbox.SqlServer;

namespace NimBus.Outbox.SqlServer.Tests;

/// <summary>
/// Env-gated deterministic tests (set <c>NIMBUS_SQL_TEST_CONNECTION</c> to run; otherwise
/// inconclusive) that force SQL Server deadlock error 1205 against <see cref="SqlServerOutbox"/>
/// without relying on query plans or timing races, under both locking READ COMMITTED and
/// READ_COMMITTED_SNAPSHOT.
/// </summary>
[TestClass]
public sealed class SqlServerOutboxDeadlockTests
{
    [TestMethod]
    public async Task ClaimPendingAsync_retries_and_succeeds_after_deadlock()
    {
        var options = CreateOptions();
        await AssertClaimSurvivesDeadlockAsync(options);
    }

    [TestMethod]
    public async Task ClaimPendingAsync_retries_and_succeeds_after_deadlock_under_read_committed_snapshot()
    {
        var serverConnectionString = GetConnectionString();
        var databaseName = $"nimbus_obx_dl_{Guid.NewGuid():N}"[..30];
        await ExecuteOnServerAsync(
            serverConnectionString,
            $"CREATE DATABASE [{databaseName}]; ALTER DATABASE [{databaseName}] SET READ_COMMITTED_SNAPSHOT ON;");

        try
        {
            var builder = new SqlConnectionStringBuilder(serverConnectionString) { InitialCatalog = databaseName };
            var options = new SqlServerOutboxOptions { ConnectionString = builder.ConnectionString };
            Assert.IsTrue(await IsReadCommittedSnapshotOnAsync(builder.ConnectionString, databaseName));

            await AssertClaimSurvivesDeadlockAsync(options);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await ExecuteOnServerAsync(
                serverConnectionString,
                $"ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{databaseName}];");
        }
    }

    [TestMethod]
    public async Task ClaimPendingAsync_yields_to_normal_priority_checkpoint_as_victim_and_does_not_leak_priority_to_pool()
    {
        var options = CreateOptions();
        var pooledConnectionString = new SqlConnectionStringBuilder(options.ConnectionString)
        {
            Pooling = true,
            MaxPoolSize = 1,
        }.ConnectionString;
        var pooledOptions = new SqlServerOutboxOptions
        {
            ConnectionString = pooledConnectionString,
            Schema = options.Schema,
            TableName = options.TableName,
        };
        var outbox = new SqlServerOutbox(pooledOptions);
        await outbox.EnsureTableExistsAsync();
        await outbox.StoreBatchAsync([CreateRow("p-1", "s-1"), CreateRow("p-2", "s-1")]);

        // Helper runs at NORMAL priority (like a checkpoint) with zero log bytes written, while
        // ClaimPendingAsync has already logged BEGIN TRAN + sp_getapplock. Without
        // SET DEADLOCK_PRIORITY LOW on ClaimPendingAsync, SQL Server picks the zero-log helper as
        // the victim instead of the claim.
        var claimLockResource = $"NimBus.Outbox.Claim/{options.Schema}.{options.TableName}";
        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            var helperSpid = await GetSpidAsync(helper);
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();

            await using (var holdTable = new SqlCommand(
                $"SET DEADLOCK_PRIORITY NORMAL; SELECT TOP 0 1 FROM {FullTableName(options)} WITH (TABLOCKX, HOLDLOCK);",
                helper,
                tx))
            {
                await holdTable.ExecuteNonQueryAsync();
            }

            var claimTask = Task.Run(() => outbox.ClaimPendingAsync(10, "replica-claim", TimeSpan.FromMinutes(1)));
            var waitingPriority = await WaitForSessionBlockedByHelperHoldingAppLockAsync(options.ConnectionString, helperSpid);
            Assert.AreEqual(-5, waitingPriority, "Waiting ClaimPendingAsync session must run at DEADLOCK_PRIORITY LOW (-5).");

            // Completing the cycle: helper asks for the claim app lock. Claim (LOW) must be the
            // victim, so helper must acquire the app lock without receiving 1205.
            await using (var takeAppLock = new SqlCommand(@"
                DECLARE @r INT;
                EXEC @r = sp_getapplock
                    @Resource = @Resource,
                    @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction',
                    @LockTimeout = 30000;
                SELECT @r;", helper, tx))
            {
                takeAppLock.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = claimLockResource;
                var lockResult = (int)(await takeAppLock.ExecuteScalarAsync())!;
                Assert.IsTrue(lockResult >= 0, $"Normal-priority helper should have won the deadlock and acquired the app lock, got {lockResult}.");
            }

            await tx.RollbackAsync();

            var claimed = await claimTask;
            CollectionAssert.AreEqual(new[] { "p-1", "p-2" }, claimed.Select(m => m.Id).ToArray());
        }

        // MaxPoolSize = 1 forces reuse of the single pooled SQL session ClaimPendingAsync used.
        // Verify DEADLOCK_PRIORITY did not stick as LOW (-5) on the pooled session.
        await using (var reused = new SqlConnection(pooledConnectionString))
        {
            await reused.OpenAsync();
            Assert.AreEqual(0, await GetDeadlockPriorityAsync(reused), "Pooled connection must reset DEADLOCK_PRIORITY to NORMAL (0) after a deadlocked claim.");
        }

        // Also check after a clean (non-deadlocked) claim.
        await outbox.StoreAsync(CreateRow("p-3", "s-2"));
        var secondClaim = await outbox.ClaimPendingAsync(10, "replica-claim", TimeSpan.FromMinutes(1));
        CollectionAssert.AreEqual(new[] { "p-3" }, secondClaim.Select(m => m.Id).ToArray());

        await using (var reusedAfterClean = new SqlConnection(pooledConnectionString))
        {
            await reusedAfterClean.OpenAsync();
            Assert.AreEqual(0, await GetDeadlockPriorityAsync(reusedAfterClean), "Pooled connection must reset DEADLOCK_PRIORITY to NORMAL (0) after a clean claim.");
        }
    }

    [TestMethod]
    public async Task ClaimPendingAsync_respects_cancellation_while_waiting_and_does_not_leak_priority_to_pool()
    {
        var options = CreateOptions();
        var pooledConnectionString = new SqlConnectionStringBuilder(options.ConnectionString)
        {
            Pooling = true,
            MaxPoolSize = 1,
        }.ConnectionString;
        var pooledOptions = new SqlServerOutboxOptions
        {
            ConnectionString = pooledConnectionString,
            Schema = options.Schema,
            TableName = options.TableName,
        };
        var outbox = new SqlServerOutbox(pooledOptions);
        await outbox.EnsureTableExistsAsync();
        await outbox.StoreAsync(CreateRow("cancel-1", "s-1"));

        using var cts = new CancellationTokenSource();
        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            var helperSpid = await GetSpidAsync(helper);
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();

            await using (var holdTable = new SqlCommand(
                $"SELECT TOP 0 1 FROM {FullTableName(options)} WITH (TABLOCKX, HOLDLOCK);",
                helper,
                tx))
            {
                await holdTable.ExecuteNonQueryAsync();
            }

            var claimTask = Task.Run(() => outbox.ClaimPendingAsync(10, "replica-cancel", TimeSpan.FromMinutes(1), cts.Token));
            var waitingPriority = await WaitForSessionBlockedByHelperHoldingAppLockAsync(options.ConnectionString, helperSpid);
            Assert.AreEqual(-5, waitingPriority, "Waiting ClaimPendingAsync session must run at DEADLOCK_PRIORITY LOW (-5).");

            var startedCancel = Stopwatch.GetTimestamp();
            await cts.CancelAsync();
            // Accept only cancellation (OperationCanceledException, or SqlClient's Number 0 user
            // cancellation — never a -2 command timeout or another SQL error) well under 30 s.
            try
            {
                await claimTask;
                Assert.Fail("Cancelled ClaimPendingAsync should have thrown.");
            }
            catch (OperationCanceledException)
            {
            }
            catch (SqlException ex) when (cts.IsCancellationRequested && IsSqlClientUserCancellation(ex))
            {
            }

            var elapsed = Stopwatch.GetElapsedTime(startedCancel);
            Assert.IsTrue(
                elapsed < TimeSpan.FromSeconds(5),
                $"Cancellation while waiting on locks must return promptly well under 30 s; took {elapsed.TotalSeconds:F2} s.");

            await tx.RollbackAsync();
        }

        // Directly after a failed/cancelled claim, the reused pooled connection must be back at NORMAL (0).
        await using (var reusedAfterFailed = new SqlConnection(pooledConnectionString))
        {
            await reusedAfterFailed.OpenAsync();
            Assert.AreEqual(0, await GetDeadlockPriorityAsync(reusedAfterFailed), "Pooled connection must reset DEADLOCK_PRIORITY to NORMAL (0) directly after a failed claim.");
        }
    }

    [TestMethod]
    public async Task ClaimPendingAsync_respects_cancellation_during_retry_wait_and_does_not_run_next_attempt()
    {
        var options = CreateOptions();
        var pooledConnectionString = new SqlConnectionStringBuilder(options.ConnectionString)
        {
            Pooling = true,
            MaxPoolSize = 1,
        }.ConnectionString;
        var pooledOptions = new SqlServerOutboxOptions
        {
            ConnectionString = pooledConnectionString,
            Schema = options.Schema,
            TableName = options.TableName,
        };

        using var cts = new CancellationTokenSource();
        long cancelTimestamp = 0;
        var wasCancelledWhenLogged = true;
        var logger = new RecordingLogger<SqlServerOutbox>((level, message) =>
        {
            if (level == LogLevel.Debug
                && message.Contains("retrying attempt 3", StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref cancelTimestamp, Stopwatch.GetTimestamp(), 0) == 0)
            {
                // Attempt 3's production Task.Delay is 45..192 ms. Cancel after 5 ms so
                // Task.Delay starts with an uncancelled token and is cancelled while the
                // production delay is actively waiting.
                cts.CancelAfter(5);
                wasCancelledWhenLogged = cts.IsCancellationRequested;
            }
        });
        var outbox = new SqlServerOutbox(pooledOptions, logger);
        await outbox.EnsureTableExistsAsync();
        await outbox.StoreAsync(CreateRow("cancel-wait-1", "s-1"));

        var claimLockResource = $"NimBus.Outbox.Claim/{options.Schema}.{options.TableName}";
        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            var helperSpid = await GetSpidAsync(helper);
            await SetSessionDeadlockPriorityAsync(helper, "HIGH");

            Task<IReadOnlyList<OutboxMessage>>? claimTask = null;
            for (var round = 1; round <= 3; round++)
            {
                await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();

                await using (var holdTable = new SqlCommand(
                    $"SELECT TOP 0 1 FROM {FullTableName(options)} WITH (TABLOCKX, HOLDLOCK);",
                    helper,
                    tx))
                {
                    await holdTable.ExecuteNonQueryAsync();
                }

                claimTask ??= Task.Run(() => outbox.ClaimPendingAsync(10, "replica-cancel-wait", TimeSpan.FromMinutes(1), cts.Token));
                await WaitForSessionBlockedByHelperHoldingAppLockAsync(options.ConnectionString, helperSpid);

                await using (var takeAppLock = new SqlCommand(@"
                    DECLARE @r INT;
                    EXEC @r = sp_getapplock
                        @Resource = @Resource,
                        @LockMode = 'Exclusive',
                        @LockOwner = 'Transaction',
                        @LockTimeout = 30000;
                    SELECT @r;", helper, tx))
                {
                    takeAppLock.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = claimLockResource;
                    var lockResult = (int)(await takeAppLock.ExecuteScalarAsync())!;
                    Assert.IsTrue(lockResult >= 0, $"High-priority helper should win deadlock round {round}, got {lockResult}.");
                }

                await tx.RollbackAsync();
            }

            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => claimTask!);
            Assert.AreNotEqual(0L, Volatile.Read(ref cancelTimestamp), "Cancellation must have been scheduled when attempt 3 entered the retry wait.");
            Assert.IsFalse(wasCancelledWhenLogged, "Token must still be uncancelled when production Task.Delay begins waiting.");
            var elapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref cancelTimestamp));
            Assert.IsTrue(
                elapsed < TimeSpan.FromSeconds(5),
                $"Cancellation during production retry wait must return promptly; took {elapsed.TotalSeconds:F2} s.");
        }

        var retryLogs = logger.Entries.Where(e => e.Level == LogLevel.Debug && e.Message.Contains("retrying attempt", StringComparison.Ordinal)).ToList();
        Assert.AreEqual(3, retryLogs.Count, "Three retry waits should have been logged before cancellation stopped attempt 4.");
        Assert.IsTrue(retryLogs.All(r => r.Message.Contains("SQL error 1205", StringComparison.Ordinal)), "Each retry log must report SQL error 1205 as the cause.");

        // Attempt 4 must never have claimed the row, and the pooled session must be back at NORMAL (0).
        var claimedByOther = await outbox.ClaimPendingAsync(10, "replica-after-cancel", TimeSpan.FromMinutes(1));
        CollectionAssert.AreEqual(new[] { "cancel-wait-1" }, claimedByOther.Select(m => m.Id).ToArray());

        await using (var reused = new SqlConnection(pooledConnectionString))
        {
            await reused.OpenAsync();
            Assert.AreEqual(0, await GetDeadlockPriorityAsync(reused), "Pooled connection must reset DEADLOCK_PRIORITY to NORMAL (0) after cancellation during retry wait.");
        }
    }

    [TestMethod]
    public async Task MarkClaimedAsDispatchedAsync_retries_only_the_deadlocked_batch_and_returns_all_ids()
    {
        var options = CreateOptions();
        var logger = new RecordingLogger<SqlServerOutbox>();
        var outbox = new SqlServerOutbox(options, logger);
        await outbox.EnsureTableExistsAsync();

        // 150 rows span two 100-row checkpoint batches (0..99, then 100..149). A test-only
        // ROWVERSION column detects any second write to Batch 1 (even though ISNULL keeps
        // DispatchedAtUtc unchanged), and a CHECK constraint on Batch 2's row-100 acquires a lock
        // on DeadlockGate after the UPDATE has locked OutboxMessages — forcing a 1205 in Batch 2
        // regardless of the order SQL Server reads rows.
        await ExecuteAsync(options, $@"
            ALTER TABLE {FullTableName(options)} ADD [TestVersion] ROWVERSION NOT NULL;
            CREATE TABLE [{options.Schema}].[DeadlockGate] ([Id] INT NOT NULL PRIMARY KEY, [Touch] INT NOT NULL);
            INSERT INTO [{options.Schema}].[DeadlockGate] ([Id], [Touch]) VALUES (1, 0);");
        await ExecuteAsync(options, $@"
            CREATE FUNCTION [{options.Schema}].[CheckBatch2DeadlockGate](@id NVARCHAR(128), @dispatchedAtUtc DATETIME2)
            RETURNS BIT
            AS
            BEGIN
                IF @id = N'row-100' AND @dispatchedAtUtc IS NOT NULL
                BEGIN
                    DECLARE @touch INT;
                    SELECT @touch = [Touch] FROM [{options.Schema}].[DeadlockGate] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = 1;
                END
                RETURN 1;
            END;");
        await ExecuteAsync(options, $@"
            ALTER TABLE {FullTableName(options)}
            ADD CONSTRAINT [CK_Batch2DeadlockGate] CHECK ([{options.Schema}].[CheckBatch2DeadlockGate]([Id], [DispatchedAtUtc]) = 1);");

        var rows = Enumerable.Range(0, 150).Select(i => CreateRow($"row-{i:D3}", $"s-{i % 5}")).ToList();
        await outbox.StoreBatchAsync(rows);
        var claimed = await outbox.ClaimPendingAsync(150, "replica-1", TimeSpan.FromMinutes(1));
        Assert.AreEqual(150, claimed.Count);

        IReadOnlyCollection<string> checkpointed;
        DateTime batch1DispatchedBeforeDeadlock;
        byte[] batch1RowVersionBeforeDeadlock;
        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            await SetSessionDeadlockPriorityAsync(helper, "HIGH");
            var helperSpid = await GetSpidAsync(helper);
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();
            await LockDeadlockGateAsync(options, helper, tx);

            var writerTask = Task.Run(() => outbox.MarkClaimedAsDispatchedAsync("replica-1", rows.Select(r => r.Id)));
            await WaitForSessionBlockedByHelperAsync(options.ConnectionString, helperSpid, writerTask);

            // Batch 1 has already committed before Batch 2 blocked on DeadlockGate; capture both
            // its timestamp and its ROWVERSION.
            batch1DispatchedBeforeDeadlock = await ReadDispatchedAtUtcAsync(options, "row-000");
            batch1RowVersionBeforeDeadlock = await ReadRowVersionAsync(options, "row-000");

            // Helper holds DeadlockGate (X) and requests TABLOCKX on OutboxMessages, which Batch 2
            // holds (IX/X) while waiting on DeadlockGate: order-independent 1205 in Batch 2.
            await TriggerTableDeadlockAndRollbackAsync(options, helper, tx);
            checkpointed = await writerTask;
        }

        CollectionAssert.AreEquivalent(rows.Select(r => r.Id).ToArray(), checkpointed.ToArray());
        Assert.AreEqual(150, checkpointed.Count, "No id may be returned twice after retrying a deadlocked batch.");
        Assert.AreEqual(0L, await outbox.GetPendingCountAsync());
        Assert.AreEqual(
            batch1DispatchedBeforeDeadlock,
            await ReadDispatchedAtUtcAsync(options, "row-000"),
            "Batch 1 must stay committed with its original timestamp while only Batch 2 retries.");
        CollectionAssert.AreEqual(
            batch1RowVersionBeforeDeadlock,
            await ReadRowVersionAsync(options, "row-000"),
            "Batch 1 rowversion must not change, proving Batch 1 was not written twice.");
        Assert.IsTrue(
            logger.Entries.Any(entry => entry.Level == LogLevel.Debug
                && entry.Message.Contains("1205", StringComparison.Ordinal)
                && entry.Message.Contains(nameof(SqlServerOutbox.MarkClaimedAsDispatchedAsync), StringComparison.Ordinal)),
            "Batch 2 must have deadlocked and retried.");
    }

    [TestMethod]
    public async Task RecordDispatchFailureAsync_retries_and_succeeds_after_deadlock()
    {
        var options = CreateOptions();
        var outbox = new SqlServerOutbox(options);
        await outbox.EnsureTableExistsAsync();
        await outbox.StoreAsync(CreateRow("fail-1", "s-1"));
        var claimed = await outbox.ClaimPendingAsync(10, "replica-1", TimeSpan.FromMinutes(1));
        Assert.AreEqual(1, claimed.Count);

        await InstallWriterDeadlockTriggerAsync(options, targetIdCondition: "[Id] = N'fail-1'");

        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            await SetSessionDeadlockPriorityAsync(helper, "HIGH");
            var helperSpid = await GetSpidAsync(helper);
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();
            await LockDeadlockGateAsync(options, helper, tx);

            var writerTask = Task.Run(() => outbox.RecordDispatchFailureAsync("fail-1", "replica-1", "boom", TimeSpan.Zero, park: true));
            await WaitForSessionBlockedByHelperAsync(options.ConnectionString, helperSpid, writerTask);
            await TriggerTableDeadlockAndRollbackAsync(options, helper, tx);

            await writerTask;
        }

        Assert.AreEqual(1L, await outbox.GetParkedCountAsync());
        Assert.AreEqual(2L, await ReadTriggerCounterAsync(options), "Failure update should deadlock once and succeed on retry.");
    }

    [TestMethod]
    public async Task ReleaseClaimsAsync_retries_and_succeeds_after_deadlock()
    {
        var options = CreateOptions();
        var outbox = new SqlServerOutbox(options);
        await outbox.EnsureTableExistsAsync();
        await outbox.StoreAsync(CreateRow("rel-1", "s-1"));
        var claimed = await outbox.ClaimPendingAsync(10, "replica-1", TimeSpan.FromMinutes(1));
        Assert.AreEqual(1, claimed.Count);

        await InstallWriterDeadlockTriggerAsync(options, targetIdCondition: "[Id] = N'rel-1'");

        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            await SetSessionDeadlockPriorityAsync(helper, "HIGH");
            var helperSpid = await GetSpidAsync(helper);
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();
            await LockDeadlockGateAsync(options, helper, tx);

            var writerTask = Task.Run(() => outbox.ReleaseClaimsAsync("replica-1", ["rel-1"]));
            await WaitForSessionBlockedByHelperAsync(options.ConnectionString, helperSpid, writerTask);
            await TriggerTableDeadlockAndRollbackAsync(options, helper, tx);

            await writerTask;
        }

        Assert.AreEqual(2L, await ReadTriggerCounterAsync(options));
        // Drop the trigger before calling ClaimPendingAsync (which uses OUTPUT without INTO).
        await ExecuteAsync(options, $"DROP TRIGGER [{options.Schema}].[TR_ForceDeadlock];");
        var reclaimed = await outbox.ClaimPendingAsync(10, "replica-2", TimeSpan.FromMinutes(1));
        CollectionAssert.AreEqual(new[] { "rel-1" }, reclaimed.Select(m => m.Id).ToArray());
    }

    [TestMethod]
    public async Task RequeueParkedAsync_retries_and_succeeds_after_deadlock()
    {
        var options = CreateOptions();
        var outbox = new SqlServerOutbox(options);
        await outbox.EnsureTableExistsAsync();
        await outbox.StoreAsync(CreateRow("park-1", "s-1"));
        _ = await outbox.ClaimPendingAsync(10, "replica-1", TimeSpan.FromMinutes(1));
        await outbox.RecordDispatchFailureAsync("park-1", "replica-1", "poison", TimeSpan.Zero, park: true);
        Assert.AreEqual(1L, await outbox.GetParkedCountAsync());

        await InstallWriterDeadlockTriggerAsync(options, targetIdCondition: "[Id] = N'park-1'");

        int requeued;
        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            await SetSessionDeadlockPriorityAsync(helper, "HIGH");
            var helperSpid = await GetSpidAsync(helper);
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();
            await LockDeadlockGateAsync(options, helper, tx);

            var writerTask = Task.Run(() => outbox.RequeueParkedAsync("park-1"));
            await WaitForSessionBlockedByHelperAsync(options.ConnectionString, helperSpid, writerTask);
            await TriggerTableDeadlockAndRollbackAsync(options, helper, tx);

            requeued = await writerTask;
        }

        Assert.AreEqual(1, requeued);
        Assert.AreEqual(0L, await outbox.GetParkedCountAsync());
        Assert.AreEqual(2L, await ReadTriggerCounterAsync(options));
    }

    [TestMethod]
    public async Task Legacy_MarkAsDispatchedAsync_retries_and_succeeds_after_deadlock()
    {
        var options = CreateOptions();
        var outbox = new SqlServerOutbox(options);
        await outbox.EnsureTableExistsAsync();
        await outbox.StoreBatchAsync([CreateRow("leg-1", "s-1"), CreateRow("leg-2", "s-2")]);

        await InstallWriterDeadlockTriggerAsync(options, targetIdCondition: "[Id] IN (N'leg-1', N'leg-2')");

        // Single-id overload
        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            await SetSessionDeadlockPriorityAsync(helper, "HIGH");
            var helperSpid = await GetSpidAsync(helper);
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();
            await LockDeadlockGateAsync(options, helper, tx);

            var writerTask = Task.Run(() => outbox.MarkAsDispatchedAsync("leg-1"));
            await WaitForSessionBlockedByHelperAsync(options.ConnectionString, helperSpid, writerTask);
            await TriggerTableDeadlockAndRollbackAsync(options, helper, tx);

            await writerTask;
        }

        // Batch overload
        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            await SetSessionDeadlockPriorityAsync(helper, "HIGH");
            var helperSpid = await GetSpidAsync(helper);
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();
            await LockDeadlockGateAsync(options, helper, tx);

            var writerTask = Task.Run(() => outbox.MarkAsDispatchedAsync(["leg-2"]));
            await WaitForSessionBlockedByHelperAsync(options.ConnectionString, helperSpid, writerTask);
            await TriggerTableDeadlockAndRollbackAsync(options, helper, tx);

            await writerTask;
        }

        Assert.AreEqual(0L, await outbox.GetPendingCountAsync());
        Assert.AreEqual(4L, await ReadTriggerCounterAsync(options));
    }

    [TestMethod]
    public async Task Ambient_TransactionScope_does_not_retry_and_propagates_original_1205()
    {
        var options = CreateOptions();
        var outbox = new SqlServerOutbox(options);
        await outbox.EnsureTableExistsAsync();
        await outbox.StoreAsync(CreateRow("scope-1", "s-1"));
        _ = await outbox.ClaimPendingAsync(10, "replica-1", TimeSpan.FromMinutes(1));

        await InstallWriterDeadlockTriggerAsync(options, targetIdCondition: "[Id] = N'scope-1'");

        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            await SetSessionDeadlockPriorityAsync(helper, "HIGH");
            var helperSpid = await GetSpidAsync(helper);
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();
            await LockDeadlockGateAsync(options, helper, tx);

            var writerTask = Task.Run(async () =>
            {
                using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                await outbox.RecordDispatchFailureAsync("scope-1", "replica-1", "boom", TimeSpan.Zero, park: true);
                scope.Complete();
            });

            await WaitForSessionBlockedByHelperAsync(options.ConnectionString, helperSpid, writerTask);
            await TriggerTableDeadlockAndRollbackAsync(options, helper, tx);

            var ex = await Assert.ThrowsExactlyAsync<SqlException>(() => writerTask);
            Assert.AreEqual(SqlServerOutbox.SqlDeadlockErrorNumber, ex.Number, "The original SQL 1205 exception must propagate out of a TransactionScope.");
        }

        Assert.AreEqual(1L, await ReadTriggerCounterAsync(options), "Inside a caller TransactionScope, the operation must run once with zero retries.");
    }

    [TestMethod]
    public async Task Synchronous_TransactionScope_without_async_flow_does_not_retry_later_batch_on_1205()
    {
        var options = CreateOptions();
        var logger = new RecordingLogger<SqlServerOutbox>();
        var outbox = new SqlServerOutbox(options, logger);
        // Warm up the outbox so EnsureInitializedAsync completes synchronously on the caller's thread.
        await outbox.EnsureTableExistsAsync();

        await ExecuteAsync(options, $@"
            CREATE TABLE [{options.Schema}].[DeadlockGate] ([Id] INT NOT NULL PRIMARY KEY, [Touch] INT NOT NULL);
            INSERT INTO [{options.Schema}].[DeadlockGate] ([Id], [Touch]) VALUES (1, 0);");
        await ExecuteAsync(options, $@"
            CREATE FUNCTION [{options.Schema}].[CheckBatch2DeadlockGate](@id NVARCHAR(128), @dispatchedAtUtc DATETIME2)
            RETURNS BIT
            AS
            BEGIN
                IF @id = N'row-100' AND @dispatchedAtUtc IS NOT NULL
                BEGIN
                    DECLARE @touch INT;
                    SELECT @touch = [Touch] FROM [{options.Schema}].[DeadlockGate] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = 1;
                END
                RETURN 1;
            END;");
        await ExecuteAsync(options, $@"
            ALTER TABLE {FullTableName(options)}
            ADD CONSTRAINT [CK_Batch2DeadlockGate] CHECK ([{options.Schema}].[CheckBatch2DeadlockGate]([Id], [DispatchedAtUtc]) = 1);");

        var rows = Enumerable.Range(0, 150).Select(i => CreateRow($"row-{i:D3}", $"s-{i % 5}")).ToList();
        await outbox.StoreBatchAsync(rows);
        var claimed = await outbox.ClaimPendingAsync(150, "replica-1", TimeSpan.FromMinutes(1));
        Assert.AreEqual(150, claimed.Count);

        IReadOnlyCollection<string>? returnedIds = null;
        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            await SetSessionDeadlockPriorityAsync(helper, "HIGH");
            var helperSpid = await GetSpidAsync(helper);
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();
            await LockDeadlockGateAsync(options, helper, tx);

            // Synchronous caller using a default TransactionScope (no TransactionScopeAsyncFlowOption.Enabled).
            // After Batch 1 awaits on the enlisted connection, the Batch 2 continuation runs on a
            // thread-pool thread where Transaction.Current is null; the store must still remember
            // it started inside an ambient transaction and never retry Batch 2 on a new connection.
            var writerTask = Task.Run(() =>
            {
                using var scope = new TransactionScope();
                returnedIds = outbox.MarkClaimedAsDispatchedAsync("replica-1", rows.Select(r => r.Id)).GetAwaiter().GetResult();
                scope.Complete();
            });

            await WaitForSessionBlockedByHelperAsync(options.ConnectionString, helperSpid, writerTask);
            await TriggerTableDeadlockAndRollbackAsync(options, helper, tx);

            var ex = await Assert.ThrowsExactlyAsync<SqlException>(() => writerTask);
            Assert.AreEqual(SqlServerOutbox.SqlDeadlockErrorNumber, ex.Number, "Batch 2 deadlock inside a synchronous TransactionScope must surface 1205.");
        }

        Assert.IsNull(returnedIds, "No ids may be returned when the multi-batch call fails with 1205.");
        Assert.AreEqual(150L, await outbox.GetPendingCountAsync(), "Neither Batch 1 nor a retried Batch 2 may commit outside the rolled-back TransactionScope.");
        Assert.IsFalse(
            logger.Entries.Any(entry => entry.Level == LogLevel.Debug && entry.Message.Contains("retrying", StringComparison.OrdinalIgnoreCase)),
            "No deadlock retry may be attempted inside a caller's TransactionScope.");
    }

    [TestMethod]
    public async Task ClaimPendingAsync_applock_deadlock_minus_three_rolls_back_and_throws_while_timeout_minus_one_returns_empty()
    {
        var options = CreateOptions();
        options.ClaimLockTimeout = TimeSpan.FromMilliseconds(150);
        var pooledConnectionString = new SqlConnectionStringBuilder(options.ConnectionString)
        {
            Pooling = true,
            MaxPoolSize = 1,
        }.ConnectionString;
        var pooledOptions = new SqlServerOutboxOptions
        {
            ConnectionString = pooledConnectionString,
            Schema = options.Schema,
            TableName = options.TableName,
            ClaimLockTimeout = options.ClaimLockTimeout,
        };
        var outbox = new SqlServerOutbox(pooledOptions);
        await outbox.EnsureTableExistsAsync();
        await outbox.StoreAsync(CreateRow("applock-1", "s-1"));
        await ExecuteAsync(options, $@"
            CREATE TABLE [{options.Schema}].[DeadlockGate] ([Id] INT NOT NULL PRIMARY KEY, [Touch] INT NOT NULL);
            INSERT INTO [{options.Schema}].[DeadlockGate] ([Id], [Touch]) VALUES (1, 0);");

        var claimLockResource = $"NimBus.Outbox.Claim/{options.Schema}.{options.TableName}";

        // Part 1: -1 (timeout) stays an empty poll with no exception.
        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();
            await AcquireAppLockAsync(helper, tx, claimLockResource);

            var empty = await outbox.ClaimPendingAsync(10, "replica-timeout", TimeSpan.FromMinutes(1));
            Assert.AreEqual(0, empty.Count, "sp_getapplock timeout (-1) must remain an empty poll.");

            await tx.RollbackAsync();
        }

        // Part 2: -3 (deadlock victim on sp_getapplock) with the helper on the other side.
        // The caller's TransactionScope holds DeadlockGate (X) before ClaimPendingAsync requests
        // ClaimLockResource (which Helper holds at HIGH priority). Helper then asks for
        // DeadlockGate -> sp_getapplock returns -3 -> ClaimPendingAsync rolls back and throws
        // 51001 instead of silently returning empty.
        pooledOptions.ClaimLockTimeout = TimeSpan.FromSeconds(15);
        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            await SetSessionDeadlockPriorityAsync(helper, "HIGH");
            var helperSpid = await GetSpidAsync(helper);
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();
            await AcquireAppLockAsync(helper, tx, claimLockResource);

            var claimTask = Task.Run(async () =>
            {
                using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                // Same connection string as outbox so both opens reuse one lightweight local
                // transaction in the pool instead of promoting to a distributed transaction.
                await using (var gateConn = new SqlConnection(pooledConnectionString))
                {
                    await gateConn.OpenAsync();
                    await using var lockGate = new SqlCommand(
                        $"UPDATE [{options.Schema}].[DeadlockGate] SET [Touch] = [Touch] + 1 WHERE [Id] = 1;",
                        gateConn);
                    await lockGate.ExecuteNonQueryAsync();
                }

                _ = await outbox.ClaimPendingAsync(10, "replica-applock-dl", TimeSpan.FromMinutes(1));
                scope.Complete();
            });

            var waitingPriority = await WaitForSessionBlockedByHelperAsync(options.ConnectionString, helperSpid, claimTask);
            Assert.AreEqual(-5, waitingPriority, "ClaimPendingAsync waiting on sp_getapplock must run at DEADLOCK_PRIORITY LOW (-5).");

            await using (var requestGate = new SqlCommand(
                $"SELECT [Touch] FROM [{options.Schema}].[DeadlockGate] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = 1;",
                helper,
                tx))
            {
                await requestGate.ExecuteNonQueryAsync();
            }

            await tx.RollbackAsync();

            var ex = await Assert.ThrowsExactlyAsync<SqlException>(() => claimTask);
            Assert.AreEqual(SqlServerOutbox.AppLockDeadlockErrorNumber, ex.Number, "sp_getapplock -3 must throw 51001 instead of returning empty.");
            Assert.IsFalse(SqlServerOutbox.IsDeadlock(ex), "51001 must not be treated as a deadlock outside ClaimPendingAsync.");
            Assert.IsTrue(SqlServerOutbox.IsDeadlock(ex, includeAppLockDeadlock: true), "The 51001 applock-deadlock error must be classified as a deadlock for ClaimPendingAsync.");
        }

        // Directly after a failed claim (throwing 51001), the reused pooled connection must be NORMAL (0).
        await using (var reused = new SqlConnection(pooledConnectionString))
        {
            await reused.OpenAsync();
            Assert.AreEqual(0, await GetDeadlockPriorityAsync(reused), "Pooled connection must reset DEADLOCK_PRIORITY to NORMAL (0) directly after a failed claim.");
        }
    }

    [TestMethod]
    public async Task ClaimPendingAsync_retries_and_succeeds_after_applock_deadlock_minus_three_without_ambient_transaction()
    {
        var options = CreateOptions();
        var tag = Guid.NewGuid().ToString("N")[..16];
        var appName = $"NimBusAppLockRetry_{tag}";
        var gateResource = $"NimBus.Outbox.TestGate.{tag}";
        var triggerName = $"TR_NimBusAppLockRetry_{tag}";
        var claimLockResource = $"NimBus.Outbox.Claim/{options.Schema}.{options.TableName}";

        var claimConnectionString = new SqlConnectionStringBuilder(options.ConnectionString)
        {
            ApplicationName = appName,
            Pooling = false,
        }.ConnectionString;
        var claimOptions = new SqlServerOutboxOptions
        {
            ConnectionString = claimConnectionString,
            Schema = options.Schema,
            TableName = options.TableName,
            ClaimLockTimeout = TimeSpan.FromSeconds(15),
        };
        var logger = new RecordingLogger<SqlServerOutbox>();
        var outbox = new SqlServerOutbox(claimOptions, logger);
        await outbox.EnsureTableExistsAsync();
        await outbox.StoreBatchAsync([CreateRow("al-retry-1", "s-1"), CreateRow("al-retry-2", "s-1")]);

        // Scoped to this test's unique ApplicationName: gives the unpooled claim session a
        // session-owned application lock in master before ClaimPendingAsync calls sp_getapplock,
        // allowing a real SQL Server deadlock (-3) on sp_getapplock with NO ambient transaction.
        await ExecuteAsync(options, $@"
            CREATE TRIGGER [{triggerName}] ON ALL SERVER FOR LOGON AS
            BEGIN
                IF APP_NAME() = N'{appName}'
                BEGIN
                    BEGIN TRY
                        DECLARE @r INT;
                        EXEC @r = master.sys.sp_getapplock
                            @Resource = N'{gateResource}',
                            @LockMode = 'Exclusive',
                            @LockOwner = 'Session',
                            @LockTimeout = 0;
                    END TRY
                    BEGIN CATCH
                    END CATCH
                END
            END;");

        try
        {
            IReadOnlyList<OutboxMessage> claimed;
            await using (var helper = new SqlConnection(options.ConnectionString))
            {
                await helper.OpenAsync();
                await SetSessionDeadlockPriorityAsync(helper, "HIGH");
                var helperSpid = await GetSpidAsync(helper);
                await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();
                await AcquireAppLockAsync(helper, tx, claimLockResource);

                // No TransactionScope: ClaimPendingAsync must hit sp_getapplock -3 -> throw 51001,
                // classify 51001 as a claim deadlock, log the real cause, retry, and succeed.
                var claimTask = Task.Run(() => outbox.ClaimPendingAsync(10, "replica-applock-retry", TimeSpan.FromMinutes(1)));
                var waitingPriority = await WaitForSessionBlockedByHelperAsync(options.ConnectionString, helperSpid, claimTask);
                Assert.AreEqual(-5, waitingPriority, "ClaimPendingAsync waiting on sp_getapplock must run at DEADLOCK_PRIORITY LOW (-5).");

                // Complete the lock cycle against the claim session's session-owned gate lock.
                // Helper (HIGH) wins; ClaimPendingAsync (LOW) receives sp_getapplock -3.
                await using (var requestGate = new SqlCommand(@"
                    DECLARE @r INT;
                    EXEC @r = master.sys.sp_getapplock
                        @Resource = @GateResource,
                        @LockMode = 'Exclusive',
                        @LockOwner = 'Transaction',
                        @LockTimeout = 30000;
                    SELECT @r;", helper, tx))
                {
                    requestGate.Parameters.Add("@GateResource", SqlDbType.NVarChar, 255).Value = gateResource;
                    var gateResult = (int)(await requestGate.ExecuteScalarAsync())!;
                    Assert.IsTrue(gateResult >= 0, $"High-priority helper should win the applock deadlock, got {gateResult}.");
                }

                await tx.RollbackAsync();
                claimed = await claimTask;
            }

            CollectionAssert.AreEqual(new[] { "al-retry-1", "al-retry-2" }, claimed.Select(m => m.Id).ToArray());
            Assert.IsTrue(
                logger.Entries.Any(entry => entry.Level == LogLevel.Debug
                    && entry.Message.Contains("claim application lock -3 (51001)", StringComparison.Ordinal)
                    && entry.Message.Contains(nameof(SqlServerOutbox.ClaimPendingAsync), StringComparison.Ordinal)),
                "ClaimPendingAsync retry log must report claim application lock -3 (51001) as the cause.");
            Assert.AreEqual(0, (await outbox.ClaimPendingAsync(10, "replica-other", TimeSpan.FromMinutes(1))).Count);
        }
        finally
        {
            await ExecuteAsync(options, $"IF EXISTS (SELECT 1 FROM sys.server_triggers WHERE name = N'{triggerName}') DROP TRIGGER [{triggerName}] ON ALL SERVER;");
        }
    }

    [TestMethod]
    public async Task Non_claim_operations_do_not_retry_custom_error_51001()
    {
        var options = CreateOptions();
        var logger = new RecordingLogger<SqlServerOutbox>();
        var outbox = new SqlServerOutbox(options, logger);
        await outbox.EnsureTableExistsAsync();
        await outbox.StoreAsync(CreateRow("custom-51001", "s-1"));
        _ = await outbox.ClaimPendingAsync(10, "replica-1", TimeSpan.FromMinutes(1));

        await ExecuteAsync(options, $@"
            CREATE SEQUENCE [{options.Schema}].[WriterTriggerCount] AS BIGINT START WITH 1 INCREMENT BY 1;");
        await ExecuteAsync(options, $@"
            CREATE TRIGGER [{options.Schema}].[TR_Custom51001] ON {FullTableName(options)} AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @c BIGINT = NEXT VALUE FOR [{options.Schema}].[WriterTriggerCount];
                THROW 51001, 'Custom application error 51001.', 1;
            END;");

        var ex = await Assert.ThrowsExactlyAsync<SqlException>(() =>
            outbox.RecordDispatchFailureAsync("custom-51001", "replica-1", "boom", TimeSpan.Zero, park: true));

        Assert.AreEqual(SqlServerOutbox.AppLockDeadlockErrorNumber, ex.Number);
        Assert.AreEqual(1L, await ReadTriggerCounterAsync(options), "Another program's 51001 must propagate after one attempt with zero retries.");
        Assert.IsFalse(
            logger.Entries.Any(entry => entry.Level == LogLevel.Debug && entry.Message.Contains("retrying", StringComparison.OrdinalIgnoreCase)),
            "Non-claim operations must not log or attempt a deadlock retry on 51001.");
    }

    [TestMethod]
    public async Task IsDeadlock_detects_1205_and_claim_only_applock_deadlock_and_describes_cause()
    {
        Assert.IsTrue(SqlServerOutbox.IsDeadlock(CreateSqlException(1205)));
        Assert.IsTrue(SqlServerOutbox.IsDeadlock(CreateSqlException(50000, 1205)));
        Assert.IsTrue(SqlServerOutbox.IsDeadlock(new InvalidOperationException("outer", CreateSqlException(50000, 1205))));

        // 51001 counts as a deadlock ONLY when includeAppLockDeadlock is true (ClaimPendingAsync).
        Assert.IsFalse(SqlServerOutbox.IsDeadlock(CreateSqlException(SqlServerOutbox.AppLockDeadlockErrorNumber)));
        Assert.IsFalse(SqlServerOutbox.IsDeadlock(new InvalidOperationException("outer", CreateSqlException(SqlServerOutbox.AppLockDeadlockErrorNumber))));
        Assert.IsTrue(SqlServerOutbox.IsDeadlock(CreateSqlException(SqlServerOutbox.AppLockDeadlockErrorNumber), includeAppLockDeadlock: true));
        Assert.IsTrue(SqlServerOutbox.IsDeadlock(CreateSqlException(50000, SqlServerOutbox.AppLockDeadlockErrorNumber), includeAppLockDeadlock: true));
        Assert.IsTrue(SqlServerOutbox.IsDeadlock(new InvalidOperationException("outer", CreateSqlException(SqlServerOutbox.AppLockDeadlockErrorNumber)), includeAppLockDeadlock: true));

        Assert.IsFalse(SqlServerOutbox.IsDeadlock(CreateSqlException(2627)));
        Assert.IsFalse(SqlServerOutbox.IsDeadlock(new TimeoutException("not sql")));

        Assert.AreEqual("SQL error 1205", SqlServerOutbox.DescribeDeadlockCause(CreateSqlException(50000, 1205), includeAppLockDeadlock: true));
        Assert.AreEqual("claim application lock -3 (51001)", SqlServerOutbox.DescribeDeadlockCause(CreateSqlException(SqlServerOutbox.AppLockDeadlockErrorNumber), includeAppLockDeadlock: true));

        // Verify the claim classifier retries secondary SqlError 1205 and 51001 with accurate causes.
        var attempts = 0;
        var causes = new List<string>();
        var result = await SqlServerOutbox.ExecuteWithDeadlockRetryAsync(
            _ =>
            {
                attempts++;
                if (attempts == 1)
                    throw CreateSqlException(50000, 1205);
                if (attempts == 2)
                    throw CreateSqlException(SqlServerOutbox.AppLockDeadlockErrorNumber);
                return Task.FromResult(42);
            },
            ex => SqlServerOutbox.IsDeadlock(ex, includeAppLockDeadlock: true),
            onRetry: (ex, _, _) => causes.Add(SqlServerOutbox.DescribeDeadlockCause(ex, includeAppLockDeadlock: true)),
            delayAsync: (_, _) => Task.CompletedTask,
            CancellationToken.None);

        Assert.AreEqual(42, result);
        Assert.AreEqual(3, attempts);
        CollectionAssert.AreEqual(new[] { "SQL error 1205", "claim application lock -3 (51001)" }, causes);

        // Verify the default (non-claim) classifier does NOT retry 51001.
        var nonClaimAttempts = 0;
        var customEx = await Assert.ThrowsExactlyAsync<SqlException>(() =>
            SqlServerOutbox.ExecuteWithDeadlockRetryAsync<int>(
                _ =>
                {
                    nonClaimAttempts++;
                    throw CreateSqlException(SqlServerOutbox.AppLockDeadlockErrorNumber);
                },
                ex => SqlServerOutbox.IsDeadlock(ex),
                onRetry: null,
                delayAsync: (_, _) => Task.CompletedTask,
                CancellationToken.None));
        Assert.AreEqual(SqlServerOutbox.AppLockDeadlockErrorNumber, customEx.Number);
        Assert.AreEqual(1, nonClaimAttempts);

        // Verify Transaction.Current disables retries in ExecuteWithDeadlockRetryAsync.
        var ambientAttempts = 0;
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var ex = await Assert.ThrowsExactlyAsync<SqlException>(() =>
                SqlServerOutbox.ExecuteWithDeadlockRetryAsync<int>(
                    _ =>
                    {
                        ambientAttempts++;
                        throw CreateSqlException(1205);
                    },
                    ex => SqlServerOutbox.IsDeadlock(ex),
                    onRetry: null,
                    delayAsync: (_, _) => Task.CompletedTask,
                    CancellationToken.None));
            Assert.AreEqual(1205, ex.Number);
        }

        Assert.AreEqual(1, ambientAttempts);
    }

    [TestMethod]
    public async Task Deadlock_retry_helper_retries_three_times_then_propagates_the_fourth_deadlock()
    {
        var attempts = 0;
        var retriesLogged = new List<(int Attempt, int DelayMs)>();
        var delaysRequested = new List<int>();

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            SqlServerOutbox.ExecuteWithDeadlockRetryAsync<int>(
                _ =>
                {
                    attempts++;
                    throw new InvalidOperationException($"deadlock-{attempts}");
                },
                static e => e is InvalidOperationException,
                (_, attempt, delayMs) => retriesLogged.Add((attempt, delayMs)),
                (delayMs, _) =>
                {
                    delaysRequested.Add(delayMs);
                    return Task.CompletedTask;
                },
                CancellationToken.None));

        Assert.AreEqual(SqlServerOutbox.MaxDeadlockRetries + 1, attempts, "Should attempt once plus MaxDeadlockRetries retries.");
        Assert.AreEqual(SqlServerOutbox.MaxDeadlockRetries, retriesLogged.Count);
        Assert.AreEqual(SqlServerOutbox.MaxDeadlockRetries, delaysRequested.Count);
        Assert.AreEqual("deadlock-4", ex.Message, "The final deadlock exception must propagate.");
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, retriesLogged.Select(r => r.Attempt).ToArray());
        Assert.IsTrue(delaysRequested.All(d => d > 0), "Each retry delay must be positive.");
    }

    [TestMethod]
    public async Task Deadlock_retry_helper_does_not_retry_non_deadlock_exceptions()
    {
        var attempts = 0;

        await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
            SqlServerOutbox.ExecuteWithDeadlockRetryAsync<int>(
                _ =>
                {
                    attempts++;
                    throw new TimeoutException("not a deadlock");
                },
                static e => e is InvalidOperationException,
                onRetry: null,
                delayAsync: (_, _) => Task.CompletedTask,
                CancellationToken.None));

        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public async Task Deadlock_retry_helper_respects_cancellation_during_backoff()
    {
        // Case 1: cancelled right before real production Task.Delay starts.
        using (var cts = new CancellationTokenSource())
        {
            var attempts = 0;

            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() =>
                SqlServerOutbox.ExecuteWithDeadlockRetryAsync<int>(
                    _ =>
                    {
                        attempts++;
                        throw new InvalidOperationException("deadlock");
                    },
                    static e => e is InvalidOperationException,
                    onRetry: (_, _, _) => cts.Cancel(),
                    delayAsync: null,
                    cts.Token));

            Assert.AreEqual(1, attempts, "A cancelled token must stop waiting before the next retry attempt.");
        }

        // Case 2: cancelled while the REAL production Task.Delay (delayAsync: null) is actively
        // waiting, not a substituted delay delegate.
        using (var cts = new CancellationTokenSource())
        {
            var attempts = 0;
            var scheduledDuringWait = false;
            var cancelledBeforeDelayStarted = true;

            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() =>
                SqlServerOutbox.ExecuteWithDeadlockRetryAsync<int>(
                    _ =>
                    {
                        attempts++;
                        throw new InvalidOperationException("deadlock");
                    },
                    static e => e is InvalidOperationException,
                    onRetry: (_, attempt, delayMs) =>
                    {
                        if (attempt == 3)
                        {
                            // Attempt 3's production delay is 45..192 ms; cancel after 5 ms so
                            // Task.Delay starts with an uncancelled token and is interrupted while
                            // actively sleeping.
                            Assert.IsTrue(delayMs >= 45, $"Expected attempt 3 delay >= 45 ms, got {delayMs} ms.");
                            cts.CancelAfter(5);
                            cancelledBeforeDelayStarted = cts.IsCancellationRequested;
                            scheduledDuringWait = true;
                        }
                    },
                    delayAsync: null,
                    cts.Token));

            Assert.IsTrue(scheduledDuringWait, "Test must have reached attempt 3's production delay.");
            Assert.IsFalse(cancelledBeforeDelayStarted, "Token must still be uncancelled when production Task.Delay starts waiting.");
            Assert.AreEqual(3, attempts, "Cancelling during the production backoff wait must not start attempt 4.");
        }
    }

    private static async Task AssertClaimSurvivesDeadlockAsync(SqlServerOutboxOptions options)
    {
        var logger = new RecordingLogger<SqlServerOutbox>();
        var outbox = new SqlServerOutbox(options, logger);
        await outbox.EnsureTableExistsAsync();
        await outbox.StoreBatchAsync([CreateRow("c-1", "s-1"), CreateRow("c-2", "s-1")]);

        var claimLockResource = $"NimBus.Outbox.Claim/{options.Schema}.{options.TableName}";
        IReadOnlyList<OutboxMessage> claimed;
        await using (var helper = new SqlConnection(options.ConnectionString))
        {
            await helper.OpenAsync();
            var helperSpid = await GetSpidAsync(helper);
            await using var tx = (SqlTransaction)await helper.BeginTransactionAsync();

            await using (var holdTable = new SqlCommand(
                $"SET DEADLOCK_PRIORITY HIGH; SELECT TOP 0 1 FROM {FullTableName(options)} WITH (TABLOCKX, HOLDLOCK);",
                helper,
                tx))
            {
                await holdTable.ExecuteNonQueryAsync();
            }

            var claimTask = Task.Run(() => outbox.ClaimPendingAsync(10, "replica-1", TimeSpan.FromMinutes(1)));
            await WaitForSessionBlockedByHelperHoldingAppLockAsync(options.ConnectionString, helperSpid);

            // Helper now asks for the app lock ClaimPendingAsync already holds: guaranteed deadlock.
            await using (var takeAppLock = new SqlCommand(@"
                DECLARE @r INT;
                EXEC @r = sp_getapplock
                    @Resource = @Resource,
                    @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction',
                    @LockTimeout = 30000;
                SELECT @r;", helper, tx))
            {
                takeAppLock.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = claimLockResource;
                var lockResult = (int)(await takeAppLock.ExecuteScalarAsync())!;
                Assert.IsTrue(lockResult >= 0, $"High-priority helper should win the deadlock, got {lockResult}.");
            }

            await tx.RollbackAsync();
            claimed = await claimTask;
        }

        CollectionAssert.AreEqual(new[] { "c-1", "c-2" }, claimed.Select(m => m.Id).ToArray());
        // Verify the rows are actually leased to replica-1 (a second claimant gets nothing).
        Assert.AreEqual(0, (await outbox.ClaimPendingAsync(10, "replica-2", TimeSpan.FromMinutes(1))).Count);
        Assert.IsTrue(
            logger.Entries.Any(entry => entry.Level == LogLevel.Debug
                && entry.Message.Contains("SQL error 1205", StringComparison.Ordinal)
                && entry.Message.Contains(nameof(SqlServerOutbox.ClaimPendingAsync), StringComparison.Ordinal)),
            "A retried deadlock must be logged at Debug level with SQL error 1205 as the cause.");
    }

    private static bool IsSqlClientUserCancellation(SqlException ex) =>
        ex.Number == 0
        && ex.Errors.Count > 0
        && ex.Errors.Cast<SqlError>().All(e => e.Number == 0);

    private static async Task InstallWriterDeadlockTriggerAsync(SqlServerOutboxOptions options, string targetIdCondition)
    {
        // A one-row table (instead of sp_getapplock) is used as the second lock resource so SQL
        // Server raises real SqlException 1205 when choosing the writer as the deadlock victim
        // (sp_getapplock returns -3 instead of raising 1205).
        await ExecuteAsync(options, $@"
            CREATE SEQUENCE [{options.Schema}].[WriterTriggerCount] AS BIGINT START WITH 1 INCREMENT BY 1;
            CREATE TABLE [{options.Schema}].[DeadlockGate] ([Id] INT NOT NULL PRIMARY KEY, [Touch] INT NOT NULL);
            INSERT INTO [{options.Schema}].[DeadlockGate] ([Id], [Touch]) VALUES (1, 0);");
        await ExecuteAsync(options, $@"
            CREATE TRIGGER [{options.Schema}].[TR_ForceDeadlock] ON {FullTableName(options)} AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @c BIGINT = NEXT VALUE FOR [{options.Schema}].[WriterTriggerCount];
                IF EXISTS (SELECT 1 FROM inserted WHERE {targetIdCondition})
                BEGIN
                    DECLARE @touch INT;
                    SELECT @touch = [Touch] FROM [{options.Schema}].[DeadlockGate] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = 1;
                END;
            END;");
    }

    private static async Task<long> ReadTriggerCounterAsync(SqlServerOutboxOptions options)
    {
        await using var connection = new SqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            $"SELECT CAST(current_value AS BIGINT) FROM sys.sequences WHERE object_id = OBJECT_ID(N'[{options.Schema}].[WriterTriggerCount]')",
            connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    // Parameterless batch so SqlClient sends a plain language event (not sp_executesql, which
    // reverts SET DEADLOCK_PRIORITY as soon as it returns).
    private static async Task SetSessionDeadlockPriorityAsync(SqlConnection connection, string priority)
    {
        await using var command = new SqlCommand($"SET DEADLOCK_PRIORITY {priority};", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task LockDeadlockGateAsync(SqlServerOutboxOptions options, SqlConnection helper, SqlTransaction tx)
    {
        await using var command = new SqlCommand(
            $"UPDATE [{options.Schema}].[DeadlockGate] SET [Touch] = [Touch] + 1 WHERE [Id] = 1;",
            helper,
            tx);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AcquireAppLockAsync(SqlConnection helper, SqlTransaction tx, string resource)
    {
        await using var command = new SqlCommand(@"
            DECLARE @r INT;
            EXEC @r = sp_getapplock
                @Resource = @Resource,
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 30000;
            IF @r < 0 THROW 51002, 'Helper could not acquire test app lock.', 1;", helper, tx);
        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = resource;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<byte[]> ReadRowVersionAsync(SqlServerOutboxOptions options, string id)
    {
        await using var connection = new SqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"SELECT [TestVersion] FROM {FullTableName(options)} WHERE [Id] = @Id;", connection);
        command.Parameters.Add("@Id", SqlDbType.NVarChar, 128).Value = id;
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private static async Task<DateTime> ReadDispatchedAtUtcAsync(SqlServerOutboxOptions options, string id)
    {
        await using var connection = new SqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"SELECT [DispatchedAtUtc] FROM {FullTableName(options)} WHERE [Id] = @Id;", connection);
        command.Parameters.Add("@Id", SqlDbType.NVarChar, 128).Value = id;
        return (DateTime)(await command.ExecuteScalarAsync())!;
    }

    private static async Task TriggerTableDeadlockAndRollbackAsync(SqlServerOutboxOptions options, SqlConnection helper, SqlTransaction tx)
    {
        await using (var requestTable = new SqlCommand(
            $"SELECT TOP 0 1 FROM {FullTableName(options)} WITH (TABLOCKX, HOLDLOCK);",
            helper,
            tx))
        {
            await requestTable.ExecuteNonQueryAsync();
        }

        await tx.RollbackAsync();
    }

    private static async Task<int> WaitForSessionBlockedByHelperHoldingAppLockAsync(string connectionString, short helperSpid)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var monitor = new SqlConnection(connectionString);
        await monitor.OpenAsync(timeout.Token);

        while (true)
        {
            await using var cmd = new SqlCommand(@"
                SELECT TOP 1 s.deadlock_priority
                FROM sys.dm_exec_requests r
                JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
                WHERE r.blocking_session_id = @HelperSpid
                  AND EXISTS (
                      SELECT 1
                      FROM sys.dm_tran_locks l
                      WHERE l.request_session_id = r.session_id
                        AND l.resource_type = N'APPLICATION'
                        AND l.request_status = N'GRANT');", monitor);
            cmd.Parameters.Add("@HelperSpid", SqlDbType.SmallInt).Value = helperSpid;
            var result = await cmd.ExecuteScalarAsync(timeout.Token);
            if (result is int priority)
                return priority;

            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task<int> WaitForSessionBlockedByHelperAsync(string connectionString, short helperSpid, Task trackedTask)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var monitor = new SqlConnection(connectionString);
        await monitor.OpenAsync(timeout.Token);

        while (true)
        {
            if (trackedTask.IsFaulted)
                await trackedTask;

            await using var cmd = new SqlCommand(@"
                SELECT TOP 1 s.deadlock_priority
                FROM sys.dm_exec_requests r
                JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
                WHERE r.blocking_session_id = @HelperSpid;", monitor);
            cmd.Parameters.Add("@HelperSpid", SqlDbType.SmallInt).Value = helperSpid;
            var result = await cmd.ExecuteScalarAsync(timeout.Token);
            if (result is int priority)
                return priority;

            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task<short> GetSpidAsync(SqlConnection connection)
    {
        await using var cmd = new SqlCommand("SELECT @@SPID;", connection);
        return (short)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<int> GetDeadlockPriorityAsync(SqlConnection connection)
    {
        await using var cmd = new SqlCommand("SELECT deadlock_priority FROM sys.dm_exec_sessions WHERE session_id = @@SPID;", connection);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<bool> IsReadCommittedSnapshotOnAsync(string connectionString, string databaseName)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = @Name;",
            connection);
        command.Parameters.Add("@Name", SqlDbType.NVarChar, 128).Value = databaseName;
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteOnServerAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(SqlServerOutboxOptions options, string sql)
    {
        await using var connection = new SqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static string GetConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable("NIMBUS_SQL_TEST_CONNECTION");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Assert.Inconclusive("NIMBUS_SQL_TEST_CONNECTION not set; skipping SQL Server outbox deadlock tests.");
        }

        return connectionString;
    }

    private static SqlServerOutboxOptions CreateOptions() => new()
    {
        ConnectionString = GetConnectionString(),
        Schema = $"nimbus_obx_dl_{Guid.NewGuid():N}"[..24],
    };

    private static string FullTableName(SqlServerOutboxOptions options) => $"[{options.Schema}].[{options.TableName}]";

    private static OutboxMessage CreateRow(string id, string? sessionId = null) => new()
    {
        Id = id,
        MessageId = id,
        To = "ErpEndpoint",
        EventTypeId = "CustomerUpdated",
        SessionId = sessionId ?? id,
        Payload = "{}",
        CreatedAtUtc = DateTime.UtcNow,
    };

    private static SqlException CreateSqlException(params int[] numbers)
    {
        var errors = (SqlErrorCollection)Activator.CreateInstance(
            typeof(SqlErrorCollection), nonPublic: true)!;
        var add = typeof(SqlErrorCollection).GetMethod("Add", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var number in numbers)
        {
            var error = (SqlError)Activator.CreateInstance(
                typeof(SqlError),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                args: new object?[] { number, (byte)0, (byte)0, "server", $"sql-{number}", "procedure", 0, 0, null },
                culture: null)!;
            add.Invoke(errors, new object[] { error });
        }

        return (SqlException)Activator.CreateInstance(
            typeof(SqlException),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: new object?[] { $"sql-{numbers[0]}", errors, null, Guid.NewGuid() },
            culture: null)!;
    }

    private sealed class RecordingLogger<T>(Action<LogLevel, string>? onLog = null) : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (Entries)
            {
                Entries.Add((logLevel, message));
            }

            onLog?.Invoke(logLevel, message);
        }
    }
}
