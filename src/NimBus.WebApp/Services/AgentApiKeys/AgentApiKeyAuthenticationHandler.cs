using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace NimBus.WebApp.Services.AgentApiKeys;

/// <summary>
/// Authenticates an agent by the key in <see cref="AgentApiKeyDefaults.HeaderName"/>.
/// The principal names the agent the key was issued for and carries no <c>groups</c> or
/// <c>oid</c> claim, so it can never match the platform-admin marker or an ACL entry. Only
/// the agent API's authorization policy names this scheme.
/// </summary>
public sealed partial class AgentApiKeyAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly IAgentApiKeyProvider _keys;
    private readonly IAgentApiKeyUsageRecorder _usage;
    private readonly TimeProvider _time;
    private readonly IAgentApiAnomalyTracker? _anomalies;

    /// <summary>Creates the handler.</summary>
    public AgentApiKeyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IAgentApiKeyProvider keys,
        IAgentApiKeyUsageRecorder usage,
        TimeProvider time,
        IAgentApiAnomalyTracker? anomalies = null)
        : base(options, logger, encoder)
    {
        _keys = keys;
        _usage = usage;
        _time = time;
        _anomalies = anomalies;
    }

    /// <inheritdoc/>
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var presented = Request.Headers[AgentApiKeyDefaults.HeaderName].ToString();
        if (string.IsNullOrEmpty(presented))
            return AuthenticateResult.NoResult();

        if (!AgentApiKeyFormat.TryParse(presented, out var keyId, out var secret))
            return Refuse("malformed", keyId: null, anomalyReason: AgentApiAnomalyReasons.MalformedKey);

        var (settings, readAt) = await AgentApiKeyProvider.ReadSnapshotAsync(_keys).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        if (settings is null)
            return Refuse("key store unavailable", keyId);
        if (readAt is not { } lastRead || now - lastRead > McpAgentKeyDefaults.StalenessBound)
            return Refuse("key list is stale", keyId);

        // A key issued for MCP is refused like an unknown key: it opens /mcp only.
        var key = settings.Keys.FirstOrDefault(k => string.Equals(k.KeyId, keyId, StringComparison.Ordinal));
        if (key is null)
            return Refuse("unknown key", keyId, anomalyReason: AgentApiAnomalyReasons.UnknownKey, trackKeyId: false);
        if (key.Use != NimBus.MessageStore.States.AgentApiKeyUse.AgentApi || !AgentApiKeyFormat.SecretMatches(secret, key.SecretHash))
            return Refuse("unknown key", key.KeyId, agentId: key.AgentId, anomalyReason: AgentApiAnomalyReasons.UnknownKey);
        if (key.RevokedAtUtc is not null)
            return Refuse("revoked", key.KeyId, agentId: key.AgentId, anomalyReason: AgentApiAnomalyReasons.RevokedKey);
        if (key.ExpiresAtUtc is { } expires && now.UtcDateTime >= expires)
            return Refuse("expired", key.KeyId, agentId: key.AgentId, anomalyReason: AgentApiAnomalyReasons.ExpiredKey);

        var principalName = "agent:" + key.AgentId;
        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, principalName),
                new Claim(ClaimTypes.Name, principalName),
                new Claim(AgentApiKeyDefaults.AgentIdClaim, key.AgentId),
                new Claim(AgentApiKeyDefaults.KeyIdClaim, key.KeyId),
            },
            AgentApiKeyDefaults.SchemeName);

        await _usage.RecordAsync(key.KeyId).ConfigureAwait(false);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), AgentApiKeyDefaults.SchemeName));
    }

    private AuthenticateResult Refuse(
        string reason,
        string? keyId,
        string? agentId = null,
        string? anomalyReason = null,
        bool trackKeyId = true)
    {
        // Never log the presented value: it may be a real key sent to the wrong place.
        LogAgentApiKeyRefused(Logger, reason, keyId ?? "-", Context.Connection.RemoteIpAddress?.ToString() ?? "-");
        if (anomalyReason is not null)
        {
            _anomalies?.Record(
                trackKeyId ? keyId : null,
                agentId,
                claimedAgentId: null,
                anomalyReason,
                StatusCodes.Status401Unauthorized);
        }

        // The failure message stays server-side; the client only sees 401.
        return AuthenticateResult.Fail("Agent API key refused: " + reason + ".");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent API key refused ({Reason}); key id {KeyId}, client {ClientIp}")]
    private static partial void LogAgentApiKeyRefused(ILogger logger, string reason, string keyId, string clientIp);
}
