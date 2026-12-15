#pragma warning disable CA1707, CA2007
using System.IO.Compression;
using System.Text.Json;
using NimBus.CommandLine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// The WebApp resolves its <c>IPlatform</c> catalog from NimBus__PlatformType /
/// NimBus__PlatformAssembly, and throws on startup when the type is set but the assembly
/// is absent. Since the assembly travels inside the deployment zip, the settings and the
/// zip have to be written as one decision on every WebApp deployment.
/// </summary>
[TestClass]
public sealed class PlatformAppSettingsTests
{
    private static readonly AppDeploymentOptions Options = new(
        SolutionId: "acme",
        Environment: "test",
        ResourceGroupName: "rg-acme-test",
        Configuration: "Release",
        Target: AppDeploymentTarget.WebApp);

    [TestMethod]
    public async Task DeployingWithoutAPlatformPackage_ClearsStalePlatformSettings()
    {
        // `nb deploy apps --only webapp` after an earlier --platform-package run ships the
        // plain released zip: the customer's assembly is gone, so leaving the settings
        // behind would take the management site down on its next start.
        var az = new RecordingAzureCli();
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        await service.DeployAsync(Options, CancellationToken.None);

        var settingsCall = Assert.ContainsSingle(call => call.Contains("appsettings", StringComparison.Ordinal), az.Calls);
        Assert.Contains("delete", settingsCall, StringComparison.Ordinal);
        Assert.Contains("NimBus__PlatformType", settingsCall, StringComparison.Ordinal);
        Assert.Contains("NimBus__PlatformAssembly", settingsCall, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task DeployingResolverOnly_LeavesWebAppSettingsAlone()
    {
        var az = new RecordingAzureCli();
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        await service.DeployAsync(Options with { Target = AppDeploymentTarget.Resolver }, CancellationToken.None);

        Assert.DoesNotContain(call => call.Contains("appsettings", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithAPostfix_TargetsThePostfixedApps()
    {
        var az = new RecordingAzureCli();
        var service = new AppDeploymentService(az, new StubArtifacts(), platformPackage: null);

        await service.DeployAsync(Options with { Target = AppDeploymentTarget.All, ResourceNamePostfix = "avk" }, CancellationToken.None);

        Assert.Contains(call => call.StartsWith("webapp deploy", StringComparison.Ordinal) && call.Contains("--name webapp-acme-test-management-avk", StringComparison.Ordinal), az.Calls);
        Assert.Contains(call => call.Contains("func-acme-test-resolver-avk", StringComparison.Ordinal), az.Calls);
        // The App Service plan was never postfixed.
        Assert.DoesNotContain(call => call.Contains("asp-acme-test-core-avk", StringComparison.Ordinal), az.Calls);
    }

    [TestMethod]
    public async Task DeployingWithALocalPlatformAssembly_StagesAssemblyAndSetsPlatformAppSettings()
    {
        var az = new RecordingAzureCli();
        var assemblyPath = typeof(PlatformAppSettingsTests).Assembly.Location;
        var platformPackage = PlatformPackage.FromAssembly(assemblyPath, nameof(PublicLoaderTestPlatform));
        var service = new AppDeploymentService(az, new StubArtifacts(createValidZip: true), platformPackage);

        await service.DeployAsync(Options, CancellationToken.None);

        var settingsCall = Assert.ContainsSingle(call => call.Contains("appsettings", StringComparison.Ordinal), az.Calls);
        Assert.Contains("set", settingsCall, StringComparison.Ordinal);
        Assert.Contains($"NimBus__PlatformType={typeof(PublicLoaderTestPlatform).FullName}", settingsCall, StringComparison.Ordinal);
        Assert.Contains($"NimBus__PlatformAssembly={Path.GetFileName(assemblyPath)}", settingsCall, StringComparison.Ordinal);
    }

    private sealed class StubArtifacts : IDeploymentArtifactSource
    {
        private readonly string _zip;

        public StubArtifacts(bool createValidZip = false)
        {
            _zip = createValidZip ? CreateValidZipFile() : CreateEmptyFile();
        }

        public Task<string> GetResolverZipAsync(CancellationToken cancellationToken) => Task.FromResult(_zip);

        public Task<string> GetWebAppZipAsync(CancellationToken cancellationToken) => Task.FromResult(_zip);

        public Task<string?> GetVersionAsync(CancellationToken cancellationToken) => Task.FromResult<string?>("9.9.9");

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

    private sealed class RecordingAzureCli : IAzureCliRunner
    {
        public List<string> Calls { get; } = new();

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
            // The resource group read that resolves the recorded names: nothing recorded.
            if (arguments.Contains("group"))
            {
                return Task.FromResult(JsonDocument.Parse("""{"id":"/subscriptions/0/resourceGroups/rg-acme-test","tags":null}"""));
            }

            // `az version`: old enough to be irrelevant, new enough to clear the Flex gate.
            return Task.FromResult(JsonDocument.Parse("""{"azure-cli":"2.99.0"}"""));
        }

        public Task<ProcessResult> TryRunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Calls.Add(string.Join(' ', arguments));
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
    }
}
