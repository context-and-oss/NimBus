#pragma warning disable CA1707, CA2007
using NimBus.CommandLine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public class ProcessResultTests
{
    [TestMethod]
    public void Succeeded_IsTrueWhenExitCodeIsZero()
    {
        var result = new ProcessResult(0, "output", "");
        Assert.IsTrue(result.Succeeded);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(-1)]
    [DataRow(255)]
    public void Succeeded_IsFalseWhenExitCodeIsNonZero(int exitCode)
    {
        var result = new ProcessResult(exitCode, "", "error");
        Assert.IsFalse(result.Succeeded);
    }
}
