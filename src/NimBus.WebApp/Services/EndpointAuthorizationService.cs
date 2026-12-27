using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using NimBus.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace NimBus.WebApp.Services;

/// <summary>
/// Resolves the current principal's roles once per request from the cached ACL
/// snapshot, unioned with claim-based compat grants. Registered scoped.
/// </summary>
public partial class EndpointAuthorizationService : IEndpointAuthorizationService
{
    /// <summary>
    /// The internal platform-admin marker claim value. Materialized as a
    /// <c>groups</c> claim by <see cref="LocalDevAuthHandler"/> (local dev),
    /// <see cref="EntraAdminClaimsTransformation"/> (Entra object-id config), and
    /// the Identity role mapping — all of which therefore grant site Owner.
    /// </summary>
    public const string AdminMarkerClaimValue = "EIP_Management";

    /// <summary>Role name honored from token claims for PII reveal (Entra app-role parity).</summary>
    public const string PiiReaderRoleName = "PiiReader";

    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IPlatform _platform;
    private readonly ILogger<EndpointAuthorizationService> _logger;
    private readonly IConfiguration _configuration;
    private readonly IAccessControlSnapshotProvider _snapshotProvider;

    // Per-request memo (the service is scoped). Assignment races are benign —
    // both tasks resolve to the same answer for the same principal.
    private Task<CurrentUserAccess>? _resolved;

    public EndpointAuthorizationService(
        IHttpContextAccessor httpContextAccessor,
        IPlatform platform,
        ILogger<EndpointAuthorizationService> logger,
        IConfiguration configuration,
        IAccessControlSnapshotProvider snapshotProvider)
    {
        _httpContextAccessor = httpContextAccessor;
        _platform = platform;
        _logger = logger;
        _configuration = configuration;
        _snapshotProvider = snapshotProvider;
    }

    /// <inheritdoc/>
    public async Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null)
    {
        if (required == AccessRole.None)
            return true;

        return Satisfies(await GetCurrentUserAccessAsync(), required, endpointId);
    }

    /// <inheritdoc/>
    public async Task<bool> HasRoleFreshAsync(AccessRole required, string endpointId)
    {
        if (required == AccessRole.None)
            return true;

        // A fresh read never answers from the cached snapshot and resolves to the empty one when
        // it fails, so store grants fail closed. The per-request memo is neither used nor filled.
        return Satisfies(await ResolveAsync(fresh: true), required, endpointId);
    }

    internal Task<CurrentUserAccess> GetFreshAccessAsync() => ResolveAsync(fresh: true);

    internal bool Satisfies(CurrentUserAccess access, AccessRole required, string? endpointId)
    {
        var effective = access.SiteRole;
        if (endpointId != null
            && access.EndpointRoles.TryGetValue(endpointId, out var endpointRole)
            && endpointRole > effective)
        {
            effective = endpointRole;
        }

        if (effective >= required)
            return true;

        LogAuthorizationDeniedRequired(_logger, required, endpointId ?? "(site)", access.SiteRole);
        return false;
    }

    /// <inheritdoc/>
    public async Task<bool> CanReadPiiAsync() => (await GetCurrentUserAccessAsync()).IsPiiReader;

    /// <inheritdoc/>
    public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => _resolved ??= ResolveAsync();

    private async Task<CurrentUserAccess> ResolveAsync(bool fresh = false)
    {
        var user = _httpContextAccessor.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            LogAuthorizationCheckFailedNoAuthenticatedUser(_logger);
            return new CurrentUserAccess();
        }

        var snapshot = fresh
            ? await _snapshotProvider.GetFreshSnapshotAsync()
            : await _snapshotProvider.GetSnapshotAsync();
        return EndpointAccessResolver.Resolve(user, snapshot, _platform, _configuration, _logger);
    }

    /// <summary>
    /// The identifiers an access-control entry is matched against: the principal's lowercase
    /// sign-in name and email claims and its Entra object id. The display name is not one of them.
    /// </summary>
    public static IReadOnlyList<string> ResolveIdentifiers(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var emails = EndpointAccessResolver.ResolveEmails(user);
        var objectId = EndpointAccessResolver.ResolveObjectId(user);
        return objectId == null ? emails : emails.Append(objectId).ToList();
    }

    /// <inheritdoc/>
    public string? GetCurrentUserName()
    {
        var context = _httpContextAccessor.HttpContext;
        if (context?.User == null)
        {
            return null;
        }

        // Name claims first; an app-only (workload) token is named after its client application.
        return PrincipalNames.Resolve(context.User);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Authorization denied: required {Required} on '{EndpointId}', principal has site {SiteRole}")]
    private static partial void LogAuthorizationDeniedRequired(ILogger logger, AccessRole required, string endpointId, AccessRole siteRole);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Authorization check failed: no authenticated user principal available")]
    private static partial void LogAuthorizationCheckFailedNoAuthenticatedUser(ILogger logger);
}
