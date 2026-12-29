using System;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NimBus.Core.Outbox;

namespace NimBus.SDK.Hosting;

/// <summary>
/// Periodically purges dispatched outbox rows older than <see cref="OutboxCleanupOptions.RetentionPeriod"/>
/// through <see cref="IOutboxCleanup.PurgeDispatchedAsync"/>.
/// </summary>
/// <remarks>
/// Opt-in: register with <see cref="Extensions.ServiceCollectionExtensions.AddNimBusOutboxCleanup(Microsoft.Extensions.DependencyInjection.IServiceCollection, Action{OutboxCleanupOptions}?)"/>.
/// Each timer tick invokes <see cref="IOutboxCleanup.PurgeDispatchedAsync"/> outside any ambient
/// <see cref="TransactionScope"/> so cleanup deletes never enlist in a caller transaction.
/// A failed tick is logged as a warning and retried on the next tick.
/// </remarks>
public sealed partial class OutboxCleanupHostedService : BackgroundService
{
    private readonly IOutboxCleanup _cleanup;
    private readonly TimeSpan _cleanupInterval;
    private readonly TimeSpan _retentionPeriod;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OutboxCleanupHostedService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OutboxCleanupHostedService"/> class.
    /// </summary>
    /// <param name="cleanup">The outbox cleanup implementation to invoke on each tick.</param>
    /// <param name="options">The cleanup interval and retention age settings.</param>
    /// <param name="timeProvider">The clock and timer provider, or <c>null</c> to use <see cref="TimeProvider.System"/>.</param>
    /// <param name="logger">The optional structured logger.</param>
    public OutboxCleanupHostedService(
        IOutboxCleanup cleanup,
        OutboxCleanupOptions options,
        TimeProvider? timeProvider = null,
        ILogger<OutboxCleanupHostedService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _cleanup = cleanup;
        _cleanupInterval = options.CleanupInterval;
        _retentionPeriod = options.RetentionPeriod;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<OutboxCleanupHostedService>.Instance;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_cleanupInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await PurgeOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
#pragma warning disable CA1031 // A failed cleanup tick must never stop the host or later ticks.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    LogOutboxCleanupFailed(_logger, exception);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Cooperative host shutdown.
        }
    }

    private async Task PurgeOnceAsync(CancellationToken stoppingToken)
    {
        int purged;
        using (var scope = new TransactionScope(
            TransactionScopeOption.Suppress,
            TransactionScopeAsyncFlowOption.Enabled))
        {
            purged = await _cleanup.PurgeDispatchedAsync(_retentionPeriod, stoppingToken).ConfigureAwait(false);
            scope.Complete();
        }

        if (purged > 0)
            LogOutboxCleanupPurgedMessages(_logger, purged);
        else
            LogOutboxCleanupNoMessagesPurged(_logger, _retentionPeriod);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Outbox cleanup purged {PurgedMessageCount} dispatched messages.")]
    private static partial void LogOutboxCleanupPurgedMessages(ILogger logger, int purgedMessageCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Outbox cleanup found no dispatched messages older than {RetentionPeriod}.")]
    private static partial void LogOutboxCleanupNoMessagesPurged(ILogger logger, TimeSpan retentionPeriod);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox cleanup failed; cleanup will retry on the next tick.")]
    private static partial void LogOutboxCleanupFailed(ILogger logger, Exception exception);
}
