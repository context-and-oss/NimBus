using System;
using System.Collections.Concurrent;
using System.Threading;

namespace NimBus.WebApp.Services;

/// <summary>
/// Lets one bulk resubmit per endpoint run at a time in this WebApp process. A second request
/// for an endpoint with a run in progress is turned away rather than publishing the same
/// resubmissions twice. Endpoint ids compare ignoring case, as the endpoint lookup does. The
/// guard covers one process only; instances behind a load balancer each have their own.
/// </summary>
public sealed class BulkResubmitGuard
{
    private readonly ConcurrentDictionary<string, byte> _running = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The guard the WebApp's requests share.</summary>
    public static BulkResubmitGuard Shared { get; } = new();

    /// <summary>
    /// Marks a run for <paramref name="endpointId"/> as started.
    /// </summary>
    /// <param name="endpointId">The endpoint the run is for.</param>
    /// <returns>
    /// A lease that ends the run when disposed, or null when a run for the endpoint is already in progress.
    /// </returns>
    public IDisposable? TryEnter(string endpointId)
    {
        ArgumentNullException.ThrowIfNull(endpointId);
        return _running.TryAdd(endpointId, 0) ? new Lease(this, endpointId) : null;
    }

    private sealed class Lease(BulkResubmitGuard guard, string endpointId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                guard._running.TryRemove(endpointId, out _);
        }
    }
}
