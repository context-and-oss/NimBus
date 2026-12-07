#pragma warning disable CA1707, CA2007
using System;
using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.AppHost.Tests;

[TestClass]
public sealed class AppHostLaunchSettingsTests
{
    [TestMethod]
    public void Https_profile_does_not_use_known_conflicting_resource_service_port()
    {
        var launchSettingsPath = Path.Combine(AppContext.BaseDirectory, "AppHost.launchSettings.json");
        using var document = JsonDocument.Parse(File.ReadAllText(launchSettingsPath));
        var environment = document.RootElement
            .GetProperty("profiles")
            .GetProperty("https")
            .GetProperty("environmentVariables");
        var endpoint = environment.GetProperty("DOTNET_RESOURCE_SERVICE_ENDPOINT_URL").GetString();
        var port = new Uri(endpoint!, UriKind.Absolute).Port;

        Assert.AreNotEqual(22080, port, "Port 22080 collides with a common Windows Hyper-V exclusion range.");
    }

    [TestMethod]
    public void Http_profiles_allow_unsecured_transport_for_both_AppHosts()
    {
        var demoLaunchSettings = Path.Combine(AppContext.BaseDirectory, "AppHost.launchSettings.json");
        var mainLaunchSettings = Path.Combine(RepoRoot(), "src", "NimBus.AppHost", "Properties", "launchSettings.json");

        foreach (var path in new[] { demoLaunchSettings, mainLaunchSettings })
        {
            Assert.IsTrue(File.Exists(path), path);
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var environment = document.RootElement
                .GetProperty("profiles")
                .GetProperty("http")
                .GetProperty("environmentVariables");

            Assert.AreEqual(
                "true",
                environment.GetProperty("ASPIRE_ALLOW_UNSECURED_TRANSPORT").GetString(),
                $"HTTP launch profile in '{path}' must set ASPIRE_ALLOW_UNSECURED_TRANSPORT=true.");
        }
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
