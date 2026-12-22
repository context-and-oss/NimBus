using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using NimBus.Extensions.Identity.Controllers;
using NimBus.WebApp.ManagementApi;

namespace NimBus.WebApp.RateLimiting;

/// <summary>
/// Attaches the four rate-limiting policies to exactly the actions they protect.
/// <para>
/// The controllers carrying these routes live in <c>Controllers/ApiContract.g.cs</c>,
/// which NSwag regenerates on every build, so an <c>[EnableRateLimiting]</c>
/// attribute there would be erased. The repo already solves this exact problem
/// the same way — see <see cref="AllowAnonymousActionsConvention"/>, whose
/// comment records why a class-level attribute is the wrong tool. Keying on
/// controller type plus <c>nameof(action)</c> also turns an NSwag rename into a
/// build break rather than a silently dropped policy.
/// </para>
/// </summary>
internal sealed class RateLimitPoliciesConvention : IApplicationModelConvention
{
    private readonly RateLimitOptions _options;

    public RateLimitPoliciesConvention(RateLimitOptions options) => _options = options;

    public void Apply(ApplicationModel application)
    {
        if (!_options.Enabled)
        {
            // Kill switch: the policies stay registered (so UseRateLimiter cannot
            // throw at startup) but nothing carries their metadata.
            return;
        }

        foreach (var controller in application.Controllers)
        {
            foreach (var action in controller.Actions)
            {
                var policy = PolicyFor(controller, action);
                if (policy is null)
                {
                    continue;
                }

                foreach (var selector in action.Selectors)
                {
                    if (policy == RateLimitPolicyNames.Login && !MatchesHttpMethod(selector, "POST"))
                    {
                        // The AccountController actions are overloaded: GET renders the
                        // page, POST verifies the credential or token. Throttling the
                        // page would break sign-in for anyone who reloads it.
                        continue;
                    }

                    selector.EndpointMetadata.Add(new EnableRateLimitingAttribute(policy));
                }
            }
        }
    }

    private static string? PolicyFor(ControllerModel controller, ActionModel action)
    {
        var type = controller.ControllerType;

        // /api/v1/admin/* is precisely these controllers' actions — matched at
        // controller scope deliberately, less the named Settings reads, and
        // asserted in both directions by RateLimitEndpointMetadataTests so a
        // future route move breaks the test instead of silently widening or
        // narrowing the policy.
        if (type == typeof(AdminApiController)
            || type == typeof(SimulationApiController)
            || type == typeof(McpAccessApiController)
            || type == typeof(AgentKeysApiController)
            || type == typeof(DashboardTokensApiController)
            || type == typeof(CostApiController)
            || type == typeof(NimBus.WebApp.Controllers.IntelligenceSettingsController))
        {
            return IsSettingsRead(type, action.ActionMethod.Name) ? null : RateLimitPolicyNames.Admin;
        }

        if (type == typeof(AgentApiController)
            && action.ActionMethod.Name == nameof(AgentApiController.GetAgentReceive))
        {
            return RateLimitPolicyNames.AgentReceive;
        }

        if (type == typeof(MessageApiController)
            && action.ActionMethod.Name == nameof(MessageApiController.PostMessagesSearch))
        {
            return RateLimitPolicyNames.Search;
        }

        if (type == typeof(AuditApiController)
            && action.ActionMethod.Name == nameof(AuditApiController.PostAuditsSearch))
        {
            return RateLimitPolicyNames.Search;
        }

        // A rule preview reads a day of the endpoint's message history.
        if (type == typeof(AlertRulesApiController)
            && action.ActionMethod.Name == nameof(AlertRulesApiController.PostEndpointAlertRulePreview))
        {
            return RateLimitPolicyNames.AlertRulePreview;
        }

        // Forgot-password and reset-password share the login budget (security review M5):
        // each POST either sends a mail or tries a reset token.
        if (type == typeof(AccountController)
            && action.ActionMethod.Name is nameof(AccountController.Login)
                or nameof(AccountController.ForgotPassword)
                or nameof(AccountController.ResetPassword))
        {
            return RateLimitPolicyNames.Login;
        }

        return null;
    }

    /// <summary>
    /// The configuration and status reads the Settings page makes for its feature chips and
    /// panels. It makes about a dozen of them on every load and on every switch between
    /// features, and the agent-key anomaly report is polled on every page, so a Site Owner
    /// clicking through Settings ran out of the admin budget within a minute. Each is a cheap
    /// read of configuration or an in-memory snapshot, so it stays under the global per-caller
    /// limit only. Every admin write, and every admin read that scans Service Bus, the store or
    /// Azure, keeps the admin policy; a new admin action does too unless it is added here.
    /// </summary>
    private static bool IsSettingsRead(Type controller, string action)
        => (controller == typeof(AdminApiController)
                && action is nameof(AdminApiController.GetAdminPlatformConfig)
                    or nameof(AdminApiController.GetAdminHeartbeatSettings)
                    or nameof(AdminApiController.GetAdminHeartbeatOverview)
                    or nameof(AdminApiController.GetAdminAuditSettings))
           || (controller == typeof(McpAccessApiController)
                && action is nameof(McpAccessApiController.GetAdminMcpSettings))
           || (controller == typeof(AgentKeysApiController)
                && action is nameof(AgentKeysApiController.GetAdminAgentKeys)
                    or nameof(AgentKeysApiController.GetAdminAgentKeyAnomalies))
           || (controller == typeof(DashboardTokensApiController)
                && action is nameof(DashboardTokensApiController.GetAdminDashboardTokens))
           || (controller == typeof(SimulationApiController)
                && action is nameof(SimulationApiController.GetAdminSimulation))
           || (controller == typeof(NimBus.WebApp.Controllers.IntelligenceSettingsController)
                && action is nameof(NimBus.WebApp.Controllers.IntelligenceSettingsController.Get));

    private static bool MatchesHttpMethod(SelectorModel selector, string method)
        => selector.ActionConstraints
            .OfType<HttpMethodActionConstraint>()
            .Any(constraint => constraint.HttpMethods.Contains(method, StringComparer.OrdinalIgnoreCase))
        || selector.EndpointMetadata
            .OfType<HttpMethodMetadata>()
            .Any(metadata => metadata.HttpMethods.Contains(method, StringComparer.OrdinalIgnoreCase));
}
