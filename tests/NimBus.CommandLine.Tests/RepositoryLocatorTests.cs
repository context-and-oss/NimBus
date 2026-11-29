#pragma warning disable CA1707, CA2007
using NimBus.CommandLine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public sealed class RepositoryLocatorTests
{
    private string _tempRoot = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "NimBusTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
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
    public void Resolve_AcceptsExplicitPathWhenValid()
    {
        SetupRepoStructure(_tempRoot);

        var result = RepositoryLocator.Resolve(_tempRoot);

        Assert.AreEqual(Path.GetFullPath(_tempRoot), result);
    }

    [TestMethod]
    public void Resolve_ThrowsWhenExplicitPathIsNotRepoRoot()
    {
        // No deploy/ or src/ directories
        var exception = Assert.ThrowsExactly<CommandException>(() => RepositoryLocator.Resolve(_tempRoot));
        Assert.Contains("does not look like", exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Resolve_ThrowsWhenNullAndCurrentDirectoryIsNotRepoRoot()
    {
        var saved = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = _tempRoot;
            Assert.ThrowsExactly<CommandException>(() => RepositoryLocator.Resolve(null));
        }
        finally
        {
            Environment.CurrentDirectory = saved;
        }
    }

    [TestMethod]
    public void Resolve_FindsRepoRootFromChildDirectory()
    {
        SetupRepoStructure(_tempRoot);
        var childDir = Path.Combine(_tempRoot, "src", "SomeProject");
        Directory.CreateDirectory(childDir);

        var saved = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = childDir;
            var result = RepositoryLocator.Resolve(null);
            Assert.AreEqual(Path.GetFullPath(_tempRoot), result);
        }
        finally
        {
            Environment.CurrentDirectory = saved;
        }
    }

    private static void SetupRepoStructure(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "deploy"));
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "README.md"), "# Test");
    }
}
