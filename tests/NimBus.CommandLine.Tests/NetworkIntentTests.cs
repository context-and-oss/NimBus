#pragma warning disable CA1707, CA2007

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// The recorded network setup (spec 034 §5.13): stored as resource-group tags, merged with
/// the command line setting by setting, and guarding transitions between network states.
/// </summary>
[TestClass]
public sealed class NetworkIntentTests
{
    private const string Vnet = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-net/providers/Microsoft.Network/virtualNetworks/vnet-nimbus";
    private const string PeSubnet = Vnet + "/subnets/snet-private-endpoints";
    private const string ResolverSubnet = Vnet + "/subnets/snet-resolver";
    private const string WebAppSubnet = Vnet + "/subnets/snet-management";
    private const string DnsScope = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-hub-dns";

    private static readonly NetworkOptions Transition = new(
        Mode: NetworkModeChoice.Private,
        AllowPublicAccess: true,
        PrivateEndpointSubnetId: PeSubnet,
        ResolverSubnetId: ResolverSubnet,
        WebAppSubnetId: WebAppSubnet,
        DnsMode: PrivateDnsModeChoice.Existing,
        DnsZoneScope: DnsScope,
        MonitorPrivateLink: MonitorPrivateLinkChoice.None);

    [TestMethod]
    public void Tags_RoundTripTheFullSetup()
    {
        var tags = NetworkIntent.ToTags(Transition, "sb-nimbus-dev-premium");

        Assert.AreEqual("private-transition", tags[NetworkIntent.ModeTag]);

        var stored = NetworkIntent.FromTags(tags);
        Assert.IsNotNull(stored);
        Assert.AreEqual(NetworkState.PrivateTransition, stored.State);
        Assert.AreEqual(Transition, stored.Network with { DnsLinkVnetIds = null });
        Assert.AreEqual("sb-nimbus-dev-premium", stored.ServiceBusNamespaceName);
    }

    [TestMethod]
    public void Tags_StoreEachLinkedVnetSeparately()
    {
        var network = Transition with
        {
            DnsMode = PrivateDnsModeChoice.Create,
            DnsZoneScope = null,
            DnsLinkVnetIds = new[] { Vnet, Vnet + "-hub" },
        };

        var tags = NetworkIntent.ToTags(network, serviceBusNamespaceName: null);

        Assert.AreEqual(Vnet, tags["nimbus-network-dns-link-vnet-1"]);
        Assert.AreEqual(Vnet + "-hub", tags["nimbus-network-dns-link-vnet-2"]);
        Assert.AreSequenceEqual(new[] { Vnet, Vnet + "-hub" }, NetworkIntent.FromTags(tags)!.Network.DnsLinkVnetIds);
    }

    [TestMethod]
    public void Tags_PublicModeStoresOnlyTheMode()
    {
        var tags = NetworkIntent.ToTags(new NetworkOptions(Mode: NetworkModeChoice.Public), serviceBusNamespaceName: null);

        Assert.AreSequenceEqual(new Dictionary<string, string> { [NetworkIntent.ModeTag] = "public" }, tags, SequenceOrder.InAnyOrder);
        Assert.AreEqual(NetworkState.Public, NetworkIntent.FromTags(tags)!.State);
    }

