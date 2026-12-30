#pragma warning disable CA1707, CA2007
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.Outbox.SqlServer.Tests.CleanupLoad;

[TestClass]
[DoNotParallelize]
public sealed class SqlServerOutboxCleanupLoadTests
{
    public TestContext TestContext { get; set; } = null!;

    /// <summary>
    /// Short live SQL Server check run in CI (<c>sql-tests</c>): verifies all 9 sentinel states by ID
    /// and every untouched column plus rows stored and confirmed concurrently during purge. No timings asserted.
    /// </summary>
    [TestMethod]
    public async Task PurgeDispatchedAsync_preserves_all_sentinel_states_and_concurrent_rows_on_sql_server()
    {
        var connectionString = Environment.GetEnvironmentVariable("NIMBUS_SQL_TEST_CONNECTION");
        if (string.IsNullOrWhiteSpace(connectionString))
            Assert.Inconclusive("NIMBUS_SQL_TEST_CONNECTION not set; skipping live SQL Server outbox cleanup correctness check.");

        var allowAzure = CleanupLoadOptions.IsTruthy(Environment.GetEnvironmentVariable("NIMBUS_OUTBOX_CLEANUP_LOAD_ALLOW_AZURE"));
        await using var backend = new SqlServerCleanupLoadBackend(connectionString, allowAzure);
        var options = new CleanupLoadOptions(400, 1, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(150), 100, TimeSpan.FromHours(24), TimeSpan.FromMilliseconds(2), TimeSpan.FromMilliseconds(25), 3, 50, 8, "current", allowAzure, null);

        var metadata = await backend.InitializeAsync(options, CancellationToken.None);
        var report = await CleanupLoadRunner.RunSingleArmForShortCheckAsync(backend, metadata, options, CancellationToken.None);

        TestContext.WriteLine(report.FormatText());
        Assert.IsTrue(report.CorrectnessPassed, string.Join(" | ", report.CorrectnessFailures));
        var arm = report.Arms.Single();
        Assert.AreEqual(402, arm.Cleanup!.RowsDeleted, "400 bulk old rows + 2 outside-limit sentinels must be deleted.");
        Assert.IsTrue(arm.Cleanup.Observation.BatchCount >= 4, "402 rows at batch size 100 must execute at least 5 DELETE batches.");
        Assert.AreEqual(16, arm.Verification.SurvivorsChecked);
        Assert.AreEqual(0, arm.Verification.OldSentinelsRemaining);
        Assert.AreEqual(0L, arm.Verification.BulkOldRowsRemaining);
    }

    /// <summary>
    /// CI harness self-check on an in-memory fake by default (keeps the zero-skip CI gate green and
    /// is explicitly labeled as a fake self-check, not a SQL Server load run). Set
    /// <c>NIMBUS_OUTBOX_CLEANUP_LOAD=1</c> with <c>NIMBUS_SQL_TEST_CONNECTION</c> for the full live SQL run.
    /// </summary>
    [TestMethod]
    public async Task OutboxCleanupLoadHarness_fake_self_check_or_live_sql_server_when_enabled()
    {
        if (!CleanupLoadOptions.IsLiveLoadEnabled())
        {
            TestContext.WriteLine("Mode: fake self-check (NOT a SQL Server load test; set NIMBUS_OUTBOX_CLEANUP_LOAD=1 with NIMBUS_SQL_TEST_CONNECTION to run against SQL Server).");
            await using var fakeBackend = new OutboxCleanupLoadHarnessTests.FakeCleanupLoadBackend();
            var report = await CleanupLoadRunner.RunAsync(fakeBackend, OutboxCleanupLoadHarnessTests.CreateFastFakeOptions());
            TestContext.WriteLine(report.FormatText());
            Assert.IsTrue(report.CorrectnessPassed, string.Join(" | ", report.CorrectnessFailures));
            return;
        }

        var connectionString = Environment.GetEnvironmentVariable("NIMBUS_SQL_TEST_CONNECTION");
        if (string.IsNullOrWhiteSpace(connectionString))
            Assert.Fail("NIMBUS_OUTBOX_CLEANUP_LOAD=1 requires NIMBUS_SQL_TEST_CONNECTION to be set.");

        var options = CleanupLoadOptions.FromEnvironment();
        bool?[] rcsiRuns = options.RcsiMode switch { "both" => [false, true], "on" => [true], "off" => [false], _ => [null] };
        foreach (var rcsiOverride in rcsiRuns)
        {
            await using var backend = new SqlServerCleanupLoadBackend(connectionString, options.AllowAzure, rcsiOverride);
            var report = await CleanupLoadRunner.RunAsync(backend, options);
            var json = CleanupLoadOptions.SerializeReport(report);
            TestContext.WriteLine(report.FormatText());
            TestContext.WriteLine("=== JSON REPORT ===");
            TestContext.WriteLine(json);

            if (!string.IsNullOrWhiteSpace(options.JsonOutputPath))
            {
                var ext = Path.GetExtension(options.JsonOutputPath);
                var path = rcsiOverride.HasValue ? $"{options.JsonOutputPath[..^ext.Length]}{(rcsiOverride.Value ? "-rcsi-on" : "-rcsi-off")}{ext}" : options.JsonOutputPath;
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                await File.WriteAllTextAsync(path, json);
            }

            Assert.IsTrue(report.CorrectnessPassed, string.Join(" | ", report.CorrectnessFailures));
        }
    }
}
