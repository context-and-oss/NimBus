using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Protocol;
using Microsoft.AspNetCore.Authorization;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Mcp.Prompts;
using NimBus.WebApp.Mcp.Tools;
using NimBus.WebApp.RateLimiting;
using NimBus.WebApp.Services.AgentApiKeys;
using Microsoft.AspNetCore.Authentication;

namespace NimBus.WebApp.Mcp;

/// <summary>The operator MCP endpoint's resolved settings, registered as a singleton.</summary>
/// <param name="Mode">How callers are authenticated.</param>
/// <param name="Options">The bound <c>NimBus:Mcp</c> options.</param>
public sealed record McpOperatorRuntime(McpAuthenticationMode Mode, McpOperatorOptions Options);

/// <summary>Registers, guards and maps the opt-in operator MCP endpoint.</summary>
public static class McpOperatorServiceCollectionExtensions
{
    /// <summary>
    /// Registers the operator MCP server when <c>NimBus:Mcp:Enabled</c> is set. Tools are
    /// registered explicitly; nothing is discovered by assembly scan. Call after the WebApp's
    /// authentication stack so the local-dev scheme, when active, already exists.
    /// </summary>
    /// <exception cref="InvalidOperationException">Enabled without any usable authentication.</exception>
    public static IServiceCollection AddNimBusOperatorMcp(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var options = configuration.GetSection(McpOperatorOptions.SectionName).Get<McpOperatorOptions>() ?? new McpOperatorOptions();
        var mode = McpAuthenticationModeResolver.Resolve(
            options,
            environment.IsDevelopment(),
            configuration.GetValue<bool>("EnableLocalDevAuthentication"));

        services.AddSingleton(new McpOperatorRuntime(mode, options));
        if (mode == McpAuthenticationMode.Disabled)
            return services;

        if (mode == McpAuthenticationMode.Entra)
            AddEntraAuthentication(services, options.Entra, options.AgentKeys.Enabled);

        services.AddAuthorization(authorization => authorization.AddPolicy(McpOperatorPolicies.Observe, policy =>
        {
            if (mode == McpAuthenticationMode.LocalDevelopment)
            {
                policy.AddAuthenticationSchemes(LocalDevAuthHandler.SchemeName).RequireAuthenticatedUser();
                return;
            }

            // The policy scheme picks exactly one of the bearer and the key scheme per request, so a
            // key principal and an Entra principal are never merged.
            policy.AddAuthenticationSchemes(McpAuthenticationSchemes.Auth)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => McpOperatorPermissions.CanObserve(context.User))
                .AddRequirements(new McpAccessRequirement());
        }));

        // The site Owner's access policy, read live from shared storage.
        services.AddSingleton<IMcpAccessPolicyProvider, McpAccessPolicyProvider>();
        services.AddSingleton<McpAccessRefusals>();
        services.AddScoped<IAuthorizationHandler, McpAccessRequirementHandler>();

        services.AddMcpServer(server =>
            {
                server.ServerInfo = new Implementation
                {
                    Name = "nimbus-operator",
                    Title = "NimBus operator",
                    Version = ServerVersion(),
                };
                server.ServerInstructions = OperatorInstructions.Text;
            })
            .WithHttpTransport(http => http.Stateless = true)
            .WithTools<OperatorDiscoveryTools>(ToolSerializerOptions)
            .WithTools<OperatorMessageTools>(ToolSerializerOptions)
            .WithTools<OperatorInsightTools>(ToolSerializerOptions)
            .WithTools<OperatorActionTools>(ToolSerializerOptions)
            .WithTools<OperatorWorklistTools>(ToolSerializerOptions)
            .WithTools<OperatorApprovalTools>(ToolSerializerOptions)
            .WithTools<OperatorEndpointSetupTools>(ToolSerializerOptions)
            .WithTools<OperatorAlertRuleTools>(ToolSerializerOptions)
            .WithTools<OperatorConfigurationTools>(ToolSerializerOptions)
            .WithPrompts([typeof(OperatorPrompts)])
            .WithCompleteHandler(OperatorPromptCompletions.HandleAsync)
            .WithRequestFilters(filters => filters
                .AddListToolsFilter(McpToolAccess.FilterList)
                .AddCallToolFilter(McpToolAccess.FilterCall)
                .AddListPromptsFilter(McpPromptAccess.FilterList)
                .AddGetPromptFilter(McpPromptAccess.FilterGet)
                .AddCompleteFilter(McpPromptAccess.FilterComplete));

