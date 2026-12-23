#pragma warning disable CA1707, CA2007
using System.IO.Compression;
using System.Net;
using NimBus.CommandLine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Covers resolving a customer's event catalog from a NuGet feed (ADR-015) — the path that
/// lets a deployment provision their endpoints and show their platform in the management UI
/// without a NimBus clone or a build of their solution.
/// </summary>
[TestClass]
public sealed class PlatformPackageTests
{
    private readonly List<string> _tempDirectories = new();

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var directory in _tempDirectories.Where(Directory.Exists))
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { /* best effort */ }
        }
    }

    [TestMethod]
    [DataRow("Acme.Contracts@1.4.0", "Acme.Contracts", "1.4.0")]
    [DataRow(" Acme.Contracts @ 1.4.0-rc.1 ", "Acme.Contracts", "1.4.0-rc.1")]
    public void ParseReference_SplitsIdAndVersion(string reference, string expectedId, string expectedVersion)
    {
        var (id, version) = PlatformPackage.ParseReference(reference);

        Assert.AreEqual(expectedId, id);
        Assert.AreEqual(expectedVersion, version);
    }

    // The catalog decides the Service Bus topology, so a floating version would let a
    // contracts release change routing without a reviewed change.
    [TestMethod]
    [DataRow("Acme.Contracts")]
    [DataRow("Acme.Contracts@")]
    [DataRow("@1.0.0")]
    [DataRow("Acme@1.0.0@extra")]
    public void ParseReference_RequiresAnExplicitVersion(string reference)
    {
        var exception = Assert.ThrowsExactly<CommandException>(() => PlatformPackage.ParseReference(reference));

        Assert.Contains("<PackageId>@<Version>", exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ResolveAsync_LoadsThePlatformFromThePackage()
    {
        // The test assembly exposes two platforms, so the type name disambiguates —
        // exactly what --platform is for.
        var package = BuildPackage("net10.0", typeof(PlatformPackageTests).Assembly.Location);

        var resolved = await PlatformPackage.ResolveAsync(
            new HttpClient(new StubHandler(package)),
            "Acme.Contracts@1.4.0",
            "https://feed.example",
            nameof(PublicLoaderTestPlatform),
            CancellationToken.None,
            NewCacheRoot());

        Assert.AreEqual("Acme.Contracts", resolved.PackageId);
        Assert.AreEqual("1.4.0", resolved.Version);
        Assert.Contains(nameof(PublicLoaderTestPlatform), resolved.PlatformTypeName, StringComparison.Ordinal);
        Assert.IsExactInstanceOfType<PublicLoaderTestPlatform>(resolved.CreateFactory()());
    }

    [TestMethod]
    public async Task ResolveAsync_PrefersNet10OverOlderTargetFrameworks()
    {
        var package = BuildPackage(
            "netstandard2.0",
            typeof(PlatformPackageTests).Assembly.Location,
            alsoUnder: "net10.0");

        var resolved = await PlatformPackage.ResolveAsync(
            new HttpClient(new StubHandler(package)),
            "Acme.Contracts@1.4.0",
            "https://feed.example",
            nameof(PublicLoaderTestPlatform),
            CancellationToken.None,
            NewCacheRoot());

        Assert.Contains($"net10.0{Path.DirectorySeparatorChar}", resolved.PrimaryAssemblyPath, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ResolveAsync_PackageWithoutAPlatform_ExplainsWhatIsRequired()
    {
        // A package that carries no IPlatform at all — the common mistake of pointing at
        // the wrong package in a solution.
        var package = BuildPackageWithoutAssemblies();

        var exception = await Assert.ThrowsExactlyAsync<CommandException>(() => PlatformPackage.ResolveAsync(
            new HttpClient(new StubHandler(package)),
            "Acme.Contracts@1.4.0",
            "https://feed.example",
            null,
            CancellationToken.None,
            NewCacheRoot()));

        Assert.Contains("lib/", exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ResolveAsync_MissingPackage_NamesTheFeedVariable()
    {
        var exception = await Assert.ThrowsExactlyAsync<CommandException>(() => PlatformPackage.ResolveAsync(
            new HttpClient(new StubHandler(HttpStatusCode.NotFound)),
            "Acme.Contracts@9.9.9",
            "https://feed.example",
            null,
            CancellationToken.None,
            NewCacheRoot()));

        Assert.Contains("Acme.Contracts", exception.Message, StringComparison.Ordinal);
        Assert.Contains(PlatformPackage.FeedEnvironmentVariable, exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void FromAssembly_LoadsLocalPlatformAssembly_ForTopologyAndWebAppStaging()
    {
        var assemblyPath = typeof(PlatformPackageTests).Assembly.Location;

        var package = PlatformPackage.FromAssembly(assemblyPath, nameof(PublicLoaderTestPlatform));

        Assert.AreEqual(Path.GetFullPath(assemblyPath), package.PrimaryAssemblyPath);
        Assert.AreEqual(1, package.AssemblyPaths.Count);
        Assert.AreEqual(typeof(PublicLoaderTestPlatform).FullName, package.PlatformTypeName);
        Assert.IsExactInstanceOfType<PublicLoaderTestPlatform>(package.CreateFactory()());
    }

    [TestMethod]
    public void FromAssembly_MissingFile_ThrowsCommandException()
    {
        var missing = Path.Combine(NewCacheRoot(), "DoesNotExist.Contracts.dll");

        var ex = Assert.ThrowsExactly<CommandException>(() => PlatformPackage.FromAssembly(missing));
        Assert.Contains("Platform assembly not found", ex.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void FromAssembly_AssemblyWithoutPlatformType_ThrowsCommandException()
    {
        // System.Text.Json has no IPlatform implementation.
        var nonPlatformAssembly = typeof(System.Text.Json.JsonDocument).Assembly.Location;

        var ex = Assert.ThrowsExactly<CommandException>(() => PlatformPackage.FromAssembly(nonPlatformAssembly));
        Assert.Contains("Could not load an IPlatform implementation", ex.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task SetupCommand_RejectsBothAssemblyAndPlatformPackage()
    {
        var app = CliApplicationFactory.Create();

        var ex = await Assert.ThrowsExactlyAsync<CommandException>(() => app.ExecuteAsync(
        [
            "setup",
            "--solution-id", "acme",
            "--environment", "dev",
            "--resource-group", "rg-acme-dev",
            "--assembly", typeof(PlatformPackageTests).Assembly.Location,
            "--platform-package", "Acme.Contracts@1.0.0",
        ]));

        Assert.Contains("--assembly and --platform-package cannot be combined", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Isolated cache per call — a shared one would let one test's package
    /// satisfy another's download and hide what is actually being resolved.</summary>
    private string NewCacheRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "NimBusTests", Guid.NewGuid().ToString("N"));
        _tempDirectories.Add(root);
        return root;
    }

    internal static byte[] BuildPackage(string targetFramework, string assemblyPath, string? alsoUnder = null)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            archive.CreateEntryFromFile(assemblyPath, $"lib/{targetFramework}/{Path.GetFileName(assemblyPath)}");
            if (alsoUnder is not null)
            {
                archive.CreateEntryFromFile(assemblyPath, $"lib/{alsoUnder}/{Path.GetFileName(assemblyPath)}");
            }

            using var nuspec = new StreamWriter(archive.CreateEntry("Acme.Contracts.nuspec").Open());
            nuspec.Write("<package />");
        }

        return buffer.ToArray();
    }

    private static byte[] BuildPackageWithoutAssemblies()
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var nuspec = new StreamWriter(archive.CreateEntry("Acme.Contracts.nuspec").Open());
            nuspec.Write("<package />");
        }

        return buffer.ToArray();
    }

    internal sealed class StubHandler : HttpMessageHandler
    {
        private readonly byte[]? _payload;
        private readonly HttpStatusCode _status;

        public StubHandler(byte[] payload)
        {
            _payload = payload;
            _status = HttpStatusCode.OK;
        }

        public StubHandler(HttpStatusCode status) => _status = status;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(_status);
            if (_payload is not null) response.Content = new ByteArrayContent(_payload);
            return Task.FromResult(response);
        }
    }
}
