using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Hubs;

/// <summary>
/// Immutable effective read permissions for a connected <see cref="GridEventsHub"/> client.
/// Uses <see cref="StringComparer.OrdinalIgnoreCase"/> without trimming so endpoint matching
/// matches <see cref="EndpointAuthorizationService"/> and <see cref="EndpointVerificationService"/>.
/// </summary>
public sealed class HubConnectionPermissions
{
    /// <summary>No readable permissions (denies hub connection).</summary>
    public static readonly HubConnectionPermissions None = new(canReadSite: false, FrozenSet<string>.Empty);

    /// <summary>Site-wide read permission (reads all endpoints and site-wide service health).</summary>
    public static readonly HubConnectionPermissions SiteReader = new(canReadSite: true, FrozenSet<string>.Empty);

    private readonly FrozenSet<string> _readableEndpoints;

    private HubConnectionPermissions(bool canReadSite, FrozenSet<string> readableEndpoints)
    {
        CanReadSite = canReadSite;
        _readableEndpoints = readableEndpoints;
    }

    /// <summary>Whether the connection holds at least site <see cref="AccessRole.Reader"/>.</summary>
    public bool CanReadSite { get; }

    /// <summary>
    /// Endpoints this connection may read when <see cref="CanReadSite"/> is <see langword="false"/>.
    /// Empty when <see cref="CanReadSite"/> is <see langword="true"/> (site readers read all endpoints).
    /// </summary>
    public IReadOnlySet<string> ReadableEndpoints => _readableEndpoints;

    /// <summary>Whether the connection holds any readable role permitting it to stay connected.</summary>
    public bool HasAnyReadAccess => CanReadSite || _readableEndpoints.Count > 0;

    /// <summary>Whether this connection may receive updates for <paramref name="endpointId"/>.</summary>
    public bool CanReadEndpoint(string endpointId)
    {
        if (string.IsNullOrEmpty(endpointId))
            return false;

        return CanReadSite || _readableEndpoints.Contains(endpointId);
    }

    /// <summary>Builds <see cref="HubConnectionPermissions"/> from resolved <see cref="CurrentUserAccess"/>.</summary>
    public static HubConnectionPermissions FromAccess(CurrentUserAccess access)
    {
        ArgumentNullException.ThrowIfNull(access);

        if (access.SiteRole >= AccessRole.Reader)
            return SiteReader;

        HashSet<string>? endpoints = null;
        foreach (var (endpointId, role) in access.EndpointRoles)
        {
            if (role >= AccessRole.Reader && !string.IsNullOrEmpty(endpointId))
            {
                endpoints ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                endpoints.Add(endpointId);
            }
        }

        return endpoints is { Count: > 0 }
            ? new HubConnectionPermissions(canReadSite: false, endpoints.ToFrozenSet(StringComparer.OrdinalIgnoreCase))
            : None;
    }

    /// <summary>Creates endpoint-scoped read permissions for unit tests.</summary>
    internal static HubConnectionPermissions ForEndpoints(params string[] endpointIds)
    {
        var endpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var endpointId in endpointIds)
        {
            if (!string.IsNullOrEmpty(endpointId))
                endpoints.Add(endpointId);
        }

        return endpoints.Count > 0
            ? new HubConnectionPermissions(canReadSite: false, endpoints.ToFrozenSet(StringComparer.OrdinalIgnoreCase))
            : None;
    }
}

/// <summary>
/// Tracks active, authorized <see cref="GridEventsHub"/> connections on this WebApp instance
/// and selects the exact connection IDs permitted to receive each live update.
/// </summary>
/// <remarks>
/// NimBus uses in-process SignalR without a distributed backplane, so subscriber checks are
/// process-local optimizations while <see cref="GetConnectionIdsForEndpoint"/>,
/// <see cref="GetConnectionIdsForEndpoints"/>, and <see cref="GetSiteReaderConnectionIds"/>
/// form the per-broadcast authorization boundary.
/// </remarks>
public interface IGridEventsHubConnectionTracker
{
    /// <summary>
    /// Gets a value indicating whether at least one authorized client is currently connected to
    /// <see cref="GridEventsHub"/> on this instance.
    /// </summary>
    bool HasConnectedClients { get; }

    /// <summary>
    /// Gets the number of currently connected authorized <see cref="GridEventsHub"/> clients on this instance.
    /// </summary>
    int ConnectedCount { get; }

