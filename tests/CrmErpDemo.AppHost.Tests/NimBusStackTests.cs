#pragma warning disable CA1707, CA2007
extern alias AppHost;

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using System.Text.RegularExpressions;
using Aspire.Hosting.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// A local run wires NimBus through <c>AddNimBus</c> (Spec 054): the stack adopts the demo's own
/// resolver, nimbus-ops and provisioner and connects every endpoint. The Azure deployment keeps
/// its explicit wiring.
/// </summary>
[TestClass]
public sealed class NimBusStackTests
{
    private static readonly string[] ToolDefaults =
    [
        "nimbus-servicebus", "nimbus-servicebus-emulator", "nimbus-sql", "nimbus-db",
        "nimbus-topology", "nimbus-resolver", "nimbus-webapp",
    ];

    // One builder per test: every testing builder opens file watchers, and the full suite runs
    // close to the default inotify limit.
    [TestMethod]
    public async Task A_local_run_wires_the_demos_NimBus_resources_through_the_stack()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>();

        var stack = Resource(builder, "nimbus");
        foreach (var child in new[] { "nimbus-ops", "resolver", "provisioner", "nimbus-mailpit" })
        {
            Assert.IsTrue(IsChildOf(Resource(builder, child), stack), $"{child} should be grouped under nimbus.");
        }

        foreach (var replaced in ToolDefaults)
        {
            Assert.IsFalse(builder.Resources.Any(r => r.Name == replaced), $"{replaced} is replaced by the demo's own resource.");
        }

        // The NimBus runtimes and every endpoint start after the topology is provisioned.
        foreach (var name in new[] { "nimbus-ops", "resolver", "crm-api", "erp-adapter", "hub-nordic" })
        {
            Assert.IsTrue(
                Resource(builder, name).Annotations.OfType<WaitAnnotation>()
                    .Any(w => w.Resource.Name == "provisioner" && w.WaitType == WaitType.WaitForCompletion),
                $"{name} should start after the topology is provisioned.");
        }

        // MCP under the sign-in bypass, on the SQL store.
        var webApp = await AppHostEnvironment.Of(builder, "nimbus-ops");
        Assert.AreEqual("true", webApp["EnableLocalDevAuthentication"]);
        Assert.AreEqual("true", webApp["NimBus__Mcp__EnableForLocalDevelopment"]);
        Assert.AreEqual("sqlserver", webApp["NimBus__StorageProvider"]);
        Assert.AreEqual("nimbus-store", ((IResource)webApp["ConnectionStrings__sqlserver"]).Name);
        Assert.AreEqual(typeof(CrmErpDemo.Contracts.CrmErpPlatformConfiguration).FullName, webApp["NimBus__PlatformType"]);

        // The live E2E runner waits for these resources by name, so a rename must reach it too.
        foreach (var name in LiveRunnerResources())
        {
            Assert.IsTrue(builder.Resources.Any(r => r.Name == name), $"e2e/scripts/run-live.ts waits for '{name}', which a local run does not add.");
        }
    }

    [TestMethod]
    public async Task Local_Identity_turns_MCP_off_and_keeps_users_in_the_nimbus_database()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--NIMBUS_IDENTITY", "true"]);

        var webApp = await AppHostEnvironment.Of(builder, "nimbus-ops");

        Assert.AreEqual("false", webApp["EnableLocalDevAuthentication"]);
        Assert.IsFalse(webApp.ContainsKey("NimBus__Mcp__EnableForLocalDevelopment"));
        Assert.AreEqual("nimbus-store", ((IResource)webApp["NimBusIdentity__ConnectionString"]).Name);
        Assert.AreEqual("admin@local", webApp["NimBusIdentity__Bootstrap__Email"]);
    }

    [TestMethod]
    public async Task The_Azure_deployment_does_not_use_the_stack()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish"]);

        // "nimbus" is the Azure SQL database there; the stack itself is not added.
        Assert.IsFalse(builder.Resources.Any(r => r.GetType().Name == "NimBusResource"));
        foreach (var replaced in ToolDefaults)
        {
            Assert.IsFalse(builder.Resources.Any(r => r.Name == replaced), $"{replaced} must not reach the deployment.");
        }
    }

    // The quoted names in run-live.ts's `aspire wait` list and its URL lookups.
    private static IEnumerable<string> LiveRunnerResources()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "samples", "CrmErpDemo", "e2e", "scripts", "run-live.ts"));
        var waited = Regex.Match(script, @"for \(const resource of \[(?<names>[^\]]*)\]", RegexOptions.Singleline).Groups["names"].Value;
        var looked = Regex.Matches(script, @"\[""(?<name>[a-z-]+)"", ""[A-Z_]+_URL""\]").Select(m => m.Groups["name"].Value);
        var names = Regex.Matches(waited, @"""(?<name>[a-z-]+)""").Select(m => m.Groups["name"].Value).Concat(looked).Distinct().ToList();
        Assert.IsNotEmpty(names, "run-live.ts no longer matches the pattern this test reads.");
        return names;
    }

    private static string RepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "src", "NimBus.slnx")))
                return directory.FullName;
        }

        throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }

    private static IResource Resource(IDistributedApplicationTestingBuilder builder, string name) =>
        builder.Resources.Single(r => r.Name == name);

    private static bool IsChildOf(IResource child, IResource parent) =>
        child.Annotations.OfType<ResourceRelationshipAnnotation>()
            .Any(r => r.Type == "Parent" && ReferenceEquals(r.Resource, parent));
}
