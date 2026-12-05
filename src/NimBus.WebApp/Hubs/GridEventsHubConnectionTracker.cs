using System;
using System.Collections.Concurrent;

namespace NimBus.WebApp.Hubs;

/// <summary>
/// Tracks active SignalR connections on <see cref="GridEventsHub"/> so background
/// broadcasters can skip storage recounts when no operator browsers are connected.
/// </summary>
public interface IGridEventsHubConnectionTracker
{
    /// <summary>
    /// Gets a value indicating whether at least one client is currently connected to
    /// <see cref="GridEventsHub"/>.
    /// </summary>
    bool HasConnectedClients { get; }

    /// <summary>
    /// Gets the number of currently connected <see cref="GridEventsHub"/> clients.
    /// </summary>
    int ConnectedCount { get; }

    /// <summary>
    /// Records an active SignalR connection.
    /// </summary>
    /// <param name="connectionId">The SignalR connection identifier.</param>
    void Add(string connectionId);

    /// <summary>
    /// Removes a SignalR connection when it disconnects.
    /// </summary>
    /// <param name="connectionId">The SignalR connection identifier.</param>
    void Remove(string connectionId);
}

/// <summary>
/// Thread-safe singleton implementation of <see cref="IGridEventsHubConnectionTracker"/>.
/// Tracks distinct connection identifiers so duplicate connect or disconnect notifications
/// never drive the active count negative.
/// </summary>
public sealed class GridEventsHubConnectionTracker : IGridEventsHubConnectionTracker
{
    private readonly ConcurrentDictionary<string, byte> _connections = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public bool HasConnectedClients => !_connections.IsEmpty;

    /// <inheritdoc />
    public int ConnectedCount => _connections.Count;

    /// <inheritdoc />
    public void Add(string connectionId)
    {
        if (!string.IsNullOrEmpty(connectionId))
            _connections.TryAdd(connectionId, 0);
    }

    /// <inheritdoc />
    public void Remove(string connectionId)
    {
        if (!string.IsNullOrEmpty(connectionId))
            _connections.TryRemove(connectionId, out _);
    }
}
