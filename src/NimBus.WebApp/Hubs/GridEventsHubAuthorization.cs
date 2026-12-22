using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Hubs;

/// <summary>Named authorization policies applied to <see cref="GridEventsHub"/>.</summary>
public static class GridEventsHubPolicies
{
    /// <summary>
    /// Requires an authenticated principal holding at least <see cref="AccessRole.Reader"/>
    /// site-wide or on at least one endpoint. <c>PiiReader</c> alone does not satisfy this policy.
    /// </summary>
    public const string AnyRole = "GridEventsHub.AnyRole";
}

/// <summary>
/// Authorization requirement verifying that the caller holds at least one readable NimBus role
/// (site-wide or per-endpoint) before connecting to <see cref="GridEventsHub"/>.
/// </summary>
public sealed class GridEventsHubRoleRequirement : IAuthorizationRequirement;

/// <summary>
/// Evaluates <see cref="GridEventsHubRoleRequirement"/> against <see cref="AuthorizationHandlerContext.User"/>
/// using the shared <see cref="IEndpointAccessResolver"/> and <see cref="IAccessControlSnapshotProvider"/>.
/// </summary>
public sealed class GridEventsHubRoleAuthorizationHandler : AuthorizationHandler<GridEventsHubRoleRequirement>
{
    private readonly IAccessControlSnapshotProvider _snapshotProvider;
    private readonly IEndpointAccessResolver _accessResolver;

    /// <summary>Creates the hub authorization handler.</summary>
    public GridEventsHubRoleAuthorizationHandler(
        IAccessControlSnapshotProvider snapshotProvider,
        IEndpointAccessResolver accessResolver)
    {
        _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
        _accessResolver = accessResolver ?? throw new ArgumentNullException(nameof(accessResolver));
    }

    /// <inheritdoc />
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        GridEventsHubRoleRequirement requirement)
    {
        if (context.User?.Identity?.IsAuthenticated != true)
            return;

        // Always evaluate hub admission against a fresh, fail-closed ACL snapshot so an
        // idle instance with a warm cache or prior refresh failure never admits a revoked user.
        var cancellationToken = context.Resource is HttpContext httpContext
            ? httpContext.RequestAborted
            : CancellationToken.None;
        var snapshot = await _snapshotProvider.GetFreshSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var access = _accessResolver.Resolve(context.User, snapshot);
        if (EndpointAccessResolver.HasAnyReadableRole(access))
        {
            context.Succeed(requirement);
        }
    }
}

/// <summary>DI registration helpers for <see cref="GridEventsHub"/> authorization.</summary>
public static class GridEventsHubAuthorizationServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <see cref="GridEventsHubPolicies.AnyRole"/> policy (preserving the host's
    /// default authentication schemes so agent keys and dashboard tokens remain excluded) and
    /// its scoped authorization handler.
    /// </summary>
    public static IServiceCollection AddNimBusGridEventsHubAuthorization(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAuthorizationBuilder()
            .AddPolicy(GridEventsHubPolicies.AnyRole, policy => policy
                .RequireAuthenticatedUser()
                .AddRequirements(new GridEventsHubRoleRequirement()));

        services.AddScoped<IAuthorizationHandler, GridEventsHubRoleAuthorizationHandler>();
        return services;
    }
}
