#pragma warning disable CA1707, CA2007

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public class InitCommandTests
{
    private string _tempDir = null!;

    [TestInitialize]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"nimbus-init-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("5.14.0", false)]
    [DataRow("5.15.0", false)]
    [DataRow("5.15.1", false)]
    [DataRow("5.16.0", false)]
    [DataRow("5.*", false)]
    [DataRow("5.15.*", false)]
    [DataRow("[5.15.1]", false)]
    [DataRow("[5.0.0,6.0.0)", false)]
    [DataRow("[5.15.1,7.0.0)", false)]
    [DataRow("(,5.15.1]", false)]
    [DataRow("( , 5.15.1 ]", false)]
    [DataRow("(,6.0.0)", false)]
    [DataRow("6.0.0-preview.1", true)]
    [DataRow("6.0.0", true)]
    [DataRow("[6.0.0]", true)]
    [DataRow("(6.0.0,)", true)]
    [DataRow("[6.0.0,7.0.0)", true)]
    [DataRow("[*,7.0.0)", true)]
    [DataRow("[*,)", true)]
    [DataRow("6.*", true)]
    [DataRow("*", true)]
    public void Scaffold_starter_names_each_apps_endpoint_when_the_pinned_package_can(string nimbusVersion, bool namesEndpoints)
    {
        ProjectScaffolder.Scaffold(new InitOptions(
            "Acme.Orders", _tempDir, InitMode.Starter, InitCiProvider.GitHub, NimBusVersion: nimbusVersion));

        var appHostProgram = File.ReadAllText(Path.Combine(_tempDir, "src", "Acme.Orders.AppHost", "Program.cs"));
        Assert.AreEqual(namesEndpoints, appHostProgram.Contains(
            "\"../Acme.Orders.Publisher/Acme.Orders.Publisher.csproj\", o => o.Endpoint(\"StorefrontEndpoint\"))", StringComparison.Ordinal));
        Assert.AreEqual(namesEndpoints, appHostProgram.Contains(
            "\"../Acme.Orders.Subscriber/Acme.Orders.Subscriber.csproj\", o => o.Endpoint(\"BillingEndpoint\"));", StringComparison.Ordinal));
        if (!namesEndpoints)
        {
            Assert.DoesNotContain(".Endpoint(", appHostProgram, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public void Scaffold_starter_creates_contracts_publisher_subscriber_and_addnimbus_apphost()
    {
        var result = ProjectScaffolder.Scaffold(new InitOptions(
            "Acme.Orders",
            _tempDir,
            InitMode.Starter,
            InitCiProvider.GitHub,
            NimBusVersion: "5.13.0"));

        Assert.AreEqual("Acme.Orders", result.SolutionName);
        Assert.AreEqual("5.13.0", result.NimBusVersion);

        var expectedFiles = new[]
        {
            "Acme.Orders.slnx",
            "aspire.config.json",
            "README.md",
            Path.Combine(".github", "workflows", "deploy-nimbus.yml"),
            Path.Combine("src", "Acme.Orders.Contracts", "Acme.Orders.Contracts.csproj"),
            Path.Combine("src", "Acme.Orders.Contracts", "OrdersPlatform.cs"),
            Path.Combine("src", "Acme.Orders.Contracts", "Events", "OrderPlaced.cs"),
            Path.Combine("src", "Acme.Orders.Contracts", "Endpoints", "StorefrontEndpoint.cs"),
            Path.Combine("src", "Acme.Orders.Contracts", "Endpoints", "BillingEndpoint.cs"),
            Path.Combine("src", "Acme.Orders.Publisher", "Acme.Orders.Publisher.csproj"),
            Path.Combine("src", "Acme.Orders.Publisher", "Program.cs"),
            Path.Combine("src", "Acme.Orders.Subscriber", "Acme.Orders.Subscriber.csproj"),
            Path.Combine("src", "Acme.Orders.Subscriber", "Program.cs"),
            Path.Combine("src", "Acme.Orders.Subscriber", "Handlers", "OrderPlacedHandler.cs"),
            Path.Combine("src", "Acme.Orders.AppHost", "Acme.Orders.AppHost.csproj"),
            Path.Combine("src", "Acme.Orders.AppHost", "Program.cs"),
        };

        foreach (var rel in expectedFiles)
        {
            Assert.IsTrue(File.Exists(Path.Combine(_tempDir, rel)), $"Expected generated file '{rel}' to exist.");
        }

        var appHostCsproj = File.ReadAllText(Path.Combine(_tempDir, "src", "Acme.Orders.AppHost", "Acme.Orders.AppHost.csproj"));
        Assert.Contains("Aspire.Hosting.Azure.AppContainers", appHostCsproj, StringComparison.Ordinal);

        var appHostProgram = File.ReadAllText(Path.Combine(_tempDir, "src", "Acme.Orders.AppHost", "Program.cs"));
        Assert.Contains("builder.AddAzureContainerAppEnvironment(\"aca\")", appHostProgram, StringComparison.Ordinal);
        Assert.Contains("builder.AddNimBus<OrdersPlatform>(\"nimbus\")", appHostProgram, StringComparison.Ordinal);
        Assert.Contains(".WithMcp()", appHostProgram, StringComparison.Ordinal);
        Assert.Contains("nimbus.AddEndpoint(\"publisher\"", appHostProgram, StringComparison.Ordinal);
        Assert.Contains(".WithExternalHttpEndpoints()", appHostProgram, StringComparison.Ordinal);
        Assert.Contains("nimbus.AddEndpoint(\"subscriber\"", appHostProgram, StringComparison.Ordinal);

        Assert.DoesNotContain(".Endpoint(", appHostProgram, StringComparison.Ordinal);

        var workflow = File.ReadAllText(Path.Combine(_tempDir, ".github", "workflows", "deploy-nimbus.yml"));
        Assert.Contains("--version 5.13.0", workflow, StringComparison.Ordinal);
        Assert.Contains("Acme.Orders.Contracts@", workflow, StringComparison.Ordinal);
        Assert.Contains("nb doctor --azure", workflow, StringComparison.Ordinal);
        Assert.Contains("--create-network", workflow, StringComparison.Ordinal);

        var aspireConfig = File.ReadAllText(Path.Combine(_tempDir, "aspire.config.json"));
        Assert.Contains("src/Acme.Orders.AppHost/Acme.Orders.AppHost.csproj", aspireConfig, StringComparison.Ordinal);

        var readme = File.ReadAllText(Path.Combine(_tempDir, "README.md"));
        Assert.Contains("aspire run", readme, StringComparison.Ordinal);
        Assert.Contains("aspire deploy", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("aspire run --project", readme, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Scaffold_platform_mode_creates_only_contracts_and_azdo_pipeline()
    {
        _ = ProjectScaffolder.Scaffold(new InitOptions(
            "Contoso",
            _tempDir,
            InitMode.Platform,
            InitCiProvider.AzDo,
            NimBusVersion: "5.13.0"));

        Assert.IsTrue(File.Exists(Path.Combine(_tempDir, "Contoso.slnx")));
        Assert.IsFalse(File.Exists(Path.Combine(_tempDir, "aspire.config.json")));
        Assert.IsTrue(File.Exists(Path.Combine(_tempDir, "azure-pipelines.yml")));
        Assert.IsTrue(File.Exists(Path.Combine(_tempDir, "src", "Contoso.Contracts", "ContosoPlatform.cs")));
        Assert.IsFalse(Directory.Exists(Path.Combine(_tempDir, "src", "Contoso.AppHost")));
        Assert.IsFalse(Directory.Exists(Path.Combine(_tempDir, "src", "Contoso.Publisher")));

        var pipeline = File.ReadAllText(Path.Combine(_tempDir, "azure-pipelines.yml"));
        Assert.Contains("nimbusVersion: '5.13.0'", pipeline, StringComparison.Ordinal);
        Assert.Contains("nimbusPlatformFeed: ''", pipeline, StringComparison.Ordinal);
        Assert.Contains("--create-network", pipeline, StringComparison.Ordinal);
        Assert.Contains("Contoso.Contracts@", pipeline, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Scaffold_avoids_duplicate_platform_suffix_and_namespace_shadowing_when_name_ends_with_Platform()
    {
        _ = ProjectScaffolder.Scaffold(new InitOptions(
            "Contoso.Platform",
            _tempDir,
            InitMode.Platform,
            InitCiProvider.None,
            NimBusVersion: "5.13.0"));

        var platformFile = Path.Combine(_tempDir, "src", "Contoso.Platform.Contracts", "ContosoPlatform.cs");
        Assert.IsTrue(File.Exists(platformFile), "Expected ContosoPlatform.cs instead of PlatformPlatform.cs.");
        var content = File.ReadAllText(platformFile);
        Assert.Contains(": NimBus.Core.Platform", content, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Scaffold_refuses_to_overwrite_existing_files_without_force()
    {
        _ = ProjectScaffolder.Scaffold(new InitOptions("Acme", _tempDir, InitMode.Platform, InitCiProvider.None, "5.13.0"));

        Assert.Throws<CommandException>(() =>
            ProjectScaffolder.Scaffold(new InitOptions("Acme", _tempDir, InitMode.Platform, InitCiProvider.None, "5.13.0", Force: false)));

        // Succeeds with Force = true
        var rerun = ProjectScaffolder.Scaffold(new InitOptions("Acme", _tempDir, InitMode.Platform, InitCiProvider.None, "5.13.0", Force: true));
        Assert.IsNotEmpty(rerun.CreatedFiles);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("123Invalid")]
    [DataRow("Acme..Broken")]
    [DataRow("Acme-Hyphen")]
    public void ValidateSolutionName_rejects_invalid_csharp_namespace_names(string invalid)
    {
        Assert.Throws<CommandException>(() => ProjectScaffolder.ValidateSolutionName(invalid));
    }

    [TestMethod]
    public void ResolveNimBusVersion_requires_explicit_version_on_unversioned_dev_build()
    {
        Assert.AreEqual("6.0.0", ProjectScaffolder.ResolveNimBusVersion("6.0.0"));
        if (BicepTemplateProvider.ResolveVersion() == "0.0.0")
        {
            Assert.Throws<CommandException>(() => ProjectScaffolder.ResolveNimBusVersion(null));
        }
    }
}
