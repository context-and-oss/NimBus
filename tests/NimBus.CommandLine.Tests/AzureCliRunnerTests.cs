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

    /// <summary>
    /// cmd.exe ends a command at a line break, so az would get the argument cut short and report
    /// something unrelated. The command line is plain text, so this runs on every platform.
    /// </summary>
    [TestMethod]
    [DataRow("\n")]
    [DataRow("\r\n")]
    [DataRow("\r")]
    public void BuildWindowsCommand_RefusesAnArgumentWithALineBreak(string lineBreak)
    {
        var arguments = new[]
        {
            "deployment", "group", "create", "--parameters", "environment=dev",
            "logAnalyticsSku={" + lineBreak + "  \"name\": \"sku-value-marker\"" + lineBreak + "}",
        };

        var error = Assert.ThrowsExactly<CommandException>(() => AzureCliRunner.BuildWindowsCommand(arguments));

        Assert.Contains("'logAnalyticsSku'", error.Message, StringComparison.Ordinal);
        Assert.Contains("line break", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sku-value-marker", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void BuildWindowsCommand_NamesAnOptionValueWithALineBreakByItsOption()
    {
        var arguments = new[] { "account", "show", "--query", "name\nid" };

        var error = Assert.ThrowsExactly<CommandException>(() => AzureCliRunner.BuildWindowsCommand(arguments));

        Assert.Contains("the value of '--query'", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void BuildWindowsCommand_PassesJsonOnOneLineThrough()
    {
        var arguments = new[] { "--parameters", "logAnalyticsSku={\"name\":\"PerGB2018\"}" };

        Assert.AreEqual(
            "az.cmd --parameters \"logAnalyticsSku={\"\"name\"\":\"\"PerGB2018\"\"}\"",
            AzureCliRunner.BuildWindowsCommand(arguments));
    }
}
