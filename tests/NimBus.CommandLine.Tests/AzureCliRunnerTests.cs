#pragma warning disable CA1707, CA2007
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public sealed class AzureCliRunnerTests
{
    [TestMethod]
    public void ResolveProcessCommand_UsesPlatformAppropriateAzExecutable()
    {
        var arguments = new[] { "--only-show-errors", "account", "show" };

        var (fileName, resolvedArguments) = AzureCliRunner.ResolveProcessCommand(arguments);

        if (OperatingSystem.IsWindows())
        {
            Assert.AreEqual("cmd.exe", fileName);
            Assert.AreSequenceEqual(new[] { "/d", "/c", "az.cmd --only-show-errors account show" }, resolvedArguments);
            return;
        }

        Assert.AreEqual("az", fileName);
        Assert.AreSequenceEqual(arguments, resolvedArguments);
    }

    [TestMethod]
    public void ResolveProcessCommand_QuotesWindowsArgumentsThatNeedIt()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var arguments = new[] { "--template-file", @"C:\git\Nim Bus\deploy\main.bicep" };

        var (_, resolvedArguments) = AzureCliRunner.ResolveProcessCommand(arguments);

        Assert.AreSequenceEqual(new[] { "/d", "/c", "az.cmd --template-file \"C:\\git\\Nim Bus\\deploy\\main.bicep\"" }, resolvedArguments);
    }
}
