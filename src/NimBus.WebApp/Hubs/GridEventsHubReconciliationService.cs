using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NimBus.WebApp.Hubs;

/// <summary>
/// Periodically reconciles active <see cref="GridEventsHub"/> connections against a fresh ACL
/// snapshot on a <see cref="ReconciliationInterval"/> schedule (plus bounded refresh latency) so
/// revocations made on another WebApp instance converge even while connections stay open. Skips
/// store queries completely when no clients are connected to this instance.
/// </summary>
public sealed partial class GridEventsHubReconciliationService : BackgroundService
{
    /// <summary>
    /// Interval between peer-instance ACL reconciliations. Strictly shorter than the 45-second
    /// ACL cache TTL so active connections converge within the documented multi-instance window.
    /// </summary>
    public static readonly TimeSpan ReconciliationInterval = TimeSpan.FromSeconds(30);

    private readonly IGridEventsHubConnectionRegistry _registry;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<GridEventsHubReconciliationService> _logger;
    private readonly TimeSpan _interval;

    /// <summary>Creates the periodic hub-connection reconciliation service.</summary>
    public GridEventsHubReconciliationService(
        IGridEventsHubConnectionRegistry registry,
        TimeProvider timeProvider,
        ILogger<GridEventsHubReconciliationService> logger)
        : this(registry, timeProvider, logger, ReconciliationInterval)
    {
    }

    internal GridEventsHubReconciliationService(
        IGridEventsHubConnectionRegistry registry,
        TimeProvider timeProvider,
        ILogger<GridEventsHubReconciliationService> logger,
        TimeSpan interval)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        _interval = interval;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_interval, _timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            if (!_registry.HasConnectedClients)
                continue;

            try
            {
                await _registry.ReconcileAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogHubReconciliationFailed(_logger, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Periodic GridEventsHub role reconciliation failed; active connections will be checked again on the next interval.")]
    private static partial void LogHubReconciliationFailed(ILogger logger, Exception exception);
}
