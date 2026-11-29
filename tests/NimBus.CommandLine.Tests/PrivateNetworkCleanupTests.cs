#pragma warning disable CA1707, CA2007

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Leaving private mode (spec 034 §5.13): incremental deployments keep resources that drop
/// out of the template, so nb removes VNet integration and deletes the network resources it
/// owns, and nothing else, after public access is back.
/// </summary>
[TestClass]
public sealed class PrivateNetworkCleanupTests
{
    private const string Owner = "nimbus-dev";
    private const string PeSb = "/subscriptions/x/resourceGroups/rg-nimbus-dev/providers/Microsoft.Network/privateEndpoints/pe-sb-nimbus-dev-namespace";
    private const string PeWeb = "/subscriptions/x/resourceGroups/rg-nimbus-dev/providers/Microsoft.Network/privateEndpoints/pe-webapp-nimbus-dev-management-sites";

    [TestMethod]
    public async Task RunAsync_RemovesIntegrationThenEndpointsThenDnsInThatOrder()
    {
        var azureCli = OwnedNetwork(integrated: true);

        await Cleanup(azureCli).RunAsync("rg-nimbus-dev", Owner, Names(), PrivateDnsModeChoice.Create, CancellationToken.None);

        var webIntegration = IndexOf(azureCli, "webapp", "vnet-integration", "remove");
        var funcIntegration = IndexOf(azureCli, "functionapp", "vnet-integration", "remove");
        var endpointDelete = IndexOf(azureCli, "private-endpoint", "delete");
        var linkDelete = IndexOf(azureCli, "link", "delete");
        var zoneDelete = IndexOf(azureCli, "zone", "delete");

        foreach (var index in new[] { webIntegration, funcIntegration, endpointDelete, linkDelete, zoneDelete })
        {
            Assert.IsTrue(index >= 0);
        }
        Assert.IsTrue(webIntegration < endpointDelete && funcIntegration < endpointDelete);
        Assert.IsTrue(endpointDelete < linkDelete && linkDelete < zoneDelete);
    }

    [TestMethod]
    public async Task RunAsync_DeletesOnlyEndpointsCarryingTheOwnershipTag()
    {
        var azureCli = OwnedNetwork(integrated: false);

        await Cleanup(azureCli).RunAsync("rg-nimbus-dev", Owner, Names(), PrivateDnsModeChoice.Existing, CancellationToken.None);

        var list = Assert.ContainsSingle(c => c.Contains("private-endpoint") && c.Contains("list"), azureCli.Commands);
        Assert.Contains("[?tags.\"nimbus-deployment\"=='nimbus-dev'].id", list);

        var deletes = azureCli.Commands.Where(c => c.Contains("private-endpoint") && c.Contains("delete")).ToList();
        Assert.AreEqual(2, deletes.Count);
        Assert.Contains(c => c.Contains(PeSb), deletes);
        Assert.Contains(c => c.Contains(PeWeb), deletes);
    }

    /// <summary>
    /// Zones in 'existing' or 'external' mode belong to the customer: they live in other
    /// resource groups and carry no NimBus tag, so the owned-zone query cannot return them.
    /// </summary>
    [TestMethod]
    public async Task RunAsync_LooksForZonesOnlyInItsOwnResourceGroupByTag()
    {
        var azureCli = new RecordingAzureCliRunner();

        await Cleanup(azureCli).RunAsync("rg-nimbus-dev", Owner, Names(), PrivateDnsModeChoice.Existing, CancellationToken.None);

        var zoneList = Assert.ContainsSingle(c => c.Contains("zone") && c.Contains("list"), azureCli.Commands);
        Assert.Contains("rg-nimbus-dev", zoneList);
        Assert.Contains("[?tags.\"nimbus-deployment\"=='nimbus-dev'].name", zoneList);
        Assert.DoesNotContain(c => c.Contains("delete"), azureCli.Commands);
    }

    /// <summary>A completed switch to public no longer records the DNS mode; an interrupted cleanup still finds its zones.</summary>
    [TestMethod]
    public async Task RunAsync_FindsOwnedZonesWithoutARecordedDnsMode()
    {
        var azureCli = OwnedNetwork(integrated: false);

        await Cleanup(azureCli).RunAsync("rg-nimbus-dev", Owner, Names(), recordedDnsMode: null, CancellationToken.None);

        Assert.Contains(c => c.Contains("zone") && c.Contains("delete") && !c.Contains("link"), azureCli.Commands);
    }

    [TestMethod]
    public async Task RunAsync_KeepsAZoneThatStillHasOtherLinks()
    {
        var azureCli = OwnedNetwork(integrated: false, customerLinkRemains: true);

        await Cleanup(azureCli).RunAsync("rg-nimbus-dev", Owner, Names(), PrivateDnsModeChoice.Create, CancellationToken.None);

        Assert.Contains(c => c.Contains("link") && c.Contains("delete"), azureCli.Commands);
        Assert.DoesNotContain(c => c.Contains("zone") && c.Contains("delete") && !c.Contains("link"), azureCli.Commands);
    }

