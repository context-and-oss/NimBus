using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NimBus.Core;
using NimBus.MessageStore.States;

namespace NimBus.WebApp.Services;

/// <summary>
/// Immutable principal identity facts extracted from a <see cref="ClaimsPrincipal"/> so
/// role resolution can run consistently across HTTP authorization handlers, SignalR hub
/// lifecycle callbacks (where ambient <c>HttpContext</c> may be unavailable), and
/// background permission reconciliation without retaining transient request objects.
/// </summary>
public sealed record HubPrincipalIdentity(
    bool IsAuthenticated,
    string? PrimaryEmail,
    string? ObjectId,
    ImmutableArray<string> Identifiers,
    bool HasAdminMarkerClaim,
    bool HasPiiReaderRole,
    string? AgentPrincipal)
{
    /// <summary>Unauthenticated identity sentinel.</summary>
    public static readonly HubPrincipalIdentity Anonymous = new(
        IsAuthenticated: false,
        PrimaryEmail: null,
        ObjectId: null,
        Identifiers: ImmutableArray<string>.Empty,
        HasAdminMarkerClaim: false,
        HasPiiReaderRole: false,
        AgentPrincipal: null);

    /// <summary>Extracts identity facts from <paramref name="user"/> without retaining the principal.</summary>
    /// <param name="user">The authenticated principal, or <see langword="null"/>.</param>
    public static HubPrincipalIdentity FromPrincipal(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return Anonymous;

        if (AgentApiKeys.McpAgentKeyDefaults.Read(user) is { } key)
        {
            return new HubPrincipalIdentity(
                IsAuthenticated: true,
                PrimaryEmail: null,
                ObjectId: null,
                Identifiers: [key.Principal],
                HasAdminMarkerClaim: false,
                HasPiiReaderRole: false,
                AgentPrincipal: key.Principal);
        }

        var emails = EndpointAccessResolver.ResolveEmails(user);
        var objectId = EndpointAccessResolver.ResolveObjectId(user);
        var identifiers = objectId == null
            ? ImmutableArray.CreateRange(emails)
            : [.. emails, objectId];
        var primaryIdentityClaims = user.Identities.FirstOrDefault()?.Claims;
        var hasAdminMarker = primaryIdentityClaims != null
            && primaryIdentityClaims.Any(c =>
                c.Type == "groups"
                && c.Value == EndpointAuthorizationService.AdminMarkerClaimValue);
        var hasPiiReader = user.IsInRole(EndpointAuthorizationService.PiiReaderRoleName);

        return new HubPrincipalIdentity(
            IsAuthenticated: true,
            PrimaryEmail: emails.FirstOrDefault(),
            ObjectId: objectId,
            Identifiers: identifiers,
            HasAdminMarkerClaim: hasAdminMarker,
            HasPiiReaderRole: hasPiiReader,
            AgentPrincipal: null);
    }
}

/// <summary>
/// Resolves effective NimBus roles for a principal or captured <see cref="HubPrincipalIdentity"/>
/// against an <see cref="AccessControlSnapshot"/>.
/// </summary>
public interface IEndpointAccessResolver
{
    /// <summary>Resolves roles for <paramref name="user"/> against <paramref name="snapshot"/>.</summary>
    CurrentUserAccess Resolve(ClaimsPrincipal? user, AccessControlSnapshot snapshot);

    /// <summary>Resolves roles for a previously captured <paramref name="identity"/> against <paramref name="snapshot"/>.</summary>
    CurrentUserAccess Resolve(HubPrincipalIdentity identity, AccessControlSnapshot snapshot);
}

/// <summary>
/// Singleton implementation of <see cref="IEndpointAccessResolver"/>. Shares the exact
/// resolution rules used by <see cref="EndpointAuthorizationService"/> so HTTP authorization,
/// SignalR hub admission, and open-connection reconciliation cannot diverge.
/// </summary>
public sealed partial class EndpointAccessResolver : IEndpointAccessResolver
{
    private const string OidClaimType = "oid";
    private const string OidLongClaimType = "http://schemas.microsoft.com/identity/claims/objectidentifier";

    private readonly IPlatform _platform;
    private readonly IConfiguration _configuration;
    private readonly ILogger<EndpointAccessResolver> _logger;

