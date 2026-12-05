// Linked into NimBus.ServiceBus, NimBus.MessageStore.SqlServer and NimBus.MessageStore.CosmosDb
// as an internal type, so the three health checks share one caching and timeout policy without
// adding public API or InternalsVisibleTo between separately versioned packages.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace NimBus.HealthChecks;

/// <summary>
/// Runs a health probe at most once per cache duration and bounds it with a timeout.
/// </summary>
/// <remarks>
/// <para>The last result, healthy or not, is served until it is older than the cache duration,
/// so frequent <c>/health</c> and <c>/ready</c> hits don't each reach the dependency. A zero
/// duration disables the cache.</para>
/// <para>Concurrent callers wait for one refresh instead of each starting a probe.</para>
/// <para>A probe that runs past the timeout is reported, and cached, as Unhealthy. The wait ends
/// at the timeout even when the probe ignores its cancellation token.</para>
/// <para>Cancellation by the caller is rethrown and leaves the cache unchanged.</para>
/// </remarks>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The SemaphoreSlim never allocates a wait handle (AvailableWaitHandle is unused), and the probe lives as long as its singleton health check.")]
internal sealed class CachedHealthProbe
{
    private readonly TimeSpan _cacheDuration;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private CachedResult? _cached;

    public CachedHealthProbe(TimeSpan cacheDuration, TimeSpan timeout, TimeProvider timeProvider)
    {
        if (cacheDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cacheDuration), cacheDuration, "The cache duration can't be negative.");
        }

        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must be positive.");
        }

        _cacheDuration = cacheDuration;
        _timeout = timeout;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>
    /// Returns the cached result while it is fresh; otherwise runs <paramref name="probe"/> and
    /// caches what it returns.
    /// </summary>
    /// <param name="probe">The probe. It receives a token that is cancelled at the timeout or
    /// when the caller cancels.</param>
    /// <param name="failureDescription">The Unhealthy description used when the probe throws or
    /// times out.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    public async Task<HealthCheckResult> GetAsync(
        Func<CancellationToken, Task<HealthCheckResult>> probe,
        string failureDescription,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(probe);

        if (TryGetFresh(out var fresh))
        {
            return fresh;
        }

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetFresh(out fresh))
            {
                return fresh;
            }

            var result = await RunAsync(probe, failureDescription, cancellationToken).ConfigureAwait(false);
            _cached = new CachedResult(result, _timeProvider.GetTimestamp());
            return result;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<HealthCheckResult> RunAsync(
        Func<CancellationToken, Task<HealthCheckResult>> probe,
        string failureDescription,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = new CancellationTokenSource(_timeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);

        Task<HealthCheckResult>? probeTask = null;
        try
        {
            probeTask = probe(linked.Token);
            // WaitAsync stops waiting at the timeout even when the probe ignores its token.
            return await probeTask.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
        {
            ObserveAbandoned(probeTask);
            return HealthCheckResult.Unhealthy(
                $"{failureDescription} The probe did not respond within {_timeout.TotalSeconds:0.###} s.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy(failureDescription, ex);
        }
    }

    // A probe abandoned at the timeout may still fault later; observe it so the fault isn't
    // reported as an unobserved task exception.
    private static void ObserveAbandoned(Task? probeTask)
    {
        if (probeTask is { IsCompleted: false })
        {
            _ = probeTask.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private bool TryGetFresh(out HealthCheckResult result)
    {
        var cached = _cached;
        if (cached is not null && _timeProvider.GetElapsedTime(cached.Timestamp) < _cacheDuration)
        {
            result = cached.Result;
            return true;
        }

        result = default;
        return false;
    }

    private sealed record CachedResult(HealthCheckResult Result, long Timestamp);
}
