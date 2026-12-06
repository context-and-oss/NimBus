#pragma warning disable CA1707, CA2007
using System;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.WebApp.Tests;

/// <summary>
/// The Azure deployment gives the WebApp the setting its Application Insights telemetry is
/// gated on. Startup.Observability turns the SDK on only for
/// <c>APPLICATIONINSIGHTS_CONNECTION_STRING</c>; the template used to pass the instrumentation
/// key alone, so a deployed WebApp sent no telemetry.
/// </summary>
[TestClass]
public class ApplicationInsightsDeploymentTests
{
    [TestMethod]
    public void Deployment_template_gives_the_webapp_the_application_insights_connection_string()
    {
        var bicep = File.ReadAllText(LocateRepoFile(Path.Combine("deploy", "bicep", "deploy.webapp.bicep")))
            .ReplaceLineEndings("\n");

        Assert.MatchesRegex(
            @"resource appInsights 'Microsoft\.Insights/components@[^']+' existing = \{\n\s*name: appInsightsName\n\}",
            bicep,
            "deploy.webapp.bicep must read the Application Insights component deploy.core.bicep creates.");

        // The connection string carries the ingestion key, so it must travel in the secure
        // settings object, never in the plain settings array kept in deployment history.
        var secureSettings = Regex.Match(bicep, @"var coreWebAppSecretSettings = (?<body>.*?)\n\n", RegexOptions.Singleline);
        Assert.IsTrue(secureSettings.Success, "deploy.webapp.bicep must define coreWebAppSecretSettings.");
        Assert.Contains(
            "APPLICATIONINSIGHTS_CONNECTION_STRING: appInsights.properties.ConnectionString",
            secureSettings.Groups["body"].Value,
            StringComparison.Ordinal);
        Assert.DoesNotContain("name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'", bicep, StringComparison.Ordinal);
    }

    private static string LocateRepoFile(string relativePath)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException($"Could not find {relativePath} above {AppContext.BaseDirectory}.");
    }
}