    [TestMethod]
    public async Task RunAsync_SkipsAppsThatAreNotIntegrated()
    {
        var azureCli = OwnedNetwork(integrated: false);

        await Cleanup(azureCli).RunAsync("rg-nimbus-dev", Owner, Names(), PrivateDnsModeChoice.Create, CancellationToken.None);

        Assert.DoesNotContain(c => c.Contains("vnet-integration") && c.Contains("remove"), azureCli.Commands);
    }

    /// <summary>
    /// A failed lookup is not "nothing there": skipping the VNet disconnect and then deleting
    /// the endpoints would break apps still routing privately.
    /// </summary>
    [TestMethod]
    [DataRow("vnet-integration")]
    [DataRow("private-endpoint")]
    [DataRow("zone")]
    public async Task RunAsync_StopsWhenALookupFails(string failingLookup)
    {
        var azureCli = OwnedNetwork(integrated: true);
        azureCli.FailWhen = arguments => arguments.Contains(failingLookup) && arguments.Contains("list");

        await Assert.ThrowsExactlyAsync<CommandException>(() =>
            Cleanup(azureCli).RunAsync("rg-nimbus-dev", Owner, Names(), PrivateDnsModeChoice.Create, CancellationToken.None));

        if (failingLookup == "vnet-integration")
        {
            Assert.DoesNotContain(c => c.Contains("delete") || c.Contains("remove"), azureCli.Commands);
        }

        Assert.DoesNotContain(c => c.Contains("zone") && c.Contains("delete"), azureCli.Commands);
    }

    [TestMethod]
    public async Task RunAsync_StopsOnAnAnswerThatIsNotAList()
    {
        var azureCli = new RecordingAzureCliRunner
        {
            Responder = arguments => arguments.Contains("vnet-integration") ? """{"unexpected":true}""" : null,
        };

        await Assert.ThrowsExactlyAsync<CommandException>(() =>
            Cleanup(azureCli).RunAsync("rg-nimbus-dev", Owner, Names(), PrivateDnsModeChoice.Create, CancellationToken.None));

        Assert.DoesNotContain(c => c.Contains("private-endpoint"), azureCli.Commands);
    }

    /// <summary>An interrupted cleanup continues on the next run; with nothing left it does nothing.</summary>
    [TestMethod]
    public async Task RunAsync_IsANoOpWhenNothingIsLeft()
    {
        var azureCli = new RecordingAzureCliRunner();

        await Cleanup(azureCli).RunAsync("rg-nimbus-dev", Owner, Names(), PrivateDnsModeChoice.Create, CancellationToken.None);

        Assert.DoesNotContain(c => c.Contains("delete") || c.Contains("remove"), azureCli.Commands);
    }

    private static PrivateNetworkCleanup Cleanup(RecordingAzureCliRunner azureCli) => new(azureCli);

    private static DeploymentNames Names() => NamingConventions.Build("nimbus", "dev");

    private static int IndexOf(RecordingAzureCliRunner azureCli, params string[] parts) =>
        azureCli.Commands.FindIndex(c => parts.All(part => c.Contains(part, StringComparer.Ordinal)));

    /// <summary>
    /// Two NimBus-owned endpoints and one NimBus-created zone with one NimBus link. With
    /// <paramref name="customerLinkRemains"/> the zone also carries a customer's link.
    /// </summary>
    private static RecordingAzureCliRunner OwnedNetwork(bool integrated, bool customerLinkRemains = false)
    {
        RecordingAzureCliRunner runner = null!;
        runner = new RecordingAzureCliRunner
        {
            Responder = arguments =>
            {
                if (arguments.Contains("vnet-integration") && arguments.Contains("list"))
                {
                    return integrated ? """[{"name":"snet"}]""" : "[]";
                }

                if (arguments.Contains("private-endpoint") && arguments.Contains("list"))
                {
                    return $$"""["{{PeSb}}","{{PeWeb}}"]""";
                }

                if (arguments.Contains("zone") && arguments.Contains("list"))
                {
                    return """["privatelink.servicebus.windows.net"]""";
                }

                if (arguments.Contains("link") && arguments.Contains("list"))
                {
                    var nimbusLinkDeleted = runner.Commands.Any(c => c.Contains("link") && c.Contains("delete"));
                    var remaining = new List<string>();
                    if (!nimbusLinkDeleted) remaining.Add("nimbus-abc");
                    var ownedOnly = arguments.Any(a => a.Contains("nimbus-deployment", StringComparison.Ordinal));
                    if (customerLinkRemains && !ownedOnly) remaining.Add("hub-link");
                    return System.Text.Json.JsonSerializer.Serialize(remaining);
                }

                return null;
            },
        };
        return runner;
    }
}
