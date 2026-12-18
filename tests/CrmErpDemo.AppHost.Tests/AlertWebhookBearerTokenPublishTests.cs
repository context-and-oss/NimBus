#pragma warning disable CA1707, CA2007
extern alias AppHost;

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// Alert webhooks that carry NimBus's Entra token in the Azure deployment: the Resolver (which sends
/// subscription deliveries) and nimbus-ops (which sends rule notices and validates MCP subscriptions)
/// both get the bearer-token prefix and audience, and only when the deploy supplies them.
/// </summary>
[TestClass]
public sealed class AlertWebhookBearerTokenPublishTests
{
    private static readonly string[] Runtimes = ["resolver", "nimbus-ops"];

    [TestMethod]
    public async Task Without_the_parameters_no_runtime_gets_bearer_token_settings()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish"]);

        foreach (var runtime in Runtimes)
        {
            var environment = await AppHostEnvironment.Of(builder, runtime);
            Assert.IsFalse(
                environment.Keys.Any(k => k.StartsWith("NimBus__Alerts__Webhook__BearerTokens__", StringComparison.Ordinal)),
                $"{runtime} must send no token unless the deploy names a receiver.");
        }
    }

    [TestMethod]
    public async Task With_only_one_parameter_no_runtime_gets_bearer_token_settings()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish", "--Parameters:alert-webhook-token-url-prefix=https://webhook.example.net/hooks/"]);

        foreach (var runtime in Runtimes)
        {
            var environment = await AppHostEnvironment.Of(builder, runtime);
            Assert.IsFalse(
                environment.Keys.Any(k => k.StartsWith("NimBus__Alerts__Webhook__BearerTokens__", StringComparison.Ordinal)),
                $"{runtime} would log an incomplete BearerTokens entry and turn alert webhooks off.");
        }
    }

    [TestMethod]
    public async Task With_both_parameters_the_Resolver_and_nimbus_ops_send_tokens_to_the_prefix()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish",
             "--Parameters:alert-webhook-token-url-prefix=https://webhook.example.net/hooks/",
             "--Parameters:alert-webhook-token-audience=api://receiver"]);

        foreach (var runtime in Runtimes)
        {
            var environment = await AppHostEnvironment.Of(builder, runtime);
            Assert.AreEqual(
                "alert-webhook-token-url-prefix",
                ((ParameterResource)environment["NimBus__Alerts__Webhook__BearerTokens__0__UrlPrefix"]).Name,
                runtime);
            Assert.AreEqual(
                "alert-webhook-token-audience",
                ((ParameterResource)environment["NimBus__Alerts__Webhook__BearerTokens__0__Audience"]).Name,
                runtime);
            Assert.IsTrue(environment.ContainsKey("NimBus__Alerts__Webhook__SigningKey"), $"{runtime} still signs every delivery.");
        }
    }
}
