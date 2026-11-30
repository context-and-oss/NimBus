#pragma warning disable CA1707, CA2007
using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Outbox.SqlServer;

namespace NimBus.Outbox.SqlServer.Tests;

/// <summary>
/// DB-free assertions on <see cref="SqlServerOutboxOptions.SchemaUpgradeTimeout"/>: how long each
/// migration statement may run, and how long a second replica waits for the migration lock.
/// </summary>
[TestClass]
public sealed class SqlServerOutboxSchemaUpgradeTimeoutTests
{
    [TestMethod]
    public void SchemaUpgradeTimeout_defaults_to_thirty_minutes()
    {
        var options = new SqlServerOutboxOptions();

        Assert.AreEqual(TimeSpan.FromMinutes(30), options.SchemaUpgradeTimeout);
        Assert.AreEqual(1800, SqlServerOutbox.MigrationCommandTimeoutSeconds(options));
    }

    [TestMethod]
    public void SchemaUpgradeTimeout_rejects_a_negative_duration()
    {
        var options = new SqlServerOutboxOptions();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => options.SchemaUpgradeTimeout = TimeSpan.FromSeconds(-1));
    }

    [TestMethod]
    public void A_zero_SchemaUpgradeTimeout_runs_the_migration_and_waits_for_its_lock_without_a_limit()
    {
        var options = new SqlServerOutboxOptions { SchemaUpgradeTimeout = TimeSpan.Zero };

        // SqlClient reads CommandTimeout = 0 and sp_getapplock reads @LockTimeout = -1 as no limit.
        Assert.AreEqual(0, SqlServerOutbox.MigrationCommandTimeoutSeconds(options));
        Assert.AreEqual(-1, SqlServerOutbox.MigrationLockWaitMilliseconds(options));
    }

    [TestMethod]
    public void A_partial_second_rounds_the_command_timeout_up()
    {
        var options = new SqlServerOutboxOptions { SchemaUpgradeTimeout = TimeSpan.FromMilliseconds(1500) };

        Assert.AreEqual(2, SqlServerOutbox.MigrationCommandTimeoutSeconds(options));
    }

    [TestMethod]
    public void The_lock_wait_matches_the_upgrade_timeout_and_is_never_shorter_than_five_minutes()
    {
        var shortTimeout = new SqlServerOutboxOptions { SchemaUpgradeTimeout = TimeSpan.FromSeconds(30) };
        var longTimeout = new SqlServerOutboxOptions { SchemaUpgradeTimeout = TimeSpan.FromHours(1) };

        Assert.AreEqual((int)TimeSpan.FromMinutes(5).TotalMilliseconds, SqlServerOutbox.MigrationLockWaitMilliseconds(shortTimeout));
        Assert.AreEqual((int)TimeSpan.FromHours(1).TotalMilliseconds, SqlServerOutbox.MigrationLockWaitMilliseconds(longTimeout));
    }

    [TestMethod]
    public void A_lock_wait_too_long_for_sp_getapplock_waits_without_a_limit()
    {
        // @LockTimeout is an INT of milliseconds (at most ~24.8 days); CommandTimeout is seconds.
        var options = new SqlServerOutboxOptions { SchemaUpgradeTimeout = TimeSpan.FromDays(30) };

        Assert.AreEqual(2_592_000, SqlServerOutbox.MigrationCommandTimeoutSeconds(options));
        Assert.AreEqual(-1, SqlServerOutbox.MigrationLockWaitMilliseconds(options));
    }
}