    /// <summary>Creates the shared access resolver.</summary>
    /// <param name="platform">The compile-time endpoint catalog (for code-defined role assignments).</param>
    /// <param name="configuration">Application configuration (evaluated dynamically on each call).</param>
    /// <param name="logger">Diagnostics logger.</param>
    public EndpointAccessResolver(
        IPlatform platform,
        IConfiguration configuration,
        ILogger<EndpointAccessResolver> logger)
    {
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public CurrentUserAccess Resolve(ClaimsPrincipal? user, AccessControlSnapshot snapshot)
        => Resolve(user, snapshot, _platform, _configuration, _logger);

    /// <inheritdoc />
    public CurrentUserAccess Resolve(HubPrincipalIdentity identity, AccessControlSnapshot snapshot)
        => Resolve(identity, snapshot, _platform, _configuration, _logger);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="access"/> holds at least
    /// <see cref="AccessRole.Reader"/> site-wide or on any endpoint.
    /// <see cref="CurrentUserAccess.IsPiiReader"/> alone does not grant hub admission.
    /// </summary>
    public static bool HasAnyReadableRole(CurrentUserAccess access)
    {
        ArgumentNullException.ThrowIfNull(access);
        return access.SiteRole >= AccessRole.Reader
            || access.EndpointRoles.Values.Any(role => role >= AccessRole.Reader);
    }

    internal static CurrentUserAccess Resolve(
        ClaimsPrincipal? user,
        AccessControlSnapshot snapshot,
        IPlatform platform,
        IConfiguration configuration,
        ILogger? logger = null)
        => Resolve(HubPrincipalIdentity.FromPrincipal(user), snapshot, platform, configuration, logger);

    internal static CurrentUserAccess Resolve(
        HubPrincipalIdentity identity,
        AccessControlSnapshot snapshot,
        IPlatform platform,
        IConfiguration configuration,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!identity.IsAuthenticated)
        {
            if (logger != null)
                LogAuthorizationCheckFailedNoAuthenticatedUser(logger);
            return new CurrentUserAccess();
        }

        // An MCP agent key is matched as its agent only, never as an Owner or
        // PiiReader, and never through the compat admin marker or code-defined role assignments.
        if (identity.AgentPrincipal != null)
            return ResolveAgentKey(identity.AgentPrincipal, snapshot, configuration);

        var identifiers = identity.Identifiers;

        // Compat grants come from claims/config alone so a store outage or an
        // empty store can never lock out configured administrators.
        // BypassEndpointAuthorization is read dynamically from configuration rather than cached.
        var compatSiteRole = ResolveCompatSiteRole(identity, configuration, logger);

        var storeSiteRole = ResolveRole(snapshot.Site, identifiers);
        var siteRole = Max(compatSiteRole, storeSiteRole);

        var endpointRoles = new Dictionary<string, AccessRole>(StringComparer.OrdinalIgnoreCase);
        foreach (var (endpointId, acl) in snapshot.Endpoints)
        {
            if (string.IsNullOrEmpty(endpointId))
                continue;

            var role = ResolveRole(acl, identifiers);
            if (role != AccessRole.None)
                endpointRoles[endpointId] = role;
        }

        // Code-defined endpoint RoleAssignments (oid match) keep their historical
        // management rights as endpoint Owner.
        if (identity.ObjectId != null)
        {
            foreach (var endpoint in platform.Endpoints)
            {
                if (endpoint.RoleAssignments.Any(ra =>
                        ra.PrincipalId.Equals(identity.ObjectId, StringComparison.OrdinalIgnoreCase)))
                {
                    endpointRoles[endpoint.Id] = AccessRole.Owner;
                }
            }
        }

        // PII reveal: store grant or an Entra-issued PiiReader app role. Never
        // implied by Owner/compat (masked by default everywhere,
        // including local dev). The explicit dev opt-in flag is safe to read
        // unconditionally: Startup fail-fasts when it is set outside Development.
        var isPiiReader = MatchesAny(snapshot.Site?.PiiReaders, identifiers)
            || identity.HasPiiReaderRole
            || configuration.GetValue<bool>("Authorization:GrantPiiReaderInDevelopment", false);

        return new CurrentUserAccess
        {
            Email = identity.PrimaryEmail,
            ObjectId = identity.ObjectId,
            SiteRole = siteRole,
            IsPiiReader = isPiiReader,
            EndpointRoles = endpointRoles,
        };
    }