    [TestMethod]
    public void Tags_RejectValuesLongerThanAzureAllows()
    {
        var longSubnet = Vnet + "/subnets/" + new string('a', 200);

        var error = Assert.ThrowsExactly<CommandException>(() =>
            NetworkIntent.ToTags(Transition with { ResolverSubnetId = longSubnet }, serviceBusNamespaceName: null));

        Assert.Contains("256", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void FromTags_IgnoresUnrelatedTagsAndAbsentSetups()
    {
        Assert.IsNull(NetworkIntent.FromTags(new Dictionary<string, string> { ["costCenter"] = "42" }));
    }

    [TestMethod]
    public void Merge_ReproducesTheStoredSetupWhenNothingIsGiven()
    {
        var stored = NetworkIntent.FromTags(NetworkIntent.ToTags(Transition, "sb-premium"));

        var (network, namespaceName) = NetworkIntent.Merge(NetworkOptions.None, explicitNamespaceName: null, stored);

        Assert.AreEqual(NetworkModeChoice.Private, network.Mode);
        Assert.IsTrue(network.AllowPublicAccess);
        Assert.AreEqual(PeSubnet, network.PrivateEndpointSubnetId);
        Assert.AreEqual("sb-premium", namespaceName);
    }

    /// <summary>Pass 2: `--network-mode private` alone locks the deployment with the stored subnets.</summary>
    [TestMethod]
    public void Merge_ExplicitPrivateModeWithoutTheFlagEndsTheTransition()
    {
        var stored = NetworkIntent.FromTags(NetworkIntent.ToTags(Transition, null));

        var (network, _) = NetworkIntent.Merge(new NetworkOptions(Mode: NetworkModeChoice.Private), null, stored);

        Assert.IsFalse(network.AllowPublicAccess);
        Assert.AreEqual(ResolverSubnet, network.ResolverSubnetId);
        Assert.AreEqual(PrivateDnsModeChoice.Existing, network.DnsMode);
    }

    [TestMethod]
    public void Merge_ExplicitSettingsWinOneByOne()
    {
        var stored = NetworkIntent.FromTags(NetworkIntent.ToTags(Transition, null));
        var otherSubnet = Vnet + "/subnets/snet-resolver-2";

        var (network, _) = NetworkIntent.Merge(new NetworkOptions(ResolverSubnetId: otherSubnet), null, stored);

        Assert.AreEqual(otherSubnet, network.ResolverSubnetId);
        Assert.AreEqual(WebAppSubnet, network.WebAppSubnetId);
        Assert.IsTrue(network.AllowPublicAccess);
    }

    [TestMethod]
    public void Merge_ExplicitPublicModeDropsTheStoredNetwork()
    {
        var stored = NetworkIntent.FromTags(NetworkIntent.ToTags(Transition, "sb-premium"));

        var (network, namespaceName) = NetworkIntent.Merge(new NetworkOptions(Mode: NetworkModeChoice.Public), null, stored);

        Assert.AreEqual(new NetworkOptions(Mode: NetworkModeChoice.Public), network);
        Assert.AreEqual("sb-premium", namespaceName);
    }

    [TestMethod]
    public void Merge_WithoutAStoredSetupKeepsTheCommandLine()
    {
        var (network, namespaceName) = NetworkIntent.Merge(Transition, "sb-x-premium", stored: null);

        Assert.AreEqual(Transition, network);
        Assert.AreEqual("sb-x-premium", namespaceName);
    }

    [TestMethod]
    [DataRow(null, "Public")]
    [DataRow("Enabled", "Public")]
    [DataRow("Disabled", "Private")]
    public void CurrentState_WithoutTagsFollowsTheNamespace(string? publicNetworkAccess, string expected)
    {
        var existing = publicNetworkAccess is null ? null : new ExistingServiceBus("Premium", 1, publicNetworkAccess);

        Assert.AreEqual(Enum.Parse<NetworkState>(expected), NetworkIntent.CurrentState(stored: null, existing));
    }

    [TestMethod]
    public void CurrentState_PrefersTheStoredState()
    {
        var stored = NetworkIntent.FromTags(NetworkIntent.ToTags(Transition, null));

        Assert.AreEqual(NetworkState.PrivateTransition, NetworkIntent.CurrentState(stored, new ExistingServiceBus("Premium", 1, "Enabled")));
    }

    [TestMethod]
    public void TargetState_DistinguishesTransitionFromPrivate()
    {
        Assert.AreEqual(NetworkState.Public, NetworkIntent.TargetState(NetworkModeChoice.Public, allowPublicAccess: false));
        Assert.AreEqual(NetworkState.PrivateTransition, NetworkIntent.TargetState(NetworkModeChoice.Private, allowPublicAccess: true));
        Assert.AreEqual(NetworkState.Private, NetworkIntent.TargetState(NetworkModeChoice.Private, allowPublicAccess: false));
    }

    /// <summary>
    /// A direct public → private switch locks the data services before the apps join the
    /// VNet, so an existing deployment must go through the transition or accept downtime.
    /// </summary>
    [TestMethod]
    public void ValidateTransition_RefusesADirectSwitchOnAnExistingDeployment()
    {
        var error = Assert.ThrowsExactly<CommandException>(() =>
            NetworkIntent.ValidateTransition(NetworkState.Public, NetworkState.Private, deploymentExists: true, skipTransition: false));

        Assert.Contains("--allow-public-access", error.Message, StringComparison.Ordinal);
        Assert.Contains("--skip-transition", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ValidateTransition_AllowsEveryOtherPath()
    {
        NetworkIntent.ValidateTransition(NetworkState.Public, NetworkState.Private, deploymentExists: false, skipTransition: false);
        NetworkIntent.ValidateTransition(NetworkState.Public, NetworkState.Private, deploymentExists: true, skipTransition: true);
        NetworkIntent.ValidateTransition(NetworkState.Public, NetworkState.PrivateTransition, deploymentExists: true, skipTransition: false);
        NetworkIntent.ValidateTransition(NetworkState.PrivateTransition, NetworkState.Private, deploymentExists: true, skipTransition: false);
        NetworkIntent.ValidateTransition(NetworkState.Private, NetworkState.Public, deploymentExists: true, skipTransition: false);
    }

    [TestMethod]
    public void TagChanges_DeletesStaleNetworkTagsAndKeepsCustomerTags()
    {
        var current = new Dictionary<string, string>
        {
            ["costCenter"] = "42",
            [NetworkIntent.ModeTag] = "private",
            ["nimbus-network-dns-zone-scope"] = DnsScope,
            ["nimbus-network-dns-link-vnet-2"] = Vnet,
        };
        var desired = new Dictionary<string, string>
        {
            [NetworkIntent.ModeTag] = "private",
            ["nimbus-network-dns"] = "create",
        };

        var (merge, delete) = NetworkIntent.TagChanges(current, desired);

        Assert.AreSequenceEqual(new Dictionary<string, string> { ["nimbus-network-dns"] = "create" }, merge, SequenceOrder.InAnyOrder);
        Assert.AreSequenceEqual(
            new Dictionary<string, string>
            {
                ["nimbus-network-dns-zone-scope"] = DnsScope,
                ["nimbus-network-dns-link-vnet-2"] = Vnet,
            },
            delete,
            SequenceOrder.InAnyOrder);
    }
}
