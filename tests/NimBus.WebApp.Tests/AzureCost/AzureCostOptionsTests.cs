#pragma warning disable CA1707, CA2007
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.WebApp.Services.AzureCost;

namespace NimBus.WebApp.Tests.AzureCost;

[TestClass]
public class AzureCostOptionsTests
{
    [TestMethod]
    public void Defaults_AreDisabledWith6HourTtlAndActualCost()
    {
        var opts = new AzureCostOptions();

        Assert.IsFalse(opts.Enabled);
        Assert.AreEqual(6, opts.EffectiveCacheTtlHours);
        Assert.AreEqual(AzureCostOptions.ActualCostType, opts.EffectiveCostType);
        Assert.IsFalse(opts.HasInvalidCostType);
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(-5, 1)]
    [DataRow(1, 1)]
    [DataRow(6, 6)]
    [DataRow(24, 24)]
    [DataRow(100, 24)]
    public void EffectiveCacheTtlHours_ClampsToAllowedRange(int configured, int expected)
    {
        var opts = new AzureCostOptions { CacheTtlHours = configured };
        Assert.AreEqual(expected, opts.EffectiveCacheTtlHours);
    }

    [TestMethod]
    [DataRow("ActualCost", "ActualCost", false)]
    [DataRow("amortizedcost", "AmortizedCost", false)]
    [DataRow("  AmortizedCost ", "AmortizedCost", false)]
    [DataRow("BogusCost", "ActualCost", true)]
    [DataRow("", "ActualCost", false)]
    public void EffectiveCostType_NormalizesAndFlagsInvalid(string input, string expected, bool invalid)
    {
        var opts = new AzureCostOptions { CostType = input };
        Assert.AreEqual(expected, opts.EffectiveCostType);
        Assert.AreEqual(invalid, opts.HasInvalidCostType);
    }

    [TestMethod]
    public void TryGetValidatedScope_AcceptsValidGuidAndResourceGroup()
    {
        var opts = new AzureCostOptions
        {
            Enabled = true,
            SubscriptionId = " 11111111-2222-3333-4444-555555555555 ",
            ResourceGroupName = " rg-nimbus_prod.(1) ",
        };

        var valid = opts.TryGetValidatedScope(out var subId, out var rgName, out var error);

        Assert.IsTrue(valid);
        Assert.AreEqual("11111111-2222-3333-4444-555555555555", subId);
        Assert.AreEqual("rg-nimbus_prod.(1)", rgName);
        Assert.IsNull(error);
    }

    [TestMethod]
    [DataRow("", "rg-nimbus")]
    [DataRow("not-a-guid", "rg-nimbus")]
    [DataRow("11111111222233334444555555555555", "rg-nimbus")] // unhyphenated rejected by "D"
    [DataRow("11111111-2222-3333-4444-555555555555", "")]
    [DataRow("11111111-2222-3333-4444-555555555555", "../other")]
    [DataRow("11111111-2222-3333-4444-555555555555", "rg-nimbus.")]
    [DataRow("11111111-2222-3333-4444-555555555555", "rg/with/slash")]
    [DataRow("11111111-2222-3333-4444-555555555555", "rg with space")]
    public void TryGetValidatedScope_RejectsInvalidValues(string subId, string rgName)
    {
        var opts = new AzureCostOptions
        {
            Enabled = true,
            SubscriptionId = subId,
            ResourceGroupName = rgName,
        };

        var valid = opts.TryGetValidatedScope(out _, out _, out var error);

        Assert.IsFalse(valid);
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
    }
}
