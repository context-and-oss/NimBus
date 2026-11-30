using System;

namespace NimBus.Outbox.SqlServer;

/// <summary>
/// Configuration options for the SQL Server outbox.
/// </summary>
public class SqlServerOutboxOptions
{
    /// <summary>
    /// The SQL Server connection string.
    /// </summary>
    public string ConnectionString { get; set; } = null!;

    /// <summary>
    /// The schema for the outbox table. Default: "nimbus".
    /// </summary>
    public string Schema { get; set; } = "nimbus";

    /// <summary>
    /// The name of the outbox table. Default: "OutboxMessages".
    /// </summary>
    public string TableName { get; set; } = "OutboxMessages";

    /// <summary>
    /// Whether the outbox creates its table, and upgrades a table created by an earlier version,
    /// before its first read or write. Default: true. The first call waits for the migration
    /// (see <see cref="SchemaUpgradeTimeout"/>); call <see cref="SqlServerOutbox.EnsureTableExistsAsync"/>
    /// at startup to migrate before traffic arrives. Set it to false when the table is provisioned
    /// during deployment; <see cref="SqlServerOutbox.EnsureTableExistsAsync"/> must then have run
    /// against the table before a new version of the outbox reads or writes it.
    /// </summary>
    public bool AutoCreateTable { get; set; } = true;

    /// <summary>
    /// The longest each statement of the table migration may run, so adding an index to a large
    /// outbox table (dispatched rows stay until purged), or on a small database tier, completes
    /// instead of failing at SqlClient's 30-second default. It is also how long a second replica
    /// waits for another replica's migration of the same table, never less than five minutes.
    /// <see cref="TimeSpan.Zero"/> sets no limit on either. Default: 30 minutes.
    /// </summary>
    public TimeSpan SchemaUpgradeTimeout
    {
        get => _schemaUpgradeTimeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            _schemaUpgradeTimeout = value;
        }
    }

    /// <summary>
    /// Maximum number of rows one <c>DELETE</c> statement removes in
    /// <see cref="SqlServerOutbox.PurgeDispatchedAsync"/>; the purge repeats until no more rows
    /// qualify. Smaller batches keep each statement short and its locks and log use small.
    /// <c>TOP</c> caps the rows a statement deletes, not the locks it takes, so a batch below
    /// SQL Server's 5,000-lock escalation threshold makes escalation unlikely but does not rule
    /// it out. Default: 1,000.
    /// </summary>
    public int PurgeBatchSize
    {
        get => _purgeBatchSize;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _purgeBatchSize = value;
        }
    }

    /// <summary>
    /// How long <see cref="SqlServerOutbox.ClaimPendingAsync"/> waits for another dispatcher's
    /// claim to finish before it gives up and claims nothing on this poll. Default: 10 seconds.
    /// </summary>
    public TimeSpan ClaimLockTimeout
    {
        get => _claimLockTimeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            _claimLockTimeout = value;
        }
    }

    private int _purgeBatchSize = 1000;
    private TimeSpan _claimLockTimeout = TimeSpan.FromSeconds(10);
    private TimeSpan _schemaUpgradeTimeout = TimeSpan.FromMinutes(30);

    internal string FullTableName => $"[{Schema}].[{TableName}]";
}
