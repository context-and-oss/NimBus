#pragma warning disable CA1707, CA2007
using NimBus.CommandLine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public class PlanSelectionTests
{
    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void ParseResolverPlanOption_ReturnsNullForAbsentValue(string? value)
    {
        Assert.IsNull(PlanSelection.ParseResolverPlanOption(value));
    }

    [TestMethod]
    [DataRow("ElasticPremium", false)]
    [DataRow("elastic-premium", false)]
    [DataRow("EP1", false)]
    [DataRow("premium", false)]
    [DataRow("FlexConsumption", true)]
    [DataRow("flex-consumption", true)]
    [DataRow("flex", true)]
    [DataRow("FC1", true)]
    public void ParseResolverPlanOption_ParsesKnownValues(string value, bool expectFlex)
    {
        var expected = expectFlex ? ResolverPlanChoice.FlexConsumption : ResolverPlanChoice.ElasticPremium;
        Assert.AreEqual(expected, PlanSelection.ParseResolverPlanOption(value));
    }

    [TestMethod]
    public void ParseResolverPlanOption_ThrowsOnUnknownValue()
    {
        Assert.ThrowsExactly<CommandException>(() => PlanSelection.ParseResolverPlanOption("consumption"));
    }

    [TestMethod]
    public void ResolveResolverPlan_DefaultsToFlexConsumptionWhenNothingExists()
    {
        Assert.AreEqual(ResolverPlanChoice.FlexConsumption, PlanSelection.ResolveResolverPlan(null, null));
        Assert.AreEqual(ResolverPlanChoice.FlexConsumption, PlanSelection.ResolveResolverPlan(null, string.Empty));
    }

    [TestMethod]
    [DataRow("ElasticPremium", false)]
    [DataRow("elasticpremium", false)]
    [DataRow("FlexConsumption", true)]
    public void ResolveResolverPlan_PinsExistingPlanWhenNoExplicitChoice(string existingTier, bool expectFlex)
    {
        var expected = expectFlex ? ResolverPlanChoice.FlexConsumption : ResolverPlanChoice.ElasticPremium;
        Assert.AreEqual(expected, PlanSelection.ResolveResolverPlan(null, existingTier));
    }

    [TestMethod]
    public void ResolveResolverPlan_ExplicitChoiceWinsWhenNothingExists()
    {
        Assert.AreEqual(ResolverPlanChoice.ElasticPremium, PlanSelection.ResolveResolverPlan(ResolverPlanChoice.ElasticPremium, null));
        Assert.AreEqual(ResolverPlanChoice.FlexConsumption, PlanSelection.ResolveResolverPlan(ResolverPlanChoice.FlexConsumption, null));
    }

    [TestMethod]
    public void ResolveResolverPlan_ExplicitChoiceMatchingExistingPlanSucceeds()
    {
        Assert.AreEqual(
            ResolverPlanChoice.ElasticPremium,
            PlanSelection.ResolveResolverPlan(ResolverPlanChoice.ElasticPremium, "ElasticPremium"));
    }

    [TestMethod]
    public void ResolveResolverPlan_ThrowsOnConflictWithExistingPlan()
    {
        var flexOnEp = Assert.ThrowsExactly<CommandException>(
            () => PlanSelection.ResolveResolverPlan(ResolverPlanChoice.FlexConsumption, "ElasticPremium"));
        Assert.Contains("Delete both the resolver Function App and the core App Service Plan", flexOnEp.Message, StringComparison.Ordinal);

        var epOnFlex = Assert.ThrowsExactly<CommandException>(
            () => PlanSelection.ResolveResolverPlan(ResolverPlanChoice.ElasticPremium, "FlexConsumption"));
        Assert.Contains("Delete both the resolver Function App and the core App Service Plan", epOnFlex.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ResolveResolverPlan_UnknownExistingTierFallsBackToDefault()
    {
        Assert.AreEqual(ResolverPlanChoice.FlexConsumption, PlanSelection.ResolveResolverPlan(null, "PremiumV3"));
    }

    [TestMethod]
    [DataRow("dev", "B1")]
    [DataRow("Dev", "B1")]
    [DataRow("development", "B1")]
    [DataRow("prod", "S1")]
    [DataRow("test", "S1")]
    [DataRow("staging", "S1")]
    public void ResolveManagementPlanSku_UsesEnvironmentDefaultWhenNothingExists(string environment, string expected)
    {
        Assert.AreEqual(expected, PlanSelection.ResolveManagementPlanSku(null, null, environment));
    }

    [TestMethod]
    [DataRow("dev")]
    [DataRow("prod")]
    public void ResolveManagementPlanSku_PinsExistingSkuWhenNoExplicitSku(string environment)
    {
        Assert.AreEqual("S1", PlanSelection.ResolveManagementPlanSku(null, "S1", environment));
    }

    [TestMethod]
    public void ResolveManagementPlanSku_ExplicitSkuWinsOverExistingAndDefault()
    {
        Assert.AreEqual("P1v3", PlanSelection.ResolveManagementPlanSku("P1v3", "S1", "dev"));
    }

    [TestMethod]
    [DataRow("B1", true)]
    [DataRow("S1", true)]
    [DataRow("P1v3", true)]
    [DataRow("F1", false)]
    [DataRow("f1", false)]
    [DataRow("D1", false)]
    public void SupportsAlwaysOn_RejectsFreeAndSharedTiers(string skuName, bool expected)
    {
        Assert.AreEqual(expected, PlanSelection.SupportsAlwaysOn(skuName));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void ParseResolverMaxSessionsOption_ReturnsNullForAbsentValue(string? value)
    {
        Assert.IsNull(PlanSelection.ParseResolverMaxSessionsOption(value));
    }

    [TestMethod]
    public void ParseResolverMaxSessionsOption_ParsesValueInRange()
    {
        Assert.AreEqual(16, PlanSelection.ParseResolverMaxSessionsOption("16"));
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("201")]
    [DataRow("abc")]
    public void ParseResolverMaxSessionsOption_ThrowsOutsideRange(string value)
    {
        var exception = Assert.ThrowsExactly<CommandException>(() => PlanSelection.ParseResolverMaxSessionsOption(value));
        Assert.Contains("--resolver-max-sessions", exception.Message, StringComparison.Ordinal);
        Assert.Contains("1 to 200", exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void ParseResolverMaxInstancesOption_ReturnsNullForAbsentValue(string? value)
    {
        Assert.IsNull(PlanSelection.ParseResolverMaxInstancesOption(value));
    }

    [TestMethod]
    [DataRow("0", 0)]
    [DataRow("3", 3)]
    public void ParseResolverMaxInstancesOption_ParsesNonNegativeIntegers(string value, int expected)
    {
        Assert.AreEqual(expected, PlanSelection.ParseResolverMaxInstancesOption(value));
    }

    [TestMethod]
    [DataRow("-1")]
    [DataRow("x")]
    public void ParseResolverMaxInstancesOption_ThrowsOnInvalidValue(string value)
    {
        var exception = Assert.ThrowsExactly<CommandException>(() => PlanSelection.ParseResolverMaxInstancesOption(value));
        Assert.Contains("--resolver-max-instances", exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ResolveResolverMaxInstances_ReturnsNullWhenNothingRequested()
    {
        Assert.IsNull(PlanSelection.ResolveResolverMaxInstances(null, ResolverPlanChoice.ElasticPremium));
        Assert.IsNull(PlanSelection.ResolveResolverMaxInstances(null, ResolverPlanChoice.FlexConsumption));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(10)]
    public void ResolveResolverMaxInstances_MapsElasticPremiumToFunctionAppScaleLimit(int requested)
    {
        Assert.AreEqual<(string ParameterName, int Value)?>(
            ("resolverMaxInstances", requested),
            PlanSelection.ResolveResolverMaxInstances(requested, ResolverPlanChoice.ElasticPremium));
    }

    [TestMethod]
    public void ResolveResolverMaxInstances_RejectsElasticPremiumAbovePlanMaximum()
    {
        var exception = Assert.ThrowsExactly<CommandException>(
            () => PlanSelection.ResolveResolverMaxInstances(11, ResolverPlanChoice.ElasticPremium));
        Assert.Contains("Elastic Premium allows 0 (no cap) to 10", exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(40)]
    [DataRow(1000)]
    public void ResolveResolverMaxInstances_MapsFlexConsumptionToMaximumInstanceCount(int requested)
    {
        Assert.AreEqual<(string ParameterName, int Value)?>(
            ("resolverFlexMaximumInstanceCount", requested),
            PlanSelection.ResolveResolverMaxInstances(requested, ResolverPlanChoice.FlexConsumption));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1001)]
    public void ResolveResolverMaxInstances_RejectsFlexConsumptionOutsidePlatformRange(int requested)
    {
        // Flex Consumption has no "0 = no cap" value; the platform accepts 1 to 1000.
        var exception = Assert.ThrowsExactly<CommandException>(
            () => PlanSelection.ResolveResolverMaxInstances(requested, ResolverPlanChoice.FlexConsumption));
        Assert.Contains("Flex Consumption requires 1 to 1000", exception.Message, StringComparison.Ordinal);
    }
}
