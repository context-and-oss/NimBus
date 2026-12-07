#pragma warning disable CA1707, CA2007
extern alias AppHost;

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.AppHost.Tests;

[TestClass]
public sealed class LocalDevAspireWiringTests
{
    [TestMethod]
    [DataRow("nimbus-ops")]
    [DataRow("crm-api")]
    [DataRow("erp-api")]
    public async Task Local_run_registers_an_HTTP_health_check_on_core_HTTP_services(string resourceName)
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>();
        var resource = builder.Resources.Single(r => r.Name == resourceName);

        Assert.IsTrue(
            resource.Annotations.OfType<HealthCheckAnnotation>().Any(),
            $"Resource '{resourceName}' should register an HTTP health check for local Aspire readiness.");
    }

    [TestMethod]
    [DataRow("crm-web")]
    [DataRow("erp-web")]
    public async Task Local_run_configures_automatic_npm_installation_for_Vite_apps(string resourceName)
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>();
        var installer = builder.Resources.FirstOrDefault(r =>
            r.Name.StartsWith(resourceName, StringComparison.Ordinal)
            && r.Name.Contains("installer", StringComparison.OrdinalIgnoreCase));

        Assert.IsNotNull(
            installer,
            $"Expected an npm installer resource for '{resourceName}' (via .WithNpm()).");
    }

    [TestMethod]
    [DataRow("Crm.Web")]
    [DataRow("Erp.Web")]
    public void Vite_configs_enable_strictPort_for_Aspire_proxy_stability(string spaFolder)
    {
        var configPath = Path.Combine(RepoRoot(), "samples", "CrmErpDemo", spaFolder, "vite.config.ts");
        Assert.IsTrue(File.Exists(configPath), configPath);
        var content = File.ReadAllText(configPath);

        StringAssert.Contains(
            content,
            "strictPort: true",
            StringComparison.Ordinal,
            $"{spaFolder}/vite.config.ts must set strictPort: true so restarts do not strand Aspire's proxy.");
    }

    private static string RepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "src", "NimBus.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
