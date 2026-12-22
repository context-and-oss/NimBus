using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Hubs;

/// <summary>
/// Real-time SignalR hub pushing endpoint status counts, heartbeat updates, and service health
/// updates to authorized operators. Connections require at least one readable NimBus role
/// (site-wide or endpoint-scoped), and every broadcast targets only connections currently
/// authorized for the affected scope.
/// </summary>
[Authorize(Policy = GridEventsHubPolicies.AnyRole)]
public class GridEventsHub : Hub
{
    private readonly IGridEventsHubConnectionRegistry _connectionRegistry;

    /// <summary>
    /// Initializes a new instance of the <see cref="GridEventsHub"/> class.
    /// </summary>
    /// <param name="connectionRegistry">
    /// Mandatory registry tracking active connections and their effective read permissions.
    /// </param>
    public GridEventsHub(IGridEventsHubConnectionRegistry connectionRegistry)
    {
        _connectionRegistry = connectionRegistry ?? throw new ArgumentNullException(nameof(connectionRegistry));
    }

    /// <inheritdoc />
    public override async Task OnConnectedAsync()
    {
        // Resolve identity directly from Context.User (not ambient HttpContext, which may be
        // unavailable or cloned on long polling) and capture Context.Abort directly rather than
        // closing over the transient Hub instance.
        var identity = HubPrincipalIdentity.FromPrincipal(Context.User);
        Action abort = Context.Abort;
        var registered = false;

        try
        {
            registered = await _connectionRegistry.RegisterConnectionAsync(
                Context.ConnectionId,
                identity,
                abort,
                Context.ConnectionAborted).ConfigureAwait(false);

            if (!registered)
            {
                abort();
                return;
            }

            await CompleteConnectionAsync().ConfigureAwait(false);
        }
        catch
        {
            // ASP.NET Core skips OnDisconnectedAsync when OnConnectedAsync throws, so remove any
            // entry registered before the failure to avoid leaking the connection or abort delegate.
            if (registered)
                _connectionRegistry.Remove(Context.ConnectionId);

            throw;
        }
    }

    /// <summary>Completes hub connection initialization after authorization registration succeeds.</summary>
    protected virtual Task CompleteConnectionAsync() => base.OnConnectedAsync();

    /// <inheritdoc />
    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _connectionRegistry.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}
