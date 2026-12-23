using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.WebApp.Services;

/// <summary>
/// Point-in-time view of every access-control list: the site document plus all
/// endpoint-scoped documents, keyed by endpoint id.
/// </summary>
public sealed class AccessControlSnapshot
{
    public static readonly AccessControlSnapshot Empty = new(null, new Dictionary<string, AccessControlList>(StringComparer.OrdinalIgnoreCase));

    public AccessControlSnapshot(AccessControlList? site, IReadOnlyDictionary<string, AccessControlList> endpoints)
    {
        Site = site;
        Endpoints = endpoints;
    }

    public AccessControlList? Site { get; }

    public IReadOnlyDictionary<string, AccessControlList> Endpoints { get; }
}

/// <summary>
/// Caches the full ACL snapshot so per-request role resolution never hits the
/// store on the hot path. Mutating APIs call <see cref="Invalidate"/> so grants
/// and revocations take effect immediately on this instance; other instances
/// converge within the TTL (DIS accepts the same multi-instance staleness).
/// </summary>
public interface IAccessControlSnapshotProvider
{
    Task<AccessControlSnapshot> GetSnapshotAsync();

    /// <summary>
    /// Reloads the ACL snapshot directly from the store, bypassing the cache TTL.
    /// On store failure, returns <see cref="AccessControlSnapshot.Empty"/> (fail-closed) so the
    /// caller never acts on store grants it could not verify.
    /// </summary>
    Task<AccessControlSnapshot> GetFreshSnapshotAsync(CancellationToken cancellationToken = default)
    {
        Invalidate();
        return GetSnapshotAsync();
    }

    /// <summary>Drops the cached snapshot so the next read reloads from the store.</summary>
    void Invalidate();
}

/// <summary>
/// Singleton snapshot cache (the consuming authorization service is scoped, so a
/// shorter lifetime would never hit). Store faults reuse last-known-good only for
/// an ordinary TTL refresh; an explicitly invalidated generation falls back to an
/// empty snapshot so possible revocations fail closed. Claim-based compat grants
/// (EIP_Management) are unaffected, so configured admins are never locked out by
/// an outage.
/// </summary>
public sealed partial class AccessControlSnapshotProvider : IAccessControlSnapshotProvider, IDisposable
{
    // 45s mirrors DIS's access-control cache; 5s failure TTL bounds hammering a
    // faulting store while keeping recovery quick.
    private static readonly TimeSpan SuccessTtl = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan FailureTtl = TimeSpan.FromSeconds(5);

    /// <summary>Default per-store-call timeout for fresh fail-closed ACL loads.</summary>
    public static readonly TimeSpan DefaultFreshReadTimeout = TimeSpan.FromSeconds(10);

    private const string FailureEffect = "unless a retry succeeds, a fresh read gives its caller no stored roles "
        + "and leaves the cached list as it is, and an ordinary read keeps the list read last, or gives no stored roles "
        + "if there is none or access was changed on this instance since";

    private readonly IAccessControlStore _store;
    private readonly ILogger<AccessControlSnapshotProvider> _logger;
    private readonly TimeSpan _freshReadTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private CacheEntry? _current;
    private long _generation;
    private int _activeOperations = 1; // 1 represents the live owner until Dispose() releases it.
    private int _disposed;

    public AccessControlSnapshotProvider(IAccessControlStore store, ILogger<AccessControlSnapshotProvider> logger)
        : this(store, logger, DefaultFreshReadTimeout)
    {
    }