    internal static string? ResolveObjectId(ClaimsPrincipal user)
        => user.FindFirst(OidClaimType)?.Value ?? user.FindFirst(OidLongClaimType)?.Value;

    internal static List<string> ResolveEmails(ClaimsPrincipal user)
    {
        // An ACL entry may have been granted against any of the claims in which the identity
        // system states who signed in. ClaimTypes.Name is one of those: the Identity user name
        // (the account's email) and Entra's unique_name map to it.
        //
        // The display name ("name") is not. It is free text chosen by whoever creates or invites
        // the account, so an account named after an Owner's email would inherit that Owner's
        // grants. Identity sign-ins carry a "name" too (NimBusClaimsTransformation), from the
        // display name the user registered with.
        var candidateTypes = new[]
        {
            ClaimTypes.Email, "email", ClaimTypes.Upn, "upn", "preferred_username", ClaimTypes.Name,
        };

        return candidateTypes
            .SelectMany(type => user.FindAll(type))
            .Select(c => c.Value.Trim())
            .Where(v => v.Contains('@', StringComparison.Ordinal))
            .Select(v => v.ToLowerInvariant())
            .Distinct()
            .ToList();
    }

    private static CurrentUserAccess ResolveAgentKey(
        string agentPrincipal,
        AccessControlSnapshot snapshot,
        IConfiguration configuration)
    {
        IReadOnlyCollection<string> identifiers = [agentPrincipal];

        // BypassEndpointAuthorization is refused outside Development, and the MCP hard limits
        // (no skip, no payloads) hold regardless.
        var siteRole = configuration.GetValue<bool>("BypassEndpointAuthorization", false) ? AccessRole.Owner : AccessRole.None;
        siteRole = Max(siteRole, CapForAgentKey(ResolveRole(snapshot.Site, identifiers)));

        var endpointRoles = new Dictionary<string, AccessRole>(StringComparer.OrdinalIgnoreCase);
        foreach (var (endpointId, acl) in snapshot.Endpoints)
        {
            if (string.IsNullOrEmpty(endpointId))
                continue;

            var role = CapForAgentKey(ResolveRole(acl, identifiers));
            if (role != AccessRole.None)
                endpointRoles[endpointId] = role;
        }

        return new CurrentUserAccess
        {
            SiteRole = siteRole,
            IsPiiReader = false,
            EndpointRoles = endpointRoles,
        };
    }

    // An agent: entry on an Owner list is refused by the API; one that slipped in grants nothing.
    private static AccessRole CapForAgentKey(AccessRole role) => role == AccessRole.Owner ? AccessRole.None : role;

    private static AccessRole ResolveCompatSiteRole(
        HubPrincipalIdentity identity,
        IConfiguration configuration,
        ILogger? logger)
    {
        if (configuration.GetValue<bool>("BypassEndpointAuthorization", false))
        {
            if (logger != null)
                LogEndpointAuthorizationBypassed(logger);
            return AccessRole.Owner;
        }

        return identity.HasAdminMarkerClaim ? AccessRole.Owner : AccessRole.None;
    }

    private static AccessRole ResolveRole(AccessControlList? acl, IReadOnlyCollection<string> identifiers)
    {
        if (acl == null)
            return AccessRole.None;
        if (MatchesAny(acl.Owners, identifiers)) return AccessRole.Owner;
        if (MatchesAny(acl.Contributors, identifiers)) return AccessRole.Contributor;
        if (MatchesAny(acl.Readers, identifiers)) return AccessRole.Reader;
        return AccessRole.None;
    }

    private static bool MatchesAny(IEnumerable<string>? entries, IReadOnlyCollection<string> identifiers)
        => entries != null && entries.Any(entry =>
            identifiers.Contains(entry.Trim(), StringComparer.OrdinalIgnoreCase));

    private static AccessRole Max(AccessRole a, AccessRole b) => a >= b ? a : b;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Authorization check failed: no authenticated user principal available")]
    private static partial void LogAuthorizationCheckFailedNoAuthenticatedUser(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Endpoint authorization bypassed - BypassEndpointAuthorization is enabled")]
    private static partial void LogEndpointAuthorizationBypassed(ILogger logger);
}
