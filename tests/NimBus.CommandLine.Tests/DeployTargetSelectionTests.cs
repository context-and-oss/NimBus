#pragma warning disable CA1707, CA2007
using NimBus.CommandLine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public class DeployTargetSelectionTests
{
    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void ParseOnlyOption_DefaultsToAllForAbsentValue(string? value)
    {
        Assert.AreEqual(AppDeploymentTarget.All, DeployTargetSelection.ParseOnlyOption(value));
    }

    [TestMethod]
    [DataRow("resolver", nameof(AppDeploymentTarget.Resolver))]
    [DataRow("Resolver", nameof(AppDeploymentTarget.Resolver))]
    [DataRow("webapp", nameof(AppDeploymentTarget.WebApp))]
    [DataRow("WebApp", nameof(AppDeploymentTarget.WebApp))]
    [DataRow("web-app", nameof(AppDeploymentTarget.WebApp))]
    [DataRow("all", nameof(AppDeploymentTarget.All))]
    public void ParseOnlyOption_ParsesKnownValues(string value, string expectedName)
    {
        var expected = Enum.Parse<AppDeploymentTarget>(expectedName);
        Assert.AreEqual(expected, DeployTargetSelection.ParseOnlyOption(value));
    }

    [TestMethod]
    public void ParseOnlyOption_ThrowsOnUnknownValue()
    {
        Assert.ThrowsExactly<CommandException>(() => DeployTargetSelection.ParseOnlyOption("frontend"));
    }
}