    internal AccessControlSnapshotProvider(
        IAccessControlStore store,
        ILogger<AccessControlSnapshotProvider> logger,
        TimeSpan freshReadTimeout,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _logger = logger;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(freshReadTimeout, TimeSpan.Zero);
        _freshReadTimeout = freshReadTimeout;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<AccessControlSnapshot> GetSnapshotAsync()
    {
        var current = Volatile.Read(ref _current);
        var generation = Volatile.Read(ref _generation);
        if (IsFresh(current, generation))
            return current.Snapshot;

        if (!TryEnterOperation())
            return AccessControlSnapshot.Empty;

        try
        {
            using var deadlineCts = new CancellationTokenSource(_freshReadTimeout, _timeProvider);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(deadlineCts.Token, _disposeCts.Token);
            var effectiveToken = linkedCts.Token;

            // Single-flight: one loader refreshes, concurrent requests reuse its result.
            // Bound lock acquisition and store reads so a stalled store never blocks fresh callers indefinitely.
            try
            {
                await _refreshLock.WaitAsync(effectiveToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadlineCts.IsCancellationRequested && !_disposeCts.IsCancellationRequested)
            {
                LogAccessControlSnapshotRefreshTimedOut(_logger, "ordinary", _freshReadTimeout);
                return KeepLastReadOrEmpty();
            }

            try
            {
                while (true)
                {
                    current = Volatile.Read(ref _current);
                    generation = Volatile.Read(ref _generation);
                    if (IsFresh(current, generation))
                        return current.Snapshot;

                    if (_disposeCts.IsCancellationRequested)
                        return AccessControlSnapshot.Empty;

                    if (deadlineCts.IsCancellationRequested)
                    {
                        LogAccessControlSnapshotRefreshTimedOut(_logger, "ordinary", _freshReadTimeout);
                        return KeepLastReadOrEmpty();
                    }

                    try
                    {
                        var site = await _store.GetSiteAccessControl()
                            .WaitAsync(effectiveToken)
                            .ConfigureAwait(false);
                        var endpointDocs = await _store.GetEndpointAccessControls()
                            .WaitAsync(effectiveToken)
                            .ConfigureAwait(false);
                        var endpoints = new Dictionary<string, AccessControlList>(StringComparer.OrdinalIgnoreCase);
                        foreach (var doc in endpointDocs)
                        {
                            if (!string.IsNullOrEmpty(doc.EndpointId))
                                endpoints[doc.EndpointId] = doc;
                        }

                        var snapshot = new AccessControlSnapshot(site, endpoints);
                        if (generation != Volatile.Read(ref _generation))
                            continue;

                        Volatile.Write(
                            ref _current,
                            new CacheEntry(snapshot, UtcNow + SuccessTtl, generation));
                        if (generation == Volatile.Read(ref _generation))
                            return snapshot;
                    }
                    catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
                    {
                        return AccessControlSnapshot.Empty;
                    }
                    catch (Exception ex)
                    {
                        LogReadFailed("ordinary", ex);
                        if (generation != Volatile.Read(ref _generation) && !deadlineCts.IsCancellationRequested)
                            continue;

                        return KeepLastReadOrEmpty();
                    }
                }
            }
            finally
            {
                _refreshLock.Release();
            }
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            return AccessControlSnapshot.Empty;
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <inheritdoc />
    public async Task<AccessControlSnapshot> GetFreshSnapshotAsync(CancellationToken cancellationToken = default)
    {
        if (!TryEnterOperation())
            return AccessControlSnapshot.Empty;

        try
        {
            // One overall deadline covers lock acquisition, both store reads, and generation
            // retries so a stalled ordinary refresh or slow store cannot hang admission or reconciliation.
            using var deadlineCts = new CancellationTokenSource(_freshReadTimeout, _timeProvider);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                deadlineCts.Token,
                _disposeCts.Token);
            var effectiveToken = linkedCts.Token;

            try
            {
                await _refreshLock.WaitAsync(effectiveToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
            {
                return AccessControlSnapshot.Empty;
            }
            catch (OperationCanceledException) when (deadlineCts.IsCancellationRequested)
            {
                LogAccessControlSnapshotRefreshTimedOut(_logger, "fresh", _freshReadTimeout);
                return AccessControlSnapshot.Empty;
            }

            try
            {
                while (true)
                {
                    if (cancellationToken.IsCancellationRequested)
                        cancellationToken.ThrowIfCancellationRequested();
                    if (_disposeCts.IsCancellationRequested)
                        return AccessControlSnapshot.Empty;
                    if (deadlineCts.IsCancellationRequested)
                    {
                        LogAccessControlSnapshotRefreshTimedOut(_logger, "fresh", _freshReadTimeout);
                        return AccessControlSnapshot.Empty;
                    }

                    var generation = Volatile.Read(ref _generation);

                    try
                    {
                        // Store methods accept no CancellationToken, so bound each read with
                        // WaitAsync(effectiveToken) against the shared overall deadline.
                        var site = await _store.GetSiteAccessControl()
                            .WaitAsync(effectiveToken)
                            .ConfigureAwait(false);
                        var endpointDocs = await _store.GetEndpointAccessControls()
                            .WaitAsync(effectiveToken)
                            .ConfigureAwait(false);
                        var endpoints = new Dictionary<string, AccessControlList>(StringComparer.OrdinalIgnoreCase);
                        foreach (var doc in endpointDocs)
                        {
                            if (!string.IsNullOrEmpty(doc.EndpointId))
                                endpoints[doc.EndpointId] = doc;
                        }

                        var snapshot = new AccessControlSnapshot(site, endpoints);
                        if (generation != Volatile.Read(ref _generation))
                            continue;

                        Volatile.Write(
                            ref _current,
                            new CacheEntry(snapshot, UtcNow + SuccessTtl, generation));
                        if (generation == Volatile.Read(ref _generation))
                            return snapshot;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
                    {
                        return AccessControlSnapshot.Empty;
                    }
                    catch (Exception ex)
                    {
                        LogReadFailed("fresh", ex);
                        if (generation != Volatile.Read(ref _generation) && !deadlineCts.IsCancellationRequested)
                            continue;

                        // This caller fails closed (including on deadline timeout), so a hub connection
                        // never gets store grants that could not be verified. The shared entry and its
                        // lifetime stay as they are: ordinary requests keep the list read last.
                        return AccessControlSnapshot.Empty;
                    }
                }
            }
            finally
            {
                _refreshLock.Release();
            }
        }
        finally
        {
            ExitOperation();
        }
    }

    public void Invalidate() => Interlocked.Increment(ref _generation);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _disposeCts.Cancel();
        ExitOperation();
    }

    private bool TryEnterOperation()
    {
        while (true)
        {
            var current = Volatile.Read(ref _activeOperations);
            if (current == 0)
                return false;
            if (Interlocked.CompareExchange(ref _activeOperations, current + 1, current) == current)
                return Volatile.Read(ref _disposed) == 0 || ReleaseOnDisposed();
        }

        bool ReleaseOnDisposed()
        {
            ExitOperation();
            return false;
        }
    }

    private void ExitOperation()
    {
        if (Interlocked.Decrement(ref _activeOperations) == 0)
        {
            _refreshLock.Dispose();
            _disposeCts.Dispose();
        }
    }

    private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    private bool IsFresh([NotNullWhen(true)] CacheEntry? entry, long generation)
        => entry != null && entry.Generation == generation && UtcNow < entry.ExpiresAtUtc;

    // The answer to an ordinary request whose read failed or timed out: the list read last, kept for
    // FailureTtl. An invalidation may represent a revoke, so a list of an older generation is never used.
    // A request that timed out waiting does not hold the lock, so it must not replace a newer entry.
    private AccessControlSnapshot KeepLastReadOrEmpty()
    {
        var last = Volatile.Read(ref _current);
        var generation = Volatile.Read(ref _generation);
        if (!IsFresh(last, generation))
        {
            var kept = last?.Generation == generation ? last.Snapshot : AccessControlSnapshot.Empty;
            Interlocked.CompareExchange(ref _current, new CacheEntry(kept, UtcNow + FailureTtl, generation), last);
        }

        var current = Volatile.Read(ref _current);
        return current?.Generation == Volatile.Read(ref _generation) ? current.Snapshot : AccessControlSnapshot.Empty;
    }

    private sealed record CacheEntry(AccessControlSnapshot Snapshot, DateTime ExpiresAtUtc, long Generation);

    // The exception itself is not logged: a store's message can name accounts, servers or entries.
    private void LogReadFailed(string readPath, Exception exception)
    {
        var category = exception is OperationCanceledException ? "timeout" : "store error";
        var type = exception.GetType().Name;
        var innermost = exception.GetBaseException().GetType().Name;
        LogAccessControlSnapshotRefreshFailed(_logger, readPath, category, type == innermost ? type : $"{type} from {innermost}", ErrorCode(exception));
    }

    // The store's own number for the failure: the Cosmos DB status code or the SQL Server error number.
    private static int? ErrorCode(Exception? exception) => exception switch
    {
        null => null,
        CosmosException cosmos => (int)cosmos.StatusCode,
        SqlException sql => sql.Number,
        _ => ErrorCode(exception.InnerException),
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Access-control list could not be read ({ReadPath} read, {FailureCategory}, {ExceptionType}, error code {ErrorCode}); " + FailureEffect)]
    private static partial void LogAccessControlSnapshotRefreshFailed(ILogger logger, string readPath, string failureCategory, string exceptionType, int? errorCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Access-control list could not be read ({ReadPath} read, timeout after {Timeout}); " + FailureEffect)]
    private static partial void LogAccessControlSnapshotRefreshTimedOut(ILogger logger, string readPath, TimeSpan timeout);
}