    /// <summary>
    /// Returns <see langword="true"/> when at least one local connection is permitted to read
    /// <paramref name="endpointId"/> (either via a site read role or an endpoint read role).
    /// </summary>
    bool HasSubscribersForEndpoint(string endpointId);

    /// <summary>
    /// Returns the deduplicated connection IDs currently authorized to read <paramref name="endpointId"/>.
    /// </summary>
    IReadOnlyList<string> GetConnectionIdsForEndpoint(string endpointId);

    /// <summary>
    /// Returns the deduplicated connection IDs currently authorized to read at least one endpoint
    /// in <paramref name="endpointIds"/>.
    /// </summary>
    IReadOnlyList<string> GetConnectionIdsForEndpoints(IEnumerable<string> endpointIds);

    /// <summary>
    /// Returns the connection IDs currently holding a site-wide read role (<see cref="AccessRole.Reader"/>
    /// or higher), permitted to receive site-wide updates such as service health.
    /// </summary>
    IReadOnlyList<string> GetSiteReaderConnectionIds();

    /// <summary>
    /// Removes a SignalR connection when it disconnects. Idempotent.
    /// </summary>
    /// <param name="connectionId">The SignalR connection identifier.</param>
    void Remove(string connectionId);
}

/// <summary>
/// Manages authorized <see cref="GridEventsHub"/> connection registration and active-connection
/// role reconciliation against the ACL store.
/// </summary>
public interface IGridEventsHubConnectionRegistry : IGridEventsHubConnectionTracker
{
    /// <summary>
    /// Resolves current roles for <paramref name="identity"/> against a fresh, fail-closed ACL
    /// snapshot and registers the connection if it holds at least one readable role. Serializes
    /// safely against concurrent revocations so a paused registration cannot insert stale permissions.
    /// </summary>
    /// <param name="connectionId">The SignalR connection identifier.</param>
    /// <param name="identity">Immutable identity facts extracted from <c>Context.User</c>.</param>
    /// <param name="abort">Connection-level abort delegate (<c>Context.Abort</c>).</param>
    /// <param name="connectionAborted">Token cancelled if the connection closes during initialization.</param>
    /// <returns><see langword="true"/> when registered; <see langword="false"/> when unauthorized or aborted.</returns>
    Task<bool> RegisterConnectionAsync(
        string connectionId,
        HubPrincipalIdentity identity,
        Action abort,
        CancellationToken connectionAborted = default);

    /// <summary>
    /// Loads a fresh ACL snapshot from the store, atomically updates permissions for every
    /// active connection, and removes and aborts connections that no longer hold any readable role
    /// or whose captured identity has exceeded <see cref="GridEventsHubConnectionRegistry.DefaultMaxIdentityLifetime"/>.
    /// </summary>
    /// <remarks>
    /// Messages already queued or in flight before reconciliation completes cannot be recalled;
    /// once reconciliation finishes, revoked connections are excluded from all subsequent broadcasts
    /// and their transport is aborted.
    /// </remarks>
    Task ReconcileAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Attempts to reconcile active connections within <paramref name="timeout"/>. If reloading
    /// from the ACL store does not complete in time, conservatively applies
    /// <see cref="AccessControlSnapshot.Empty"/> so unverified store-backed grants are revoked
    /// immediately while independently valid claim and code-defined grants remain intact.
    /// </summary>
    Task ReconcileOrFailClosedAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}

/// <summary>
/// Thread-safe singleton implementation of <see cref="IGridEventsHubConnectionRegistry"/> and
/// <see cref="IGridEventsHubConnectionTracker"/>.
/// </summary>
public sealed partial class GridEventsHubConnectionRegistry : IGridEventsHubConnectionRegistry, IDisposable
{
    /// <summary>
    /// Absolute maximum lifetime for a connection's captured identity claims before the server
    /// requires a fresh negotiate and reauthentication. Bounds claim-based grants even when
    /// sliding cookie expiration extends the HTTP session across long-polling requests.
    /// </summary>
    public static readonly TimeSpan DefaultMaxIdentityLifetime = TimeSpan.FromHours(8);

    private readonly IAccessControlSnapshotProvider _snapshotProvider;
    private readonly IEndpointAccessResolver _accessResolver;
    private readonly ILogger<GridEventsHubConnectionRegistry> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _maxIdentityLifetime;

    private readonly object _stateLock = new();
    private readonly Dictionary<string, ConnectionEntry> _connections = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _reconcileLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private long _epoch;
    private long _appliedEpoch;
    private int _inFlightReconcilers;
    private int _activeOperations = 1; // 1 represents the live owner until Dispose() releases it.
    private int _disposed;

