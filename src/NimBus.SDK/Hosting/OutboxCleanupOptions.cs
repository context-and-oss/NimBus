using System;

namespace NimBus.SDK.Hosting;

/// <summary>
/// Configures periodic cleanup of dispatched rows by <see cref="OutboxCleanupHostedService"/>.
/// </summary>
public sealed class OutboxCleanupOptions
{
    /// <summary>
    /// Shortest allowed <see cref="CleanupInterval"/> (1 millisecond, matching <see cref="System.Threading.PeriodicTimer"/>).
    /// </summary>
    public static readonly TimeSpan MinCleanupInterval = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// Longest allowed <see cref="CleanupInterval"/> (49 days, within <see cref="System.Threading.PeriodicTimer"/>'s upper bound).
    /// </summary>
    public static readonly TimeSpan MaxCleanupInterval = TimeSpan.FromDays(49);

    /// <summary>
    /// Shortest allowed <see cref="RetentionPeriod"/> (1 hour). Serves as a precaution against
    /// small app-to-database clock skew and active dispatch checkpoints, though it cannot
    /// guarantee protection against larger skew.
    /// </summary>
    public static readonly TimeSpan MinRetentionPeriod = TimeSpan.FromHours(1);

    /// <summary>
    /// Longest allowed <see cref="RetentionPeriod"/> (3,650 days / 10 years), bounded so cutoff
    /// subtraction cannot overflow <see cref="DateTime"/>.
    /// </summary>
    public static readonly TimeSpan MaxRetentionPeriod = TimeSpan.FromDays(3650);

    /// <summary>
    /// Gets or sets how often dispatched outbox rows are purged. Defaults to one hour.
    /// Must be between <see cref="MinCleanupInterval"/> and <see cref="MaxCleanupInterval"/>.
    /// </summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets or sets the minimum age of dispatched outbox rows before they are purged.
    /// Defaults to seven days. Must be between <see cref="MinRetentionPeriod"/> and
    /// <see cref="MaxRetentionPeriod"/>.
    /// </summary>
    public TimeSpan RetentionPeriod { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Throws when a setting is outside its supported range.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="CleanupInterval"/> or <see cref="RetentionPeriod"/> is outside its allowed range.
    /// </exception>
    public void Validate()
    {
        if (CleanupInterval < MinCleanupInterval || CleanupInterval > MaxCleanupInterval)
        {
            throw new ArgumentOutOfRangeException(
                nameof(CleanupInterval),
                CleanupInterval,
                $"Outbox cleanup interval must be between {MinCleanupInterval} and {MaxCleanupInterval}.");
        }

        if (RetentionPeriod < MinRetentionPeriod || RetentionPeriod > MaxRetentionPeriod)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RetentionPeriod),
                RetentionPeriod,
                $"Outbox cleanup retention period must be between {MinRetentionPeriod} and {MaxRetentionPeriod}.");
        }
    }

    internal OutboxCleanupOptions Clone() => new()
    {
        CleanupInterval = CleanupInterval,
        RetentionPeriod = RetentionPeriod,
    };
}
