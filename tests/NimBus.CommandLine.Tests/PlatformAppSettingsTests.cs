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
        var az = new FakeAppDeploymentCli();
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        await service.DeployAsync(Options, CancellationToken.None);

        Assert.Contains(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.Contains("appsettings delete", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.Contains("appsettings set", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithoutAPlatformPackage_WhenOwnCatalogIsLive_RefusesAndDeploysNothing()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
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

        Assert.AreEqual(0, artifacts.CallCount, "No artifact should be downloaded or built on refusal.");
        Assert.DoesNotContain(call => call.Contains("--query tags", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.StartsWith("appservice plan", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.StartsWith("functionapp", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.Contains("appsettings delete", StringComparison.Ordinal), az.Calls);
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
    public async Task DeployingWithUseBuiltInCatalog_WhenOwnCatalogIsLive_DeploysClearsSettingsAndLogsIt()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
                ("NimBus__PlatformType", "Acme.Contracts.AcmePlatform"),
                ("NimBus__PlatformAssembly", "Acme.Contracts.dll"),
                ("AzureAd__ClientSecret", "super-secret"),
            ],
        };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        var output = await CaptureConsoleOutAsync(() =>
            service.DeployAsync(Options with { UseBuiltInCatalog = true }, CancellationToken.None));

        Assert.Contains(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
        var deleteCall = Assert.ContainsSingle(call => call.Contains("appsettings delete", StringComparison.Ordinal), az.Calls);
        Assert.Contains("NimBus__PlatformType", deleteCall, StringComparison.Ordinal);
        Assert.Contains("NimBus__PlatformAssembly", deleteCall, StringComparison.Ordinal);
        // Reset discovers spellings by name only and never queries setting values.
        Assert.DoesNotContain(call => call.Contains("[?name==", StringComparison.Ordinal), az.Calls);
        Assert.Contains("built-in catalog", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NimBus__PlatformType", output, StringComparison.Ordinal);
        Assert.Contains("NimBus__PlatformAssembly", output, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task DeployingWithUseBuiltInCatalog_DeletesMixedCaseAndDuplicateSpellingsFound()
    {
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
                ("NIMBUS__PLATFORMTYPE", "Acme.Contracts.AcmePlatform"),
                ("nimbus__platformtype", "Acme.Contracts.Other"),
                ("nimbus__PlatformAssembly", "Acme.Contracts.dll"),
            ],
        };
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        var output = await CaptureConsoleOutAsync(() =>
            service.DeployAsync(Options with { UseBuiltInCatalog = true }, CancellationToken.None));

        var deleteCall = Assert.ContainsSingle(call => call.Contains("appsettings delete", StringComparison.Ordinal), az.Calls);
        Assert.Contains("NIMBUS__PLATFORMTYPE", deleteCall, StringComparison.Ordinal);
        Assert.Contains("nimbus__platformtype", deleteCall, StringComparison.Ordinal);
        Assert.Contains("nimbus__PlatformAssembly", deleteCall, StringComparison.Ordinal);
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
    [DataRow("settings-duplicate-type")]
    [DataRow("settings-duplicate-assembly")]
    [DataRow("settings-malformed")]
    [DataRow("settings-object")]
    [DataRow("settings-nameless")]
    [DataRow("settings-null")]
    [DataRow("settings-blank")]
    [DataRow("settings-control-char")]
    [DataRow("value-fail")]
    [DataRow("value-null")]
    [DataRow("value-gone")]
    [DataRow("value-wrong-name")]
    [DataRow("value-duplicate-member")]
    public async Task DeployingWithoutAPlatformPackage_WhenSettingsReadIsMalformedOrAmbiguous_StopsBeforeDeploying(string fault)
    {
        var az = new FakeAppDeploymentCli
        {
            Settings =
            [
                ("NimBus__PlatformType", "Acme.Contracts.AcmePlatform"),
                ("NimBus__PlatformAssembly", "Acme.Contracts.dll"),
            ],
            Fault = fault,
        };
        var artifacts = new StubArtifacts();
        var service = new AppDeploymentService(az, artifacts, platformPackage: null);

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.DeployAsync(Options with { Target = AppDeploymentTarget.All }, CancellationToken.None));

        Assert.Contains("Nothing was deployed by this command", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--platform-package", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--use-built-in-catalog", ex.Message, StringComparison.Ordinal);
        Assert.AreEqual(0, artifacts.CallCount);
        Assert.DoesNotContain(call => call.StartsWith("functionapp", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.StartsWith("webapp deploy", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    [DataRow("site-fails")]
    [DataRow("site-child-missing")]
    [DataRow("site-other-missing")]
    [DataRow("site-other-group-missing")]
    [DataRow("site-denied-in-a-misleading-scope")]
    [DataRow("site-missing-in-plain-text")]
    [DataRow("site-other-provider-unregistered")]
    [DataRow("site-malformed")]
    [DataRow("site-other-id")]
    public async Task DeployingWithoutAPlatformPackage_OnlyConfirmedAbsencePasses_OtherSiteFailuresStop(string fault)
    {
        var az = new FakeAppDeploymentCli { Fault = fault };
        var artifacts = new StubArtifacts();
        var service = new AppDeploymentService(az, artifacts, platformPackage: null);

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.DeployAsync(Options with { Target = AppDeploymentTarget.All }, CancellationToken.None));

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

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            SetupCommand.EnsureCatalogAndProvidersAsync(
                az,
                solutionId: "acme",
                environment: "test",
                resourceGroupName: DefaultResourceGroup,
                resourceNamePostfix: null,
                hasCustomCatalog: false,
                useBuiltInCatalog: false,
                storageProvider: StorageProviderChoice.Cosmos,
                usesStarterNetwork: false,
                explicitResolverPlan: null,
                CancellationToken.None));

        Assert.Contains("Acme.Contracts.AcmePlatform", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Acme.Contracts.dll", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--assembly <PATH>", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was deployed by this command", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(call => call.StartsWith("provider ", StringComparison.Ordinal), az.Calls);
        Assert.DoesNotContain(call => call.StartsWith("group exists", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    [DataRow("group-missing-arm")]
    [DataRow("group-missing-plain")]
    [DataRow("group-missing-json")]
    public async Task SetupPreBootstrapGuard_ConfirmedMissingResourceGroup_ProceedsToProviderRegistration(string fault)
    {
        var az = new FakeAppDeploymentCli { Fault = fault };

        await SetupCommand.EnsureCatalogAndProvidersAsync(
            az,
            solutionId: "acme",
            environment: "test",
            resourceGroupName: DefaultResourceGroup,
            resourceNamePostfix: null,
            hasCustomCatalog: false,
            useBuiltInCatalog: false,
            storageProvider: StorageProviderChoice.Cosmos,
            usesStarterNetwork: false,
            explicitResolverPlan: null,
            CancellationToken.None);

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

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            SetupCommand.EnsureCatalogAndProvidersAsync(
                az,
                solutionId: "acme",
                environment: "test",
                resourceGroupName: DefaultResourceGroup,
                resourceNamePostfix: null,
                hasCustomCatalog: false,
                useBuiltInCatalog: false,
                storageProvider: StorageProviderChoice.Cosmos,
                usesStarterNetwork: false,
                explicitResolverPlan: null,
                CancellationToken.None));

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

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            SetupCommand.EnsureCatalogAndProvidersAsync(
                az,
                solutionId: "acme",
                environment: "test",
                resourceGroupName: DefaultResourceGroup,
                resourceNamePostfix: null,
                hasCustomCatalog: false,
                useBuiltInCatalog: false,
                storageProvider: StorageProviderChoice.Cosmos,
                usesStarterNetwork: false,
                explicitResolverPlan: null,
                CancellationToken.None));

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

        public bool SiteExists { get; set; } = true;

        public bool WebProviderUnregistered { get; set; }

        public string ExpectedWebAppName { get; set; } = DefaultWebApp;

        public string ResourceGroupTagsJson { get; set; } = "null";

        public List<(string Name, string Value)> Settings { get; set; } = new();

        public string? Fault { get; set; }

        public string? StandardError { get; set; }

        public Task EnsureLoggedInAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task EnsureExtensionAsync(string extensionName, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task EnsureSuccessAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, string failureMessage)
        {
            Calls.Add(string.Join(' ', arguments));
            return Task.CompletedTask;
        }

        public Task EnsureSuccessAsync(IReadOnlyList<string> arguments, string? workingDirectory, CancellationToken cancellationToken, string failureMessage)
        {
            Calls.Add(string.Join(' ', arguments));
            return Task.CompletedTask;
        }

        public Task<string> CaptureValueAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, string failureMessage)
        {
            Calls.Add(string.Join(' ', arguments));
            // Plan tier lookup: anything that is not Flex keeps the deployment path simple.
            return Task.FromResult("Basic");
        }

        public Task<JsonDocument> CaptureJsonAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, string failureMessage)
        {
            Calls.Add(string.Join(' ', arguments));
            if (arguments.Contains("group", StringComparer.Ordinal))
            {
                return Task.FromResult(JsonDocument.Parse(
                    $$"""{"id":"/subscriptions/0/resourceGroups/{{DefaultResourceGroup}}","tags":{{ResourceGroupTagsJson}}}"""));
            }

            return Task.FromResult(JsonDocument.Parse("""{"azure-cli":"2.99.0"}"""));
        }

        public Task<ProcessResult> TryRunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Calls.Add(string.Join(' ', arguments));

            if (arguments is ["group", "show", ..])
            {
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

            // Filtered value query
            if (Fault == "value-fail")
            {
                return new ProcessResult(1, string.Empty, "ERROR: (TooManyRequests) throttled");
            }

            return Fault switch
            {
                "value-null" => new ProcessResult(0, """[{"name":"NimBus__PlatformType","value":null},{"name":"NimBus__PlatformAssembly","value":"Acme.Contracts.dll"}]""", string.Empty),
                "value-gone" => new ProcessResult(0, "[]", string.Empty),
                "value-wrong-name" => new ProcessResult(0, """[{"name":"Other","value":"x"},{"name":"NimBus__PlatformAssembly","value":"Acme.Contracts.dll"}]""", string.Empty),
                "value-duplicate-member" => new ProcessResult(0, """[{"name":"NimBus__PlatformType","value":"a","value":"b"},{"name":"NimBus__PlatformAssembly","value":"Acme.Contracts.dll"}]""", string.Empty),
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
