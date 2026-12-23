#pragma warning disable CA1707, CA2007
using System.IO.Compression;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.CommandLine;
using NimBus.CommandLine.Commands;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// The WebApp resolves its <c>IPlatform</c> catalog from <c>NimBus__PlatformType</c> /
/// <c>NimBus__PlatformAssembly</c>. Deploying without a custom catalog refuses to replace a
/// live own catalog unless <c>--use-built-in-catalog</c> is passed explicitly, and never
/// deletes those settings without the flag.
/// </summary>
[TestClass]
public sealed class PlatformAppSettingsTests
{
    private const string DefaultResourceGroup = "rg-acme-test";
    private const string DefaultWebApp = "webapp-acme-test-management";

    private static readonly AppDeploymentOptions Options = new(
        SolutionId: "acme",
        Environment: "test",
        ResourceGroupName: DefaultResourceGroup,
        Configuration: "Release",
        Target: AppDeploymentTarget.WebApp);

    [TestMethod]
    public async Task DeployingWithoutAPlatformPackage_WhenNoCustomCatalogIsLive_DeploysAndDeletesNothing()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
                ("AzureAd__ClientSecret", "super-secret"),
                ("NimBus:PlatformType", "Ignored.ColonPlatform"),
            ],
        };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        await service.DeployAsync(Options, CancellationToken.None);

        Assert.Contains(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.Contains("appsettings delete", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.Contains("appsettings set", StringComparison.Ordinal), az.Calls);
        CollectionAssert.AreEqual(new[] { LiveEnvironment.NamesQuery }, az.SettingsListQueries.ToList());
    }

    [TestMethod]
    public async Task DeployingWithoutAPlatformPackage_WhenOwnCatalogIsLive_RefusesAndDeploysNothing()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
                ("AzureAd__ClientSecret", "super-secret"),
                ("NimBus:PlatformType", "Ignored.ColonPlatform"),
                ("NimBus__PlatformType", "Acme.Contracts.AcmePlatform"),
                ("NimBus__PlatformAssembly", "Acme.Contracts.dll"),
            ],
        };
        var artifacts = new StubArtifacts();
        var service = new AppDeploymentService(az, artifacts, platformPackage: null);

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.DeployAsync(Options with { Target = AppDeploymentTarget.All }, CancellationToken.None));

        Assert.Contains(DefaultWebApp, ex.Message, StringComparison.Ordinal);
        Assert.Contains("Acme.Contracts.AcmePlatform", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Acme.Contracts.dll", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was deployed by this command", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--platform-package", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--platform-feed", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--platform <TYPE>", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Using platform", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Staged the WebApp", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--use-built-in-catalog", ex.Message, StringComparison.Ordinal);
        Assert.Contains("masking", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--assembly", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret", ex.Message, StringComparison.Ordinal);

        CollectionAssert.AreEqual(
            new[]
            {
                LiveEnvironment.NamesQuery,
                "[?name=='NimBus__PlatformType' || name=='NimBus__PlatformAssembly'].{name:name, value:value}",
            },
            az.SettingsListQueries.ToList());

        Assert.AreEqual(0, artifacts.CallCount, "No artifact should be downloaded or built on refusal.");
        Assert.DoesNotContain(call => call.Contains("--query tags", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.StartsWith("appservice plan", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.StartsWith("functionapp", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.Contains("appsettings delete", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithoutAPlatformPackage_OnPrivateNetwork_RefusesBeforeDnsPreflight()
    {
        var dnsChecks = 0;
        var az = new FakeAppDeploymentCli
        {
            ResourceGroupTagsJson = """{"nimbus-network-mode":"private"}""",
            Settings = [("NimBus__PlatformType", "Acme.Contracts.AcmePlatform")],
        };
        var dnsCheck = new PrivateEndpointDnsCheck(
            az,
            resolve: (_, _) =>
            {
                dnsChecks++;
                throw new InvalidOperationException("DNS preflight must not run when the catalog guard refuses.");
            },
            delay: (_, _) => Task.CompletedTask);
        var artifacts = new StubArtifacts();
        var service = new AppDeploymentService(az, artifacts, platformPackage: null, dnsCheck: dnsCheck);

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.DeployAsync(Options with { Target = AppDeploymentTarget.All }, CancellationToken.None));

        Assert.Contains("Refusing to deploy the built-in catalog", ex.Message, StringComparison.Ordinal);
        Assert.AreEqual(0, dnsChecks);
        Assert.AreEqual(0, artifacts.CallCount);
        Assert.DoesNotContain(call => call.Contains("--query tags", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.StartsWith("network private-endpoint", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithoutAPlatformPackage_WhenOnlyPlatformTypeIsSet_RefusesWithoutAssembly()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings = [("NimBus__PlatformType", "Acme.Contracts.AcmePlatform")],
        };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.DeployAsync(Options, CancellationToken.None));

        Assert.Contains("Acme.Contracts.AcmePlatform", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("NimBus__PlatformAssembly=", ex.Message, StringComparison.Ordinal);
        CollectionAssert.AreEqual(
            new[]
            {
                LiveEnvironment.NamesQuery,
                "[?name=='NimBus__PlatformType'].{name:name, value:value}",
            },
            az.SettingsListQueries.ToList());
        Assert.DoesNotContain(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithoutAPlatformPackage_WhenPlatformTypeUsesMixedCase_Refuses()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
                ("NIMBUS__PLATFORMTYPE", "Acme.Contracts.AcmePlatform"),
                ("nimbus__platformassembly", "Acme.Contracts.dll"),
            ],
        };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.DeployAsync(Options, CancellationToken.None));

        Assert.Contains("Acme.Contracts.AcmePlatform", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Acme.Contracts.dll", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public async Task DeployingWithoutAPlatformPackage_WhenTypeIsAbsentOrBlankEvenWithAssemblySet_DeploysAndDeletesNothing(string? typeValue)
    {
        var settings = new List<(string Name, string Value)>
        {
            ("NimBus__PlatformAssembly", "Acme.Contracts.dll"),
        };
        if (typeValue is not null)
        {
            settings.Add(("NimBus__PlatformType", typeValue));
        }

        var az = new FakeAppDeploymentCli { Settings = settings };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        await service.DeployAsync(Options, CancellationToken.None);

        Assert.Contains(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.Contains("appsettings delete", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithoutAPlatformPackage_WhenPlatformTypeIsExplicitBuiltInCatalog_Refuses()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
                ("NimBus__PlatformType", "NimBus.PlatformConfiguration, NimBus"),
                ("NimBus__PlatformAssembly", "NimBus.dll"),
            ],
        };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.DeployAsync(Options, CancellationToken.None));

        Assert.Contains("NimBus.PlatformConfiguration, NimBus", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithoutAPlatformPackage_WhenSiteIsConfirmedAbsent_DeploysAndDeletesNothing()
    {
        var az = new FakeAppDeploymentCli { SiteExists = false };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        await service.DeployAsync(Options, CancellationToken.None);

        Assert.Contains(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.Contains("appsettings delete", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithoutAPlatformPackage_WhenMicrosoftWebProviderIsUnregistered_TreatsSiteAsAbsent()
    {
        var az = new FakeAppDeploymentCli { WebProviderUnregistered = true };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        await service.DeployAsync(Options, CancellationToken.None);

        Assert.Contains(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.Contains("appsettings delete", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithUseBuiltInCatalog_WhenOwnCatalogIsLive_QueriesNamesOnlyAndDeletesExactCatalogKeysOnly()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
                ("AzureAd__ClientSecret", "super-secret"),
                ("NimBus:PlatformType", "Ignored.ColonPlatform"),
                ("NimBus__PlatformType", "Acme.Contracts.AcmePlatform"),
                ("NimBus__PlatformAssembly", "Acme.Contracts.dll"),
            ],
        };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        var output = await CaptureConsoleOutAsync(() =>
            service.DeployAsync(Options with { UseBuiltInCatalog = true }, CancellationToken.None));

        Assert.Contains(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
        CollectionAssert.AreEqual(new[] { LiveEnvironment.NamesQuery }, az.SettingsListQueries.ToList());

        var deleteArgs = Assert.ContainsSingle(cmd => cmd is ["webapp", "config", "appsettings", "delete", ..], az.Commands);
        CollectionAssert.AreEqual(
            new[]
            {
                "webapp", "config", "appsettings", "delete",
                "--resource-group", DefaultResourceGroup,
                "--name", DefaultWebApp,
                "--setting-names", "NimBus__PlatformType", "NimBus__PlatformAssembly",
                "--output", "none",
            },
            deleteArgs.ToList());

        Assert.Contains("built-in catalog", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NimBus__PlatformType", output, StringComparison.Ordinal);
        Assert.Contains("NimBus__PlatformAssembly", output, StringComparison.Ordinal);
        Assert.DoesNotContain("AzureAd__ClientSecret", output, StringComparison.Ordinal);
        Assert.DoesNotContain("NimBus:PlatformType", output, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task DeployingWithUseBuiltInCatalog_DeletesMixedCaseAndDuplicateSpellingsFound()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
                ("AzureAd__ClientSecret", "super-secret"),
                ("NIMBUS__PLATFORMTYPE", "Acme.Contracts.AcmePlatform"),
                ("nimbus__platformtype", "Acme.Contracts.Other"),
                ("nimbus__PlatformAssembly", "Acme.Contracts.dll"),
            ],
        };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        var output = await CaptureConsoleOutAsync(() =>
            service.DeployAsync(Options with { UseBuiltInCatalog = true }, CancellationToken.None));

        var deleteArgs = Assert.ContainsSingle(cmd => cmd is ["webapp", "config", "appsettings", "delete", ..], az.Commands);
        CollectionAssert.AreEqual(
            new[]
            {
                "webapp", "config", "appsettings", "delete",
                "--resource-group", DefaultResourceGroup,
                "--name", DefaultWebApp,
                "--setting-names", "NIMBUS__PLATFORMTYPE", "nimbus__platformtype", "nimbus__PlatformAssembly",
                "--output", "none",
            },
            deleteArgs.ToList());
        Assert.Contains("NIMBUS__PLATFORMTYPE", output, StringComparison.Ordinal);
        Assert.Contains("nimbus__PlatformAssembly", output, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task DeployingWithUseBuiltInCatalog_WhenNoCustomSettingsPresent_DeploysWithoutCallingDelete()
    {
        var az = new FakeAppDeploymentCli();
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        var output = await CaptureConsoleOutAsync(() =>
            service.DeployAsync(Options with { UseBuiltInCatalog = true }, CancellationToken.None));

        Assert.Contains(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.Contains("appsettings delete", StringComparison.Ordinal), az.Calls);
        Assert.Contains("built-in catalog", output, StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    [DataRow("settings-duplicate-type", "more than one NimBus__PlatformType")]
    [DataRow("settings-duplicate-assembly", "more than one NimBus__PlatformAssembly")]
    [DataRow("settings-malformed", "unexpected answer")]
    [DataRow("settings-object", "unexpected answer")]
    [DataRow("settings-nameless", "unexpected answer")]
    [DataRow("settings-null", "unexpected answer")]
    [DataRow("settings-blank", "unexpected answer")]
    [DataRow("settings-control-char", "unexpected answer")]
    [DataRow("value-fail", "throttled, exit code 1")]
    [DataRow("value-null", "unexpected answer")]
    [DataRow("value-gone", "unexpected answer")]
    [DataRow("value-wrong-name", "unexpected answer")]
    [DataRow("value-duplicate-member", "unexpected answer")]
    public async Task DeployingWithoutAPlatformPackage_WhenSettingsReadIsMalformedOrAmbiguous_StopsWithUnreadableDiagnostic(string fault, string expectedDiagnostic)
    {
        // Blank values in the fixture ensure accepting malformed data would otherwise allow deployment.
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
                ("NimBus__PlatformType", string.Empty),
                ("NimBus__PlatformAssembly", string.Empty),
            ],
            Fault = fault,
        };
        var artifacts = new StubArtifacts();
        var service = new AppDeploymentService(az, artifacts, platformPackage: null);

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.DeployAsync(Options with { Target = AppDeploymentTarget.All }, CancellationToken.None));

        Assert.Contains($"Could not check whether '{DefaultWebApp}' uses a custom platform catalog", ex.Message, StringComparison.Ordinal);
        Assert.Contains(expectedDiagnostic, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Refusing to deploy", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was deployed by this command", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--platform-package", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--use-built-in-catalog", ex.Message, StringComparison.Ordinal);
        Assert.AreEqual(0, artifacts.CallCount);
        Assert.DoesNotContain(call => call.StartsWith("functionapp", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    [DataRow("site-fails", "exit code 1")]
    [DataRow("site-child-missing", "not found, exit code 1")]
    [DataRow("site-other-missing", "not found, exit code 1")]
    [DataRow("site-other-group-missing", "not found, exit code 1")]
    [DataRow("site-denied-in-a-misleading-scope", "permission denied, exit code 1")]
    [DataRow("site-missing-in-plain-text", "not found, exit code 1")]
    [DataRow("site-other-provider-unregistered", "exit code 1")]
    [DataRow("site-malformed", "unexpected answer for the WebApp")]
    [DataRow("site-other-id", "unexpected answer for the WebApp")]
    public async Task DeployingWithoutAPlatformPackage_OnlyConfirmedAbsencePasses_OtherSiteFailuresStop(string fault, string expectedDiagnostic)
    {
        var az = new FakeAppDeploymentCli { Fault = fault };
        var artifacts = new StubArtifacts();
        var service = new AppDeploymentService(az, artifacts, platformPackage: null);

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.DeployAsync(Options with { Target = AppDeploymentTarget.All }, CancellationToken.None));

        Assert.Contains($"Could not check whether '{DefaultWebApp}' uses a custom platform catalog", ex.Message, StringComparison.Ordinal);
        Assert.Contains(expectedDiagnostic, ex.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was deployed by this command", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--platform-package", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--use-built-in-catalog", ex.Message, StringComparison.Ordinal);
        Assert.AreEqual(0, artifacts.CallCount);
        Assert.DoesNotContain(call => call.StartsWith("functionapp", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithoutAPlatformPackage_WhenSettingsReadIsDenied_StopsAndDoesNotLeakStderrSecrets()
    {
        var az = new FakeAppDeploymentCli
        {
            Fault = "settings-denied",
            StandardError = "ERROR: (AuthorizationFailed) denied. AccountKey=made-up-secret-value",
        };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.DeployAsync(Options, CancellationToken.None));

        Assert.Contains($"Could not check whether '{DefaultWebApp}' uses a custom platform catalog", ex.Message, StringComparison.Ordinal);
        Assert.Contains("permission denied", ex.Message, StringComparison.Ordinal);
        Assert.Contains("exit code 1", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("made-up-secret-value", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithoutAPlatformPackage_UsesRecordedPostfixForCatalogCheck()
    {
        var az = new FakeAppDeploymentCli
        {
            ResourceGroupTagsJson = """{"nimbus-resource-name-postfix":"avk"}""",
            ExpectedWebAppName = "webapp-acme-test-management-avk",
            Settings = [("NimBus__PlatformType", "Acme.Contracts.AcmePlatform")],
        };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.DeployAsync(Options, CancellationToken.None));

        Assert.Contains("webapp-acme-test-management-avk", ex.Message, StringComparison.Ordinal);
        Assert.Contains(
            call => call.Contains("appsettings list", StringComparison.Ordinal)
                && call.Contains("--name webapp-acme-test-management-avk", StringComparison.Ordinal),
            az.Calls);
    }

    [TestMethod]
    public async Task DeployingResolverOnly_LeavesWebAppSettingsAlone()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings = [("NimBus__PlatformType", "Acme.Contracts.AcmePlatform")],
        };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        await service.DeployAsync(Options with { Target = AppDeploymentTarget.Resolver }, CancellationToken.None);

        Assert.DoesNotContain(call => call.Contains("appsettings", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingResolverOnlyWithUseBuiltInCatalog_IsRejectedBeforeAnyAzureCall()
    {
        var az = new FakeAppDeploymentCli();
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.DeployAsync(
                Options with { Target = AppDeploymentTarget.Resolver, UseBuiltInCatalog = true },
                CancellationToken.None));

        Assert.Contains("--use-built-in-catalog", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--only resolver", ex.Message, StringComparison.Ordinal);
        Assert.IsEmpty(az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithAPostfix_TargetsThePostfixedApps()
    {
        var az = new FakeAppDeploymentCli { ExpectedWebAppName = "webapp-acme-test-management-avk" };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        await service.DeployAsync(Options with { Target = AppDeploymentTarget.All, ResourceNamePostfix = "avk" }, CancellationToken.None);

        Assert.Contains(call => call.StartsWith("webapp deploy", StringComparison.Ordinal) && call.Contains("--name webapp-acme-test-management-avk", StringComparison.Ordinal), az.Calls);
        Assert.Contains(call => call.Contains("func-acme-test-resolver-avk", StringComparison.Ordinal), az.Calls);
        // The App Service plan was never postfixed.
        Assert.DoesNotContain(call => call.Contains("asp-acme-test-core-avk", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithALocalPlatformAssembly_BypassesCatalogGuardAndSetsPlatformAppSettings()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings = [("NimBus__PlatformType", "Acme.Contracts.AcmePlatform")],
        };
        var assemblyPath = typeof(PlatformAppSettingsTests).Assembly.Location;
        var platformPackage = PlatformPackage.FromAssembly(assemblyPath, nameof(PublicLoaderTestPlatform));
        var service = new AppDeploymentService(az, new StubArtifacts(createValidZip: true), platformPackage);

        await service.DeployAsync(Options, CancellationToken.None);

        Assert.DoesNotContain(call => call.Contains("appsettings list", StringComparison.Ordinal), az.Calls);
        var settingsCall = Assert.ContainsSingle(call => call.Contains("appsettings", StringComparison.Ordinal), az.Calls);
        Assert.Contains("set", settingsCall, StringComparison.Ordinal);
        Assert.Contains($"NimBus__PlatformType={typeof(PublicLoaderTestPlatform).FullName}", settingsCall, StringComparison.Ordinal);
        Assert.Contains($"NimBus__PlatformAssembly={Path.GetFileName(assemblyPath)}", settingsCall, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task SetupPreBootstrapGuard_ExistingGroupWithOwnCatalog_RefusesBeforeProviderRegistration()
    {
        // Even when --create-resource-group is passed, an existing resource group must still be checked.
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
                ("NimBus__PlatformType", "Acme.Contracts.AcmePlatform"),
                ("NimBus__PlatformAssembly", "Acme.Contracts.dll"),
            ],
        };

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(() => RunSetupPreflightAsync(az));

        Assert.Contains("Acme.Contracts.AcmePlatform", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Acme.Contracts.dll", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--assembly <PATH>", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was deployed by this command", ex.Message, StringComparison.Ordinal);
        Assert.AreEqual("account show", az.Calls[0]);
        Assert.DoesNotContain(call => call.StartsWith("provider ", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.StartsWith("group exists", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task SetupPreBootstrapGuard_RunsOnceBeforeProvidersAndAppStepDoesNotReadAgain()
    {
        var az = new FakeAppDeploymentCli();

        var prechecked = await RunSetupPreflightAsync(az);

        Assert.IsNotNull(prechecked);
        Assert.AreEqual(DefaultWebApp, prechecked.WebAppName);
        Assert.IsEmpty(prechecked.SettingsToDelete);

        // Exact order: login -> group show -> appsettings list -> provider list.
        var loginIndex = az.Calls.FindIndex(c => c == "account show");
        var settingsIndex = az.Calls.FindIndex(c => c.Contains("appsettings list", StringComparison.Ordinal));
        var providerIndex = az.Calls.FindIndex(c => c.StartsWith("provider list", StringComparison.Ordinal));
        Assert.IsTrue(loginIndex >= 0 && loginIndex < settingsIndex && settingsIndex < providerIndex, "Guard must run after login and before provider registration.");

        // Simulate a transient failure later: the app step receives options built by SetupCommand
        // and reuses the prechecked result without reading again.
        az.Fault = "settings-denied";
        var appOptions = SetupCommand.BuildAppDeploymentOptions(
            "acme", "test", DefaultResourceGroup, configuration: null, dnsWait: null, resourceNamePostfix: null, useBuiltInCatalog: false, prechecked);
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);
        await service.DeployAsync(appOptions with { Target = AppDeploymentTarget.WebApp }, CancellationToken.None);

        Assert.AreEqual(1, az.Calls.Count(c => c.Contains("appsettings list", StringComparison.Ordinal)));
        Assert.Contains(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.Contains("appsettings delete", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task SetupPreBootstrapGuard_WithUseBuiltInCatalog_DiscoversBeforeProvidersAndAppStepDeletesWithoutReReading()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
                ("AzureAd__ClientSecret", "super-secret"),
                ("NIMBUS__PLATFORMTYPE", "Acme.Contracts.AcmePlatform"),
                ("nimbus__platformassembly", "Acme.Contracts.dll"),
            ],
        };

        var prechecked = await RunSetupPreflightAsync(az, useBuiltInCatalog: true);

        Assert.IsNotNull(prechecked);
        CollectionAssert.AreEqual(new[] { "NIMBUS__PLATFORMTYPE", "nimbus__platformassembly" }, prechecked.SettingsToDelete.ToList());
        var settingsIndex = az.Calls.FindIndex(c => c.Contains("appsettings list", StringComparison.Ordinal));
        var providerIndex = az.Calls.FindIndex(c => c.StartsWith("provider list", StringComparison.Ordinal));
        Assert.IsTrue(settingsIndex > 0 && settingsIndex < providerIndex, "Reset discovery must run before provider registration.");
        CollectionAssert.AreEqual(new[] { LiveEnvironment.NamesQuery }, az.SettingsListQueries.ToList());

        // App step receives options built by SetupCommand, reuses discovered spellings, and never reads again.
        az.Fault = "settings-denied";
        var appOptions = SetupCommand.BuildAppDeploymentOptions(
            "acme", "test", DefaultResourceGroup, configuration: null, dnsWait: null, resourceNamePostfix: null, useBuiltInCatalog: true, prechecked);
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);
        await service.DeployAsync(appOptions with { Target = AppDeploymentTarget.WebApp }, CancellationToken.None);

        Assert.AreEqual(1, az.Calls.Count(c => c.Contains("appsettings list", StringComparison.Ordinal)));
        var deleteArgs = Assert.ContainsSingle(cmd => cmd is ["webapp", "config", "appsettings", "delete", ..], az.Commands);
        CollectionAssert.AreEqual(
            new[]
            {
                "webapp", "config", "appsettings", "delete",
                "--resource-group", DefaultResourceGroup,
                "--name", DefaultWebApp,
                "--setting-names", "NIMBUS__PLATFORMTYPE", "nimbus__platformassembly",
                "--output", "none",
            },
            deleteArgs.ToList());
    }

    [TestMethod]
    public async Task SetupPreBootstrapGuard_WithUseBuiltInCatalog_WhenDiscoveryFails_StopsBeforeProviderRegistration()
    {
        var az = new FakeAppDeploymentCli { Fault = "settings-denied" };

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(() => RunSetupPreflightAsync(az, useBuiltInCatalog: true));

        Assert.Contains("Could not read the platform catalog settings", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was deployed by this command", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(call => call.StartsWith("provider ", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    [DataRow("package")]
    [DataRow("assembly")]
    public async Task SetupPreBootstrapGuard_WithSuppliedCatalog_BypassesGuardBeforeAndDuringAppStep(string source)
    {
        var az = new FakeAppDeploymentCli
        {
            Settings = [("NimBus__PlatformType", "Acme.Contracts.AcmePlatform")],
        };

        var assemblyPath = typeof(PlatformAppSettingsTests).Assembly.Location;
        var cacheRoot = Path.Combine(Path.GetTempPath(), "NimBusTests", $"pkg-{Guid.NewGuid():N}");
        try
        {
            PlatformPackage platformPackage;
            if (source == "package")
            {
                var nupkg = PlatformPackageTests.BuildPackage("net10.0", assemblyPath);
                using var http = new HttpClient(new PlatformPackageTests.StubHandler(nupkg));
                platformPackage = await PlatformPackage.ResolveAsync(
                    http,
                    "Acme.Contracts@1.4.0",
                    "https://feed.example",
                    nameof(PublicLoaderTestPlatform),
                    CancellationToken.None,
                    cacheRoot);
            }
            else
            {
                platformPackage = PlatformPackage.FromAssembly(assemblyPath, nameof(PublicLoaderTestPlatform));
            }

            var prechecked = await RunSetupPreflightAsync(az, hasCustomCatalog: platformPackage is not null);

            Assert.IsNull(prechecked);
            Assert.DoesNotContain(call => call.Contains("appsettings list", StringComparison.Ordinal), az.Calls);
            Assert.Contains(call => call.StartsWith("provider list", StringComparison.Ordinal), az.Calls);

            var appOptions = SetupCommand.BuildAppDeploymentOptions(
                "acme", "test", DefaultResourceGroup, configuration: null, dnsWait: null, resourceNamePostfix: null, useBuiltInCatalog: false, prechecked);
            var service = new AppDeploymentService(az, new StubArtifacts(createValidZip: true), platformPackage);
            await service.DeployAsync(appOptions with { Target = AppDeploymentTarget.WebApp }, CancellationToken.None);

            Assert.DoesNotContain(call => call.Contains("appsettings list", StringComparison.Ordinal), az.Calls);
            var setCall = Assert.ContainsSingle(call => call.Contains("appsettings set", StringComparison.Ordinal), az.Calls);
            Assert.Contains($"NimBus__PlatformType={typeof(PublicLoaderTestPlatform).FullName}", setCall, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(cacheRoot))
            {
                try { Directory.Delete(cacheRoot, recursive: true); } catch (IOException) { /* best effort */ }
            }
        }
    }

    [TestMethod]
    [DataRow("group-missing-arm")]
    [DataRow("group-missing-plain")]
    [DataRow("group-missing-json")]
    public async Task SetupPreBootstrapGuard_ConfirmedMissingResourceGroup_ProceedsToProviderRegistration(string fault)
    {
        var az = new FakeAppDeploymentCli { Fault = fault };

        var prechecked = await RunSetupPreflightAsync(az);

        Assert.IsNotNull(prechecked);
        Assert.AreEqual(DefaultWebApp, prechecked.WebAppName);
        Assert.IsEmpty(prechecked.SettingsToDelete);
        Assert.Contains(call => call.StartsWith("provider list", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    [DataRow("group-denied")]
    [DataRow("group-other-missing")]
    [DataRow("group-malformed")]
    public async Task SetupPreBootstrapGuard_DeniedOrAmbiguousGroupLookup_StopsBeforeProviderRegistration(string fault)
    {
        var az = new FakeAppDeploymentCli
        {
            Fault = fault,
            StandardError = fault == "group-denied"
                ? "ERROR: (AuthorizationFailed) denied. AccountKey=hidden-secret"
                : null,
        };

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(() => RunSetupPreflightAsync(az));

        Assert.Contains($"Could not read resource group '{DefaultResourceGroup}'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was deployed by this command", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--platform-package", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--assembly", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--use-built-in-catalog", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden-secret", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(call => call.StartsWith("provider ", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task SetupPreBootstrapGuard_UsesRecordedPostfix()
    {
        var az = new FakeAppDeploymentCli
        {
            ResourceGroupTagsJson = """{"nimbus-resource-name-postfix":"avk"}""",
            ExpectedWebAppName = "webapp-acme-test-management-avk",
            Settings = [("NimBus__PlatformType", "Acme.Contracts.AcmePlatform")],
        };

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(() => RunSetupPreflightAsync(az));

        Assert.Contains("webapp-acme-test-management-avk", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(call => call.StartsWith("provider ", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    [DataRow("deploy apps --solution-id acme --environment dev --resource-group rg-acme-dev --platform-package Acme@1.0.0 --use-built-in-catalog")]
    [DataRow("deploy apps --solution-id acme --environment dev --resource-group rg-acme-dev --only resolver --use-built-in-catalog")]
    [DataRow("setup --solution-id acme --environment dev --resource-group rg-acme-dev --platform-package Acme@1.0.0 --use-built-in-catalog")]
    [DataRow("setup --solution-id acme --environment dev --resource-group rg-acme-dev --assembly fake.dll --use-built-in-catalog")]
    public async Task Commands_RejectUseBuiltInCatalogWithConflictingOptions(string commandLine)
    {
        using var app = CliApplicationFactory.Create();
        app.Out = TextWriter.Null;
        app.Error = TextWriter.Null;

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(() => app.ExecuteAsync(commandLine.Split(' ')));

        Assert.Contains("--use-built-in-catalog", ex.Message, StringComparison.Ordinal);
    }

    private static Task<PrecheckedPlatformCatalog?> RunSetupPreflightAsync(
        IAzureCliRunner az,
        bool hasCustomCatalog = false,
        bool useBuiltInCatalog = false,
        string? resourceNamePostfix = null) =>
        SetupCommand.EnsureCatalogAndProvidersAsync(
            az,
            solutionId: "acme",
            environment: "test",
            resourceGroupName: DefaultResourceGroup,
            resourceNamePostfix: resourceNamePostfix,
            hasCustomCatalog: hasCustomCatalog,
            useBuiltInCatalog: useBuiltInCatalog,
            storageProvider: StorageProviderChoice.Cosmos,
            usesStarterNetwork: false,
            explicitResolverPlan: null,
            CancellationToken.None);

    private static async Task<string> CaptureConsoleOutAsync(Func<Task> action)
    {
        var original = Console.Out;
        using var writer = new StringWriter();
        Console.SetOut(writer);
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            Console.SetOut(original);
        }

        return writer.ToString();
    }

    private sealed class StubArtifacts : IDeploymentArtifactSource
    {
        private readonly string _zip;

        public StubArtifacts(bool createValidZip = false)
        {
            _zip = createValidZip ? CreateValidZipFile() : CreateEmptyFile();
        }

        public int CallCount { get; private set; }

        public Task<string> GetResolverZipAsync(CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_zip);
        }

        public Task<string> GetWebAppZipAsync(CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_zip);
        }

        public Task<string?> GetVersionAsync(CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<string?>("9.9.9");
        }

        private static string CreateEmptyFile()
        {
            var path = Path.Combine(Path.GetTempPath(), "NimBusTests", $"{Guid.NewGuid():N}.zip");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, Array.Empty<byte>());
            return path;
        }

        private static string CreateValidZipFile()
        {
            var path = Path.Combine(Path.GetTempPath(), "NimBusTests", $"{Guid.NewGuid():N}.zip");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            using var entry = new StreamWriter(archive.CreateEntry("NimBus.WebApp.dll").Open());
            entry.Write("placeholder");
            return path;
        }
    }

    private sealed class FakeAppDeploymentCli : IAzureCliRunner
    {
        public List<string> Calls { get; } = new();

        public List<IReadOnlyList<string>> Commands { get; } = new();

        public IEnumerable<string> SettingsListQueries =>
            Commands
                .Where(c => c is ["webapp", "config", "appsettings", "list", ..])
                .Select(c => c[Array.IndexOf(c.ToArray(), "--query") + 1]);

        public bool SiteExists { get; set; } = true;

        public bool WebProviderUnregistered { get; set; }

        public string ExpectedWebAppName { get; set; } = DefaultWebApp;

        public string ResourceGroupTagsJson { get; set; } = "null";

        public List<(string Name, string Value)> Settings { get; set; } = new();

        public string? Fault { get; set; }

        public string? StandardError { get; set; }

        public Task EnsureLoggedInAsync(CancellationToken cancellationToken)
        {
            Record(["account", "show"]);
            return Task.CompletedTask;
        }

        public Task EnsureExtensionAsync(string extensionName, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task EnsureSuccessAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, string failureMessage)
        {
            Record(arguments);
            return Task.CompletedTask;
        }

        public Task EnsureSuccessAsync(IReadOnlyList<string> arguments, string? workingDirectory, CancellationToken cancellationToken, string failureMessage)
        {
            Record(arguments);
            return Task.CompletedTask;
        }

        public Task<string> CaptureValueAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, string failureMessage)
        {
            Record(arguments);
            // Plan tier lookup: anything that is not Flex keeps the deployment path simple.
            return Task.FromResult("Basic");
        }

        public Task<JsonDocument> CaptureJsonAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, string failureMessage)
        {
            Record(arguments);
            if (arguments.Contains("group", StringComparer.Ordinal))
            {
                return Task.FromResult(JsonDocument.Parse(
                    $$"""{"id":"/subscriptions/0/resourceGroups/{{DefaultResourceGroup}}","tags":{{ResourceGroupTagsJson}}}"""));
            }

            return Task.FromResult(JsonDocument.Parse("""{"azure-cli":"2.99.0"}"""));
        }

        public Task<ProcessResult> TryRunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Record(arguments);

            if (arguments is ["group", "show", ..])
            {
                var queryIndex = Array.IndexOf(arguments.ToArray(), "--query");
                if (queryIndex >= 0 && arguments[queryIndex + 1] == "tags")
                {
                    return Task.FromResult(new ProcessResult(0, ResourceGroupTagsJson, string.Empty));
                }

                return Task.FromResult(HandleGroupShow());
            }

            if (arguments is ["provider", "list", ..])
            {
                var registered = JsonSerializer.Serialize(
                    DoctorService.RequiredProvidersFor(StorageProviderChoice.Cosmos).Select(ns => new { ns, state = "Registered" }));
                return Task.FromResult(new ProcessResult(0, registered, string.Empty));
            }

            if (arguments is ["webapp", "config", "appsettings", "list", ..])
            {
                return Task.FromResult(HandleAppSettingsList(arguments));
            }

            if (arguments is ["rest", "--method", "get", ..])
            {
                return Task.FromResult(HandleSiteGet());
            }

            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }

        private void Record(IReadOnlyList<string> arguments)
        {
            var copy = arguments.ToArray();
            Commands.Add(copy);
            Calls.Add(string.Join(' ', copy));
        }

        private ProcessResult HandleGroupShow() => Fault switch
        {
            "group-missing-arm" => new ProcessResult(1, string.Empty, $"ERROR: (ResourceGroupNotFound) Resource group '{DefaultResourceGroup}' could not be found.\nCode: ResourceGroupNotFound\nMessage: Resource group '{DefaultResourceGroup}' could not be found."),
            "group-missing-plain" => new ProcessResult(1, string.Empty, $"ERROR: Resource group '{DefaultResourceGroup}' could not be found."),
            "group-missing-json" => new ProcessResult(1, string.Empty, RestError("Not Found", "ResourceGroupNotFound", $"Resource group '{DefaultResourceGroup}' could not be found.")),
            "group-other-missing" => new ProcessResult(1, string.Empty, $"ERROR: (ResourceGroupNotFound) Resource group '{DefaultResourceGroup}-other' could not be found."),
            "group-denied" => new ProcessResult(1, string.Empty, StandardError ?? "ERROR: (AuthorizationFailed) denied"),
            "group-malformed" => new ProcessResult(0, "WARNING: not json", string.Empty),
            _ => new ProcessResult(
                0,
                $$"""{"id":"/subscriptions/0/resourceGroups/{{DefaultResourceGroup}}","location":"westeurope","tags":{{ResourceGroupTagsJson}}}""",
                string.Empty),
        };

        private ProcessResult HandleAppSettingsList(IReadOnlyList<string> arguments)
        {
            var queryIndex = Array.IndexOf(arguments.ToArray(), "--query");
            var query = queryIndex >= 0 ? arguments[queryIndex + 1] : string.Empty;

            if (query == LiveEnvironment.NamesQuery)
            {
                if (!SiteExists || WebProviderUnregistered || Fault?.StartsWith("site-", StringComparison.Ordinal) == true)
                {
                    return new ProcessResult(1, string.Empty, "ERROR: (ResourceNotFound) site lookup failed");
                }

                if (Fault == "settings-denied")
                {
                    return new ProcessResult(1, string.Empty, StandardError ?? "ERROR: (AuthorizationFailed) denied");
                }

                return Fault switch
                {
                    "settings-duplicate-type" => new ProcessResult(0, """["NimBus__PlatformType","NIMBUS__PLATFORMTYPE"]""", string.Empty),
                    "settings-duplicate-assembly" => new ProcessResult(0, """["NimBus__PlatformType","NimBus__PlatformAssembly","NIMBUS__PLATFORMASSEMBLY"]""", string.Empty),
                    "settings-malformed" => new ProcessResult(0, "WARNING: not json", string.Empty),
                    "settings-object" => new ProcessResult(0, "{}", string.Empty),
                    "settings-nameless" => new ProcessResult(0, """[null]""", string.Empty),
                    "settings-null" => new ProcessResult(0, """["Other",null]""", string.Empty),
                    "settings-blank" => new ProcessResult(0, """["Other"," "]""", string.Empty),
                    "settings-control-char" => new ProcessResult(0, """["Other","Bad\u0007Name"]""", string.Empty),
                    _ => new ProcessResult(0, JsonSerializer.Serialize(Settings.Select(s => s.Name)), string.Empty),
                };
            }

            // Filtered value query: include valid blank JSON alongside exit code 1 so removing the
            // Succeeded check would parse blank values and wrongly allow deployment.
            if (Fault == "value-fail")
            {
                return new ProcessResult(
                    1,
                    """[{"name":"NimBus__PlatformType","value":""},{"name":"NimBus__PlatformAssembly","value":""}]""",
                    "ERROR: (TooManyRequests) throttled");
            }

            return Fault switch
            {
                "value-null" => new ProcessResult(0, """[{"name":"NimBus__PlatformType","value":null},{"name":"NimBus__PlatformAssembly","value":""}]""", string.Empty),
                "value-gone" => new ProcessResult(0, "[]", string.Empty),
                "value-wrong-name" => new ProcessResult(0, """[{"name":"Other","value":""},{"name":"NimBus__PlatformAssembly","value":""}]""", string.Empty),
                "value-duplicate-member" => new ProcessResult(0, """[{"name":"NimBus__PlatformType","value":"","value":""},{"name":"NimBus__PlatformAssembly","value":""}]""", string.Empty),
                _ => new ProcessResult(
                    0,
                    JsonSerializer.Serialize(
                        Settings
                            .Where(s => query.Contains($"name=='{s.Name}'", StringComparison.Ordinal))
                            .Select(s => new { name = s.Name, value = s.Value })),
                    string.Empty),
            };
        }

        private ProcessResult HandleSiteGet()
        {
            var site = $"Microsoft.Web/sites/{ExpectedWebAppName}";
            if (WebProviderUnregistered)
            {
                return new ProcessResult(
                    1,
                    string.Empty,
                    RestError(
                        "Conflict",
                        "MissingSubscriptionRegistration",
                        "The subscription is not registered to use namespace 'Microsoft.Web'. See https://aka.ms/rps-not-found."));
            }

            if (!SiteExists)
            {
                return new ProcessResult(
                    1,
                    string.Empty,
                    RestError(
                        "Not Found",
                        "ResourceNotFound",
                        $"The Resource '{site}' under resource group '{DefaultResourceGroup}' was not found."));
            }

            return Fault switch
            {
                "site-fails" => new ProcessResult(1, string.Empty, "ERROR: simulated failure"),
                "site-child-missing" => new ProcessResult(1, string.Empty, RestError("Not Found", "ResourceNotFound", $"The Resource '{site}/config/web' under resource group '{DefaultResourceGroup}' was not found.")),
                "site-other-missing" => new ProcessResult(1, string.Empty, RestError("Not Found", "ResourceNotFound", $"The Resource '{site}2' under resource group '{DefaultResourceGroup}' was not found.")),
                "site-other-group-missing" => new ProcessResult(1, string.Empty, RestError("Not Found", "ResourceNotFound", $"The Resource '{site}' under resource group '{DefaultResourceGroup}2' was not found.")),
                "site-denied-in-a-misleading-scope" => new ProcessResult(1, string.Empty, RestError("Forbidden", "AuthorizationFailed", $"No access: The Resource '{site}' under resource group '{DefaultResourceGroup}' was not found.")),
                "site-missing-in-plain-text" => new ProcessResult(1, string.Empty, $"ERROR: (ResourceNotFound) The Resource '{site}' under resource group '{DefaultResourceGroup}' was not found."),
                "site-other-provider-unregistered" => new ProcessResult(1, string.Empty, RestError("Conflict", "MissingSubscriptionRegistration", "The subscription is not registered to use namespace 'Microsoft.ServiceBus'.")),
                "site-malformed" => new ProcessResult(0, "WARNING: not json", string.Empty),
                "site-other-id" => new ProcessResult(0, $$"""{"id":"/subscriptions/0/resourceGroups/{{DefaultResourceGroup}}/providers/Microsoft.Web/sites/other-site"}""", string.Empty),
                _ => new ProcessResult(0, $$"""{"id":"/subscriptions/0/resourceGroups/{{DefaultResourceGroup}}/providers/{{site}}"}""", string.Empty),
            };
        }

        private static string RestError(string reason, string code, string message) =>
            $"ERROR: {reason}({JsonSerializer.Serialize(new { error = new { code, message } })})";
    }
}
