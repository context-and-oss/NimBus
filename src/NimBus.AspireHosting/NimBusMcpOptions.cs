using Aspire.Hosting.ApplicationModel;

namespace NimBus.AspireHosting;

/// <summary>
/// How the WebApp of a <see cref="NimBusResource"/> serves the operator MCP endpoint at <c>/mcp</c>,
/// configured in <c>WithMcp(o => …)</c>.
/// </summary>
/// <remarks>
/// By default the endpoint runs in local-development mode: under the WebApp's local sign-in bypass,
/// every MCP call runs as the local developer, with no sign-in. <see cref="Entra"/> switches to Entra
/// bearer tokens instead, which needs <c>WithIdentity(…)</c> so the bypass is off.
/// </remarks>
public sealed class NimBusMcpOptions
{
    private readonly List<string> _scopes = [];
    private readonly List<string> _allowedOrigins = [];

    internal IResourceBuilder<ParameterResource>? TenantId { get; private set; }

    internal IResourceBuilder<ParameterResource>? ClientId { get; private set; }

    internal bool AgentKeysAllowed { get; private set; }

    internal bool UsesEntra => TenantId is not null;

    /// <summary>
    /// Accepts Entra access tokens issued for the MCP resource's own app registration, instead of the
    /// local-development mode. Needs <c>WithIdentity(…)</c>.
    /// </summary>
    /// <param name="tenantId">The tenant that issues MCP tokens.</param>
    /// <param name="clientId">The MCP resource's application (client) id.</param>
    /// <returns>These options, for chaining.</returns>
    public NimBusMcpOptions Entra(IResourceBuilder<ParameterResource> tenantId, IResourceBuilder<ParameterResource> clientId)
    {
        ArgumentNullException.ThrowIfNull(tenantId);
        ArgumentNullException.ThrowIfNull(clientId);

        TenantId = tenantId;
        ClientId = clientId;
        return this;
    }

    /// <summary>
    /// The delegated scopes the MCP app registration defines (<c>nimbus.observe</c>, …). Without this,
    /// the WebApp advertises every scope it understands.
    /// </summary>
    /// <param name="scopes">The scope short names.</param>
    /// <returns>These options, for chaining.</returns>
    public NimBusMcpOptions Scopes(params string[] scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);

        _scopes.AddRange(scopes);
        return this;
    }

    /// <summary>Accepts NimBus agent API keys on <c>/mcp</c>. Entra mode only, as the WebApp requires.</summary>
    /// <returns>These options, for chaining.</returns>
    public NimBusMcpOptions AllowAgentKeys()
    {
        AgentKeysAllowed = true;
        return this;
    }

    /// <summary>
    /// Browser origins allowed to call <c>/mcp</c>. In local development, localhost origins are always allowed.
    /// </summary>
    /// <param name="origins">The origins, such as <c>https://agents.example.com</c>.</param>
    /// <returns>These options, for chaining.</returns>
    public NimBusMcpOptions AllowedOrigins(params string[] origins)
    {
        ArgumentNullException.ThrowIfNull(origins);

        _allowedOrigins.AddRange(origins);
        return this;
    }

    internal void Write(EnvironmentCallbackContext context)
    {
        var variables = context.EnvironmentVariables;
        if (TenantId is not null && ClientId is not null)
        {
            variables["NimBus__Mcp__Enabled"] = "true";
            variables["NimBus__Mcp__Entra__TenantId"] = TenantId.Resource;
            variables["NimBus__Mcp__Entra__ClientId"] = ClientId.Resource;
        }
        else
        {
            variables["NimBus__Mcp__EnableForLocalDevelopment"] = "true";
        }

        for (var i = 0; i < _scopes.Count; i++)
            variables[$"NimBus__Mcp__Entra__Scopes__{i}"] = _scopes[i];

        for (var i = 0; i < _allowedOrigins.Count; i++)
            variables[$"NimBus__Mcp__AllowedOrigins__{i}"] = _allowedOrigins[i];

        if (AgentKeysAllowed)
            variables["NimBus__Mcp__AgentKeys__Enabled"] = "true";
    }
}
