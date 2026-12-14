using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NimBus.Core.Diagnostics;

namespace NimBus.WebApp.Services.Approvals;

/// <summary>
/// The background task of approval requests: it carries out an approved request
/// whose own request stopped before the resubmit, expires requests nobody decided, marks a pending
/// request Stale when its message moved on, and deletes requests whose message is gone. Every
/// write is conditional, so several WebApp instances can run it at once.
/// </summary>
public sealed partial class ApprovalRequestWorker : BackgroundService
{
    /// <summary>How often due requests are visited.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>Every this many passes, each pending request's message is looked at.</summary>
    public const int CheckMessagesEveryPasses = 4;

    /// <summary>Every this many passes, requests whose message is gone are deleted.</summary>
    public const int RemoveOrphansEveryPasses = 20;

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ApprovalRequestWorker> _logger;
    private readonly TimeProvider _time;

    /// <summary>Creates the worker.</summary>
    public ApprovalRequestWorker(IServiceScopeFactory scopes, ILogger<ApprovalRequestWorker> logger, TimeProvider? time = null)
    {
        _scopes = scopes;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pass = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await RunOnceAsync(
                    checkMessages: pass % CheckMessagesEveryPasses == 0,
                    removeOrphans: pass % RemoveOrphansEveryPasses == 0).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                LogPassFailed(_logger, ex);
            }

            pass++;
        }
    }

    /// <summary>One pass.</summary>
    /// <param name="checkMessages">Whether to look at each pending request's message.</param>
    /// <param name="removeOrphans">Whether to delete requests whose message is gone, and purge old ones.</param>
    /// <returns>The number of requests changed or deleted.</returns>
    public async Task<int> RunOnceAsync(bool checkMessages = true, bool removeOrphans = false)
    {
        using var _ = NimBusBackgroundJobTelemetry.BeginTick(NimBusBackgroundJobs.Approvals);
        using var scope = _scopes.CreateScope();
        var approvals = scope.ServiceProvider.GetRequiredService<ApprovalRequestService>();
        if (!approvals.HasStore)
            return 0;

        var changed = await approvals.RunDueAsync(checkMessages).ConfigureAwait(false);
        if (removeOrphans)
            changed += await approvals.RemoveOrphansAsync().ConfigureAwait(false);
        return changed;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "An approval request pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
