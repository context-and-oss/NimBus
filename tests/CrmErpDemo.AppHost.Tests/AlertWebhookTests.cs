#pragma warning disable CA1707, CA2007
extern alias AppHost;

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// Endpoint alert webhooks in the demo: a local run switches them on for the Resolver and the
/// WebApp with one development key and lets them reach a receiver on this machine; the Azure
/// deployment gives both one key, generated on its first deploy.
/// </summary>
[TestClass]
public sealed class AlertWebhookTests
{
    private const string SigningKey = "NimBus__Alerts__Webhook__SigningKey";

    [TestMethod]
    public async Task A_local_run_gives_the_Resolver_and_the_WebApp_the_same_signing_key()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>();

        var resolver = await AppHostEnvironment.Of(builder, "resolver");
        var webApp = await AppHostEnvironment.Of(builder, "nimbus-ops");

        var key = (string)resolver[SigningKey];
        Assert.IsTrue(key.Length >= 32, "The Resolver rejects a signing key shorter than 32 characters.");
        Assert.AreEqual(key, webApp[SigningKey], "The WebApp shows a secret the Resolver's signature must match.");
    }

    [TestMethod]
    public async Task A_local_run_lets_webhooks_reach_a_receiver_on_this_machine()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>();

        var resolver = await AppHostEnvironment.Of(builder, "resolver");
        var webApp = await AppHostEnvironment.Of(builder, "nimbus-ops");

        Assert.AreEqual("true", resolver["NimBus__Alerts__Webhook__AllowInsecureHttp"]);
        Assert.AreEqual("true", resolver["NimBus__Alerts__Webhook__AllowPrivateNetworks"]);
        Assert.AreEqual("true", webApp["NimBus__Alerts__Webhook__AllowInsecureHttp"]);
        Assert.AreEqual("true", webApp["NimBus__Alerts__Webhook__AllowPrivateNetworks"], "Alert rules call webhooks from the WebApp.");
    }

    [TestMethod]
    public async Task The_Azure_deployment_gives_the_Resolver_and_the_WebApp_one_generated_signing_key()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish"]);

        var key = builder.Resources.OfType<ParameterResource>().Single(p => p.Name == "alert-webhook-signing-key");
        Assert.IsTrue(key.Secret);
        Assert.IsInstanceOfType<GenerateParameterDefault>(key.Default, "The first deploy generates the key.");

        foreach (var name in new[] { "resolver", "nimbus-ops" })
        {
            var environment = await AppHostEnvironment.Of(builder, name);
            Assert.AreSame(key, environment[SigningKey], $"{name} must use the deployment's key, not the development key.");
            Assert.IsFalse(environment.ContainsKey("NimBus__Alerts__Webhook__AllowInsecureHttp"), $"{name} calls https receivers only in Azure.");
            Assert.IsFalse(environment.ContainsKey("NimBus__Alerts__Webhook__AllowPrivateNetworks"), $"{name} calls public receivers only in Azure.");
        }
    }
}
