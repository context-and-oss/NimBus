#pragma warning disable CA1707, CA2007
using NimBus.CommandLine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public sealed class CommandContextTests
{
    private string _tempRoot = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "NimBusTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "deploy", "bicep"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "src", "NimBus.Resolver"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "src", "NimBus.WebApp"));
        File.WriteAllText(Path.Combine(_tempRoot, "README.md"), "# Test");
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void Create_SetsRepositoryRoot()
    {
        var context = CommandContext.Create(_tempRoot);
        Assert.AreEqual(Path.GetFullPath(_tempRoot), context.RepositoryRoot);
    }

    [TestMethod]
    public void DeployDirectory_IsUnderRepoRoot()
    {
        var context = CommandContext.Create(_tempRoot);
        Assert.AreEqual(Path.Combine(Path.GetFullPath(_tempRoot), "deploy"), context.DeployDirectory);
    }

    [TestMethod]
    public void SourceDirectory_IsUnderRepoRoot()
    {
        var context = CommandContext.Create(_tempRoot);
        Assert.AreEqual(Path.Combine(Path.GetFullPath(_tempRoot), "src"), context.SourceDirectory);
    }

    [TestMethod]
    public void CoreBicepPath_PointsToDeployBicep()
    {
        var context = CommandContext.Create(_tempRoot);
        Assert.EndsWith("deploy.core.bicep", context.CoreBicepPath, StringComparison.Ordinal);
        Assert.StartsWith(context.DeployDirectory, context.CoreBicepPath, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ProjectPaths_PointToSourceDirectory()
    {
        var context = CommandContext.Create(_tempRoot);
        Assert.StartsWith(context.SourceDirectory, context.ResolverProjectPath, StringComparison.Ordinal);
        Assert.StartsWith(context.SourceDirectory, context.WebAppProjectPath, StringComparison.Ordinal);
        Assert.EndsWith(".csproj", context.ResolverProjectPath, StringComparison.Ordinal);
        Assert.EndsWith(".csproj", context.WebAppProjectPath, StringComparison.Ordinal);
    }
}