        services.AddScoped<OperatorEndpointCatalog>();
        services.AddScoped<OperatorQueries>();
        services.AddScoped<OperatorPayloadAccess>();
        services.AddScoped<IOperatorClassificationSource>(sp => new OperatorClassificationSource(
            sp.GetServices<NimBus.Extensions.IntegrationIntelligence.FailureClassificationReader>(),
            sp.GetServices<NimBus.Extensions.IntegrationIntelligence.FailureClassificationRecorder>()));
        services.AddScoped<OperatorActionAccess>();
        services.AddScoped<OperatorWorklist>();
        // Counts over the optional alert signal store; unavailable without one (ADR-018).
        services.AddScoped<OperatorMessageVolume>();
        services.AddSingleton<OperatorActionTokens>();
        services.AddSingleton<OperatorMutationLimiter>();
        // The operator operation journal and its reconciler. Both do nothing
        // without a registered IOperatorOperationStore (ADR-018). AddSingleton<IHostedService>
        // with a factory, because a second AddHostedService of a class is silently dropped.
        services.TryAddScoped<NimBus.WebApp.Services.Operations.OperatorOperationJournal>();
        services.AddSingleton<NimBus.WebApp.Services.Operations.OperatorOperationReconciler>();
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp => sp.GetRequiredService<NimBus.WebApp.Services.Operations.OperatorOperationReconciler>());
        services.TryAddSingleton<NimBus.WebApp.Services.EndpointOwnershipEditor>();
        services.TryAddSingleton(sp => NimBus.WebApp.Services.EndpointAlertSubscriptionRules.OptionsFrom(sp.GetRequiredService<IConfiguration>()));
        services.TryAddSingleton<NimBus.WebApp.Services.EndpointAlertSubscriptionRules>();
        services.TryAddSingleton(NimBus.WebApp.Services.AlertRules.AlertRuleServiceCollectionExtensions.CreateDelivery);
        services.TryAddScoped(sp => new NimBus.WebApp.Services.AlertRules.AlertRuleEditor(
            sp.GetRequiredService<NimBus.WebApp.Services.AlertRules.AlertRuleDelivery>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<NimBus.MessageStore.Abstractions.IAlertSignalStore>(),
            sp.GetService<NimBus.Extensions.IntegrationIntelligence.FailureClassificationReader>()));
        services.TryAddSingleton(TimeProvider.System);
        services.AddDataProtection();
        // The approval tools file requests through the same service the inbox decides them with.
        NimBus.WebApp.Services.Approvals.ApprovalServiceCollectionExtensions.AddNimBusApprovals(services);

        return services;
    }

    /// <summary>Adds the Origin and loopback checks ahead of authentication. No-op when disabled.</summary>
    public static IApplicationBuilder UseNimBusOperatorMcpGuard(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var runtime = app.ApplicationServices.GetService<McpOperatorRuntime>();
        return runtime is null || runtime.Mode == McpAuthenticationMode.Disabled
            ? app
            : app.UseMiddleware<McpRequestGuardMiddleware>();
    }

    /// <summary>
    /// Maps <c>/mcp</c> behind the observe policy and, when rate limiting is on, the MCP rate
    /// limit. Returns null and maps nothing when the endpoint is disabled.
    /// </summary>
    public static IEndpointConventionBuilder? MapNimBusOperatorMcp(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var runtime = endpoints.ServiceProvider.GetService<McpOperatorRuntime>();
        if (runtime is null || runtime.Mode == McpAuthenticationMode.Disabled)
            return null;

        var builder = endpoints.MapMcp(McpOperatorOptions.Path).RequireAuthorization(McpOperatorPolicies.Observe);
        if (endpoints.ServiceProvider.GetService<IOptions<RateLimitOptions>>()?.Value.Enabled == true)
            builder.RequireRateLimiting(RateLimitPolicyNames.Mcp);

        return builder;
    }

    // The release version stamped by the build, without the source-revision suffix.
    // The SDK's defaults omit null members, but the output schemas it derives from the result
    // records mark every member required, so a null member fails client-side validation.
    private static readonly JsonSerializerOptions ToolSerializerOptions = new(McpJsonUtilities.DefaultOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    internal static string ServerVersion()
    {
        var informational = typeof(McpOperatorServiceCollectionExtensions).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(informational) ? "0.0.0" : informational.Split('+')[0];
    }

    private static void AddEntraAuthentication(IServiceCollection services, McpEntraOptions entra, bool agentKeys)
    {
        var authority = entra.Authority;
        var applicationIdUri = entra.ResolvedApplicationIdUri;
        // Validated at startup: a scope the registration lacks makes every client's sign-in fail.
        var scopes = entra.ResolveScopes().Select(scope => $"{applicationIdUri}/{scope}").ToList();
        services.AddSingleton(new McpChallengeScope(string.Join(' ', scopes)));

        var authentication = services.AddAuthentication();
        authentication.AddPolicyScheme(McpAuthenticationSchemes.Auth, "NimBus operator MCP: Entra token or agent key", scheme =>
        {
            // By prefix, never by JWT shape: nbak_ names a NimBus key positively.
            scheme.ForwardDefaultSelector = context => agentKeys && McpAgentKeyDefaults.CarriesKey(context.Request)
                ? McpAgentKeyDefaults.SchemeName
                : McpAuthenticationSchemes.Bearer;
            scheme.ForwardChallenge = McpAuthenticationSchemes.Challenge;
            scheme.ForwardForbid = McpAuthenticationSchemes.Bearer;
        });

        if (agentKeys)
        {
            services.TryAddSingleton<IAgentApiKeyProvider, AgentApiKeyProvider>();
            services.TryAddSingleton<IAgentApiKeyUsageRecorder, AgentApiKeyUsageRecorder>();
            authentication.AddScheme<AuthenticationSchemeOptions, McpAgentKeyAuthenticationHandler>(McpAgentKeyDefaults.SchemeName, scheme =>
                scheme.ForwardChallenge = McpAuthenticationSchemes.Challenge);
        }

        authentication
            .AddJwtBearer(McpAuthenticationSchemes.Bearer, jwt =>
            {
                jwt.Authority = authority;
                jwt.MapInboundClaims = false;
                jwt.ForwardChallenge = McpAuthenticationSchemes.Challenge;
                jwt.TokenValidationParameters.ValidAudiences = [entra.ClientId!, applicationIdUri];
                jwt.TokenValidationParameters.ValidIssuers = [authority, $"https://sts.windows.net/{entra.TenantId}/"];
                jwt.TokenValidationParameters.NameClaimType = "name";
                jwt.TokenValidationParameters.RoleClaimType = "roles";
            })
            // AddMcp registers the SDK's McpAuthenticationHandler; this subclass adds the scope.
            .AddScheme<McpAuthenticationOptions, McpChallengeHandler>(McpAuthenticationSchemes.Challenge, "NimBus operator MCP", mcp =>
            {
                // Built per request so the advertised resource matches the host the client used.
                mcp.Events.OnResourceMetadataRequest = context =>
                {
                    var request = context.HttpContext.Request;
                    context.ResourceMetadata = new ProtectedResourceMetadata
                    {
                        Resource = $"{request.Scheme}://{request.Host}{request.PathBase}{McpOperatorOptions.Path}",
                        AuthorizationServers = [authority],
                        ScopesSupported = scopes,
                        ResourceName = "NimBus operator MCP",
                    };
                    return Task.CompletedTask;
                };
            });
    }
}