    /// <summary>Creates the connection registry.</summary>
    public GridEventsHubConnectionRegistry(
        IAccessControlSnapshotProvider snapshotProvider,
        IEndpointAccessResolver accessResolver,
        ILogger<GridEventsHubConnectionRegistry> logger,
        TimeProvider? timeProvider = null)
        : this(snapshotProvider, accessResolver, logger, timeProvider ?? TimeProvider.System, DefaultMaxIdentityLifetime)
    {
    }

    internal GridEventsHubConnectionRegistry(
        IAccessControlSnapshotProvider snapshotProvider,
        IEndpointAccessResolver accessResolver,
        ILogger<GridEventsHubConnectionRegistry> logger,
        TimeProvider timeProvider,
        TimeSpan maxIdentityLifetime)
    {
        _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
        _accessResolver = accessResolver ?? throw new ArgumentNullException(nameof(accessResolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxIdentityLifetime, TimeSpan.Zero);
        _maxIdentityLifetime = maxIdentityLifetime;
    }

    /// <inheritdoc />
    public bool HasConnectedClients
    {
        get
        {
            lock (_stateLock)
                return _connections.Count > 0;
        }
    }

    /// <inheritdoc />
    public int ConnectedCount
    {
        get
        {
            lock (_stateLock)
                return _connections.Count;
        }
    }

    /// <inheritdoc />
    public bool HasSubscribersForEndpoint(string endpointId)
    {
        if (string.IsNullOrEmpty(endpointId))
            return false;

        var now = _timeProvider.GetUtcNow();
        lock (_stateLock)
        {
            foreach (var entry in _connections.Values)
            {
                if (!IsExpired(entry, now) && entry.Permissions.CanReadEndpoint(endpointId))
                    return true;
            }

            return false;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetConnectionIdsForEndpoint(string endpointId)
    {
        if (string.IsNullOrEmpty(endpointId))
            return Array.Empty<string>();

        var now = _timeProvider.GetUtcNow();
        lock (_stateLock)
        {
            if (_connections.Count == 0)
                return Array.Empty<string>();

            List<string>? matches = null;
            foreach (var entry in _connections.Values)
            {
                if (!IsExpired(entry, now) && entry.Permissions.CanReadEndpoint(endpointId))
                {
                    matches ??= new List<string>();
                    matches.Add(entry.ConnectionId);
                }
            }

            return matches ?? (IReadOnlyList<string>)Array.Empty<string>();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetConnectionIdsForEndpoints(IEnumerable<string> endpointIds)
    {
        ArgumentNullException.ThrowIfNull(endpointIds);

        List<string>? validIds = null;
        foreach (var endpointId in endpointIds)
        {
            if (!string.IsNullOrEmpty(endpointId))
            {
                validIds ??= new List<string>();
                validIds.Add(endpointId);
            }
        }

        if (validIds is null || validIds.Count == 0)
            return Array.Empty<string>();

        var now = _timeProvider.GetUtcNow();
        lock (_stateLock)
        {
            if (_connections.Count == 0)
                return Array.Empty<string>();

            List<string>? matches = null;
            foreach (var entry in _connections.Values)
            {
                if (IsExpired(entry, now))
                    continue;

                var authorized = entry.Permissions.CanReadSite;
                if (!authorized)
                {
                    for (var i = 0; i < validIds.Count; i++)
                    {
                        if (entry.Permissions.CanReadEndpoint(validIds[i]))
                        {
                            authorized = true;
                            break;
                        }
                    }
                }

                if (authorized)
                {
                    matches ??= new List<string>();
                    matches.Add(entry.ConnectionId);
                }
            }

            return matches ?? (IReadOnlyList<string>)Array.Empty<string>();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetSiteReaderConnectionIds()
    {
        var now = _timeProvider.GetUtcNow();
        lock (_stateLock)
        {
            if (_connections.Count == 0)
                return Array.Empty<string>();

            List<string>? matches = null;
            foreach (var entry in _connections.Values)
            {
                if (!IsExpired(entry, now) && entry.Permissions.CanReadSite)
                {
                    matches ??= new List<string>();
                    matches.Add(entry.ConnectionId);
                }
            }

            return matches ?? (IReadOnlyList<string>)Array.Empty<string>();
        }
    }

    /// <inheritdoc />
    public async Task<bool> RegisterConnectionAsync(
        string connectionId,
        HubPrincipalIdentity identity,
        Action abort,
        CancellationToken connectionAborted = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(abort);

        if (!identity.IsAuthenticated || connectionAborted.IsCancellationRequested)
            return false;

        if (!TryEnterOperation())
            return false;

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(connectionAborted, _disposeCts.Token);
            var effectiveToken = linkedCts.Token;

            while (true)
            {
                if (effectiveToken.IsCancellationRequested)
                    return false;

                // If a reconciliation is currently in flight, wait for it to finish so we evaluate
                // against the freshly reconciled snapshot rather than racing a revocation.
                if (Volatile.Read(ref _inFlightReconcilers) > 0)
                {
                    await _reconcileLock.WaitAsync(effectiveToken).ConfigureAwait(false);
                    _reconcileLock.Release();
                }

                var epochBefore = Volatile.Read(ref _epoch);
                var appliedBefore = Volatile.Read(ref _appliedEpoch);

                // Always admit against a fresh, fail-closed snapshot so an idle instance with a
                // warm 45s cache or prior refresh failure never admits a revoked user.
                var snapshot = await _snapshotProvider.GetFreshSnapshotAsync(effectiveToken).ConfigureAwait(false);

                var access = _accessResolver.Resolve(identity, snapshot);
                var permissions = HubConnectionPermissions.FromAccess(access);
                var connectedAtUtc = _timeProvider.GetUtcNow();

                lock (_stateLock)
                {
                    // If any reconciliation began or completed while we were fetching the snapshot,
                    // our snapshot may predate a revocation — retry with a fresh snapshot.
                    if (Volatile.Read(ref _epoch) != epochBefore
                        || Volatile.Read(ref _appliedEpoch) != appliedBefore
                        || Volatile.Read(ref _inFlightReconcilers) > 0)
                    {
                        continue;
                    }

                    if (effectiveToken.IsCancellationRequested || !permissions.HasAnyReadAccess)
                        return false;

                    _connections[connectionId] = new ConnectionEntry(connectionId, identity, permissions, abort, connectedAtUtc);
                    return true;
                }
            }
        }
        catch (OperationCanceledException) when (connectionAborted.IsCancellationRequested || _disposeCts.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <inheritdoc />
    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        if (!TryEnterOperation())
            return;

        var myEpoch = Interlocked.Increment(ref _epoch);
        Interlocked.Increment(ref _inFlightReconcilers);
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            var effectiveToken = linkedCts.Token;

            await _reconcileLock.WaitAsync(effectiveToken).ConfigureAwait(false);
            try
            {
                while (true)
                {
                    effectiveToken.ThrowIfCancellationRequested();

                    if (Volatile.Read(ref _appliedEpoch) >= myEpoch)
                        return;

                    var targetEpoch = Volatile.Read(ref _epoch);

                    bool hasConnections;
                    lock (_stateLock)
                    {
                        hasConnections = _connections.Count > 0;
                        if (!hasConnections)
                        {
                            // Record that this epoch completed; any concurrent paused registration
                            // still detects the _epoch change and reloads a fresh snapshot.
                            Volatile.Write(ref _appliedEpoch, targetEpoch);
                            return;
                        }
                    }

                    var snapshot = await _snapshotProvider.GetFreshSnapshotAsync(effectiveToken).ConfigureAwait(false);

                    // If a newer revocation arrived while we were loading from the store,
                    // discard this potentially stale snapshot and reload before touching connections.
                    if (Volatile.Read(ref _epoch) != targetEpoch)
                        continue;

                    var now = _timeProvider.GetUtcNow();
                    List<Action>? toAbort;
                    lock (_stateLock)
                    {
                        if (Volatile.Read(ref _epoch) != targetEpoch)
                            continue;

                        toAbort = ApplySnapshotLocked(snapshot, now);
                        Volatile.Write(ref _appliedEpoch, targetEpoch);
                    }

                    // Invoke connection aborts outside _stateLock so synchronous disconnect
                    // callbacks calling Remove(...) can never deadlock.
                    InvokeAborts(toAbort);

                    return;
                }
            }
            finally
            {
                _reconcileLock.Release();
            }
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Shutdown in progress; exit quietly without throwing ObjectDisposedException.
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightReconcilers);
            ExitOperation();
        }
    }

    /// <inheritdoc />
    public async Task ReconcileOrFailClosedAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            await ReconcileAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // A local ACL mutation succeeded, so never leave unverified store-backed grants live
            // on open connections when the follow-up reload stalls. Apply Empty conservatively
            // without waiting on _reconcileLock; claim and code-defined grants stay intact, and
            // advancing _epoch ensures any stalled earlier snapshot is discarded when it completes.
            LogReconciliationTimedOutFailingClosed(_logger, timeout);
            var fallbackEpoch = Interlocked.Increment(ref _epoch);
            var now = _timeProvider.GetUtcNow();
            List<Action>? toAbort;
            lock (_stateLock)
            {
                toAbort = ApplySnapshotLocked(AccessControlSnapshot.Empty, now);
                Volatile.Write(ref _appliedEpoch, fallbackEpoch);
            }

            InvokeAborts(toAbort);
        }
    }

    private List<Action>? ApplySnapshotLocked(AccessControlSnapshot snapshot, DateTimeOffset now)
    {
        List<string>? toRemove = null;
        List<Action>? toAbort = null;
        List<(string ConnectionId, ConnectionEntry Updated)>? toUpdate = null;

        foreach (var (connectionId, entry) in _connections)
        {
            if (IsExpired(entry, now))
            {
                toRemove ??= new List<string>();
                toRemove.Add(connectionId);
                toAbort ??= new List<Action>();
                toAbort.Add(entry.Abort);
                continue;
            }

            HubConnectionPermissions newPermissions;
            try
            {
                var access = _accessResolver.Resolve(entry.Identity, snapshot);
                newPermissions = HubConnectionPermissions.FromAccess(access);
            }
            catch (Exception ex)
            {
                // Isolate resolver failures per connection and fail closed so one
                // broken entry cannot prevent other revocations from applying.
                LogConnectionReconciliationFailed(_logger, ex, connectionId);
                newPermissions = HubConnectionPermissions.None;
            }

            if (!newPermissions.HasAnyReadAccess)
            {
                toRemove ??= new List<string>();
                toRemove.Add(connectionId);
                toAbort ??= new List<Action>();
                toAbort.Add(entry.Abort);
            }
            else
            {
                toUpdate ??= new List<(string, ConnectionEntry)>();
                toUpdate.Add((connectionId, entry with { Permissions = newPermissions }));
            }
        }

        if (toRemove is not null)
        {
            foreach (var connectionId in toRemove)
                _connections.Remove(connectionId);
        }

        if (toUpdate is not null)
        {
            foreach (var (connectionId, updated) in toUpdate)
                _connections[connectionId] = updated;
        }

        return toAbort;
    }

    private void InvokeAborts(List<Action>? toAbort)
    {
        if (toAbort is null)
            return;

        foreach (var abort in toAbort)
        {
            try
            {
                abort();
            }
            catch (Exception ex)
            {
                LogConnectionAbortFailed(_logger, ex);
            }
        }
    }

    /// <inheritdoc />
    public void Remove(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
            return;

        lock (_stateLock)
            _connections.Remove(connectionId);
    }

    /// <summary>Registers a connection directly with explicit permissions for unit tests.</summary>
    internal void RegisterForTesting(
        string connectionId,
        HubConnectionPermissions permissions,
        HubPrincipalIdentity? identity = null,
        Action? abort = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        ArgumentNullException.ThrowIfNull(permissions);

        if (!permissions.HasAnyReadAccess)
            return;

        lock (_stateLock)
        {
            _connections[connectionId] = new ConnectionEntry(
                connectionId,
                identity ?? HubPrincipalIdentity.Anonymous,
                permissions,
                abort ?? (() => { }),
                _timeProvider.GetUtcNow());
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _disposeCts.Cancel();
        ExitOperation();
    }

    private bool IsExpired(ConnectionEntry entry, DateTimeOffset now)
        => now - entry.ConnectedAtUtc >= _maxIdentityLifetime;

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
            _reconcileLock.Dispose();
            _disposeCts.Dispose();
        }
    }

    private sealed record ConnectionEntry(
        string ConnectionId,
        HubPrincipalIdentity Identity,
        HubConnectionPermissions Permissions,
        Action Abort,
        DateTimeOffset ConnectedAtUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to abort a revoked GridEventsHub connection; the connection was already removed from broadcast recipients.")]
    private static partial void LogConnectionAbortFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to evaluate roles for GridEventsHub connection {ConnectionId}; closing the connection conservatively.")]
    private static partial void LogConnectionReconciliationFailed(ILogger logger, Exception exception, string connectionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reconciling open GridEventsHub connections timed out after {Timeout}; dropping unverified store-backed grants until the next refresh succeeds.")]
    private static partial void LogReconciliationTimedOutFailingClosed(ILogger logger, TimeSpan timeout);
}
