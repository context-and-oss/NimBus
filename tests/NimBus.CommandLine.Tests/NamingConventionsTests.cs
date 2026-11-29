#pragma warning disable CA1707, CA2007
using NimBus.CommandLine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public class NamingConventionsTests
{
    [TestMethod]
    [DataRow("MyApp", "myapp")]
    [DataRow("  MyApp  ", "myapp")]
    [DataRow("My-App_123", "myapp123")]
    [DataRow("ABC", "abc")]
    [DataRow("123", "123")]
    public void NormalizePart_ReturnsLowercaseAlphanumeric(string input, string expected)
    {
        var result = NamingConventions.NormalizePart(input);
        Assert.AreEqual(expected, result);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow(null)]
    public void NormalizePart_ThrowsOnEmptyOrWhitespace(string? input)
    {
        Assert.ThrowsExactly<CommandException>(() => NamingConventions.NormalizePart(input!));
    }

    [TestMethod]
    public void NormalizePart_ThrowsWhenNoAlphanumericCharactersRemain()
    {
        Assert.ThrowsExactly<CommandException>(() => NamingConventions.NormalizePart("---"));
    }

    [TestMethod]
    public void Build_ProducesCorrectDeploymentNames()
    {
        var names = NamingConventions.Build("NimBus", "Dev");

        Assert.AreEqual("nimbus", names.SolutionId);
        Assert.AreEqual("dev", names.Environment);
        Assert.AreEqual("sb-nimbus-dev", names.ServiceBusNamespace);
        Assert.AreEqual("ai-nimbus-dev-global-tracelog", names.AppInsightsName);
        Assert.AreEqual("cosmos-nimbus-dev", names.CosmosAccountName);
        Assert.AreEqual("func-nimbus-dev-resolver", names.ResolverFunctionAppName);
        Assert.AreEqual("webapp-nimbus-dev-management", names.WebAppName);
    }

    [TestMethod]
    public void Build_NormalizesInputsBeforeBuildingNames()
    {
        var names = NamingConventions.Build("My-Solution", "Prod-01");

        Assert.AreEqual("mysolution", names.SolutionId);
        Assert.AreEqual("prod01", names.Environment);
        Assert.AreEqual("sb-mysolution-prod01", names.ServiceBusNamespace);
    }
}
