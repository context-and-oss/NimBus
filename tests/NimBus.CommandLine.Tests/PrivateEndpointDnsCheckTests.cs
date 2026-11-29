#pragma warning disable CA1707, CA2007

using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// The pre-flight DNS check (spec 034 §5.7): before a data-plane step, the machine running
/// nb must resolve each private endpoint's host names to the endpoint's own address.
/// </summary>
/// <remarks>
/// Reads the Bicep templates extracted from the CLI assembly, so it never runs in parallel
/// with the other template readers:
/// <see cref="BicepTemplateProviderTests.Extraction_IsIdempotentAndRepairsTruncatedFiles"/>
/// empties an extracted template on purpose and a parallel reader would see it empty.
/// </remarks>
[DoNotParallelize]
[TestClass]
public sealed class PrivateEndpointDnsCheckTests
{
    private const string Namespace = "sb-nimbus-dev.servicebus.windows.net";
    private static readonly IPAddress EndpointIp = IPAddress.Parse("10.20.0.4");

    [TestMethod]
    public void Classify_MatchesTheEndpointAddress()
    {
        Assert.AreEqual(DnsCheckOutcome.Match, PrivateEndpointDnsCheck.Classify(EndpointIp, new[] { EndpointIp }));
    }

    [TestMethod]
    public void Classify_NoAnswerMeansTheRecordIsMissing()
    {
        Assert.AreEqual(DnsCheckOutcome.NoRecord, PrivateEndpointDnsCheck.Classify(EndpointIp, null));
        Assert.AreEqual(DnsCheckOutcome.NoRecord, PrivateEndpointDnsCheck.Classify(EndpointIp, Array.Empty<IPAddress>()));
    }

    [TestMethod]
    [DataRow("20.38.116.190")]
    [DataRow("40.113.176.33")]
    public void Classify_PublicAnswerMeansThisMachineIsOutsideThePrivateZone(string address)
    {
        Assert.AreEqual(DnsCheckOutcome.PublicAddress, PrivateEndpointDnsCheck.Classify(EndpointIp, new[] { IPAddress.Parse(address) }));
    }

    [TestMethod]
    [DataRow("10.20.0.9")]
    [DataRow("172.16.4.4")]
    [DataRow("192.168.1.10")]
    [DataRow("100.64.0.7")]
    public void Classify_AnotherPrivateAnswerIsAStaleRecord(string address)
    {
        Assert.AreEqual(DnsCheckOutcome.OtherPrivateAddress, PrivateEndpointDnsCheck.Classify(EndpointIp, new[] { IPAddress.Parse(address) }));
    }

    [TestMethod]
    public async Task VerifyAsync_PassesAtOnceWhenEveryNameResolvesToItsEndpoint()
    {
        var clock = new FakeClock();
        var check = Check(host => new[] { EndpointIp }, clock);

        var result = await check.VerifyAsync(new[] { Expected() }, TimeSpan.FromMinutes(10), CancellationToken.None);

        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual(TimeSpan.Zero, clock.Waited);
    }

    /// <summary>External DNS: the customer's policy writes the record a few minutes later.</summary>
    [TestMethod]
    public async Task VerifyAsync_WaitsForARecordThatArrivesLate()
    {
        var clock = new FakeClock();
        var check = Check(host => clock.Waited < TimeSpan.FromMinutes(2) ? null : new[] { EndpointIp }, clock);

        var result = await check.VerifyAsync(new[] { Expected() }, TimeSpan.FromMinutes(10), CancellationToken.None);

        Assert.IsTrue(result.Succeeded);
        Assert.IsInRange(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4), clock.Waited);
    }

    [TestMethod]
    public async Task VerifyAsync_GivesUpAtTheDeadlineAndNamesTheHostAndCause()
    {
        var clock = new FakeClock();
        var check = Check(host => new[] { IPAddress.Parse("20.38.116.190") }, clock);

        var result = await check.VerifyAsync(new[] { Expected() }, TimeSpan.FromMinutes(10), CancellationToken.None);

        Assert.IsFalse(result.Succeeded);
        Assert.IsInRange(TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(11), clock.Waited);
        var failure = Assert.ContainsSingle(result.Failures);
        Assert.AreEqual(Namespace, failure.Fqdn);
        Assert.AreEqual(DnsCheckOutcome.PublicAddress, failure.Outcome);
        Assert.Contains(Namespace, result.Describe(), StringComparison.Ordinal);
        Assert.Contains("does not use the private DNS zone", result.Describe(), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task VerifyAsync_ZeroWaitChecksOnce()
    {
        var clock = new FakeClock();
        var lookups = 0;
        var check = Check(host => { lookups++; return null; }, clock);

        var result = await check.VerifyAsync(new[] { Expected() }, TimeSpan.Zero, CancellationToken.None);

        Assert.IsFalse(result.Succeeded);
        Assert.AreEqual(1, lookups);
        Assert.AreEqual(TimeSpan.Zero, clock.Waited);
    }

    [TestMethod]
    public async Task ReadExpectedAsync_TakesNamesAndAddressFromTheEndpointNic()
    {
        var azureCli = new RecordingAzureCliRunner
        {
            Responder = arguments =>
                arguments.Contains("private-endpoint") ? "/subscriptions/x/resourceGroups/rg/providers/Microsoft.Network/networkInterfaces/pe-nic"
                : arguments.Contains("nic") ? """[{"ip":"10.20.0.5","fqdns":["webapp-x-dev-management.azurewebsites.net","webapp-x-dev-management.scm.azurewebsites.net"]}]"""
                : null,
        };
        var check = new PrivateEndpointDnsCheck(azureCli);

        var expected = await check.ReadExpectedAsync("rg", new[] { "pe-webapp-x-dev-management-sites" }, CancellationToken.None);

        Assert.AreEqual(2, expected.Count);
        foreach (var e in expected)
        {
            Assert.AreEqual(IPAddress.Parse("10.20.0.5"), e.Address);
        }
        Assert.Contains(e => e.Fqdn == "webapp-x-dev-management.scm.azurewebsites.net", expected);
    }

    /// <summary>An endpoint without host names or an address must not shrink the check to nothing.</summary>
    [TestMethod]
    [DataRow("[]")]
    [DataRow("""[{"ip":null,"fqdns":["sb-nimbus-dev.servicebus.windows.net"]}]""")]
    [DataRow("""[{"ip":"10.20.0.4","fqdns":[]}]""")]
    [DataRow("""[{"ip":"not-an-ip","fqdns":["sb-nimbus-dev.servicebus.windows.net"]}]""")]
    public async Task ReadExpectedAsync_RequiresUsableMetadataForEveryEndpoint(string nicAnswer)
    {
        var azureCli = new RecordingAzureCliRunner
        {
            Responder = arguments =>
                arguments.Contains("private-endpoint") ? "/subscriptions/x/resourceGroups/rg/providers/Microsoft.Network/networkInterfaces/pe-nic"
                : arguments.Contains("nic") ? nicAnswer
                : null,
        };

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            new PrivateEndpointDnsCheck(azureCli).ReadExpectedAsync("rg", new[] { "pe-sb-nimbus-dev-namespace" }, CancellationToken.None));

        Assert.Contains("pe-sb-nimbus-dev-namespace", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task RunIfPrivateAsync_StopsAPrivateDeploymentWhoseEndpointHasNoMetadata()
    {
        var azureCli = NetworkWithRecordedState("private", nicAnswer: "[]");

        await Assert.ThrowsExactlyAsync<CommandException>(() => PrivateNetworkPreflight.RunIfPrivateAsync(
            azureCli, UnreachableCheck(azureCli), "rg", new[] { "pe-sb-nimbus-dev-namespace" }, TimeSpan.Zero, "testing", CancellationToken.None));
    }

    [TestMethod]
    public async Task RunIfPrivateAsync_OnlyWarnsAboutMissingMetadataDuringTheTransition()
    {
        var azureCli = NetworkWithRecordedState("private-transition", nicAnswer: "[]");

        await PrivateNetworkPreflight.RunIfPrivateAsync(
            azureCli, UnreachableCheck(azureCli), "rg", new[] { "pe-sb-nimbus-dev-namespace" }, TimeSpan.Zero, "testing", CancellationToken.None);
    }

    [TestMethod]
    public void EndpointNames_MatchTheBicepTemplates()
    {
        var context = new CommandContext(null);
        var core = File.ReadAllText(context.CoreBicepPath);
        var webApp = File.ReadAllText(context.WebAppBicepPath);

        Assert.AreEqual("pe-sb-x-dev-namespace", PrivateEndpointNames.ServiceBus("sb-x-dev"));
        Assert.AreEqual("pe-func-x-dev-resolver-sites", PrivateEndpointNames.Site("func-x-dev-resolver"));
        Assert.Contains("name: 'pe-${sbNamespace}-namespace'", core, StringComparison.Ordinal);
        Assert.Contains("name: 'pe-${resolverFunctionAppName}-sites'", core, StringComparison.Ordinal);
        Assert.Contains("name: 'pe-${managementWebAppName}-sites'", webApp, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task RunIfPrivateAsync_SkipsDeploymentsWithoutARecordedPrivateState()
    {
        var azureCli = NetworkWithRecordedState(recordedMode: null);

        await PrivateNetworkPreflight.RunIfPrivateAsync(
            azureCli, UnreachableCheck(azureCli), "rg", new[] { "pe-sb-nimbus-dev-namespace" }, TimeSpan.Zero, "testing", CancellationToken.None);

        Assert.DoesNotContain(c => c.Contains("private-endpoint", StringComparer.Ordinal), azureCli.Commands);
    }

    /// <summary>In the transition public access still works, so a mismatch only warns.</summary>
    [TestMethod]
    public async Task RunIfPrivateAsync_OnlyWarnsDuringTheTransition()
    {
        var azureCli = NetworkWithRecordedState("private-transition");

        await PrivateNetworkPreflight.RunIfPrivateAsync(
            azureCli, UnreachableCheck(azureCli), "rg", new[] { "pe-sb-nimbus-dev-namespace" }, TimeSpan.Zero, "testing", CancellationToken.None);

        Assert.Contains(c => c.Contains("private-endpoint", StringComparer.Ordinal), azureCli.Commands);
    }

    [TestMethod]
    public async Task RunIfPrivateAsync_StopsAPrivateDeploymentThatThisMachineCannotReach()
    {
        var azureCli = NetworkWithRecordedState("private");

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => PrivateNetworkPreflight.RunIfPrivateAsync(
            azureCli, UnreachableCheck(azureCli), "rg", new[] { "pe-sb-nimbus-dev-namespace" }, TimeSpan.Zero, "provisioning the Service Bus topology", CancellationToken.None));

        Assert.Contains("provisioning the Service Bus topology", error.Message, StringComparison.Ordinal);
        Assert.Contains(Namespace, error.Message, StringComparison.Ordinal);
    }

    private static RecordingAzureCliRunner NetworkWithRecordedState(string? recordedMode, string? nicAnswer = null) => new()
    {
        Responder = arguments =>
            arguments.Contains("group") ? (recordedMode is null ? "null" : $$"""{"nimbus-network-mode":"{{recordedMode}}"}""")
            : arguments.Contains("private-endpoint") ? "/subscriptions/x/resourceGroups/rg/providers/Microsoft.Network/networkInterfaces/pe-nic"
            : arguments.Contains("nic") ? nicAnswer ?? $$"""[{"ip":"{{EndpointIp}}","fqdns":["{{Namespace}}"]}]"""
            : null,
    };

    private static PrivateEndpointDnsCheck UnreachableCheck(RecordingAzureCliRunner azureCli) => new(
        azureCli,
        (_, _) => Task.FromResult(new[] { IPAddress.Parse("20.38.116.190") }),
        (_, _) => Task.CompletedTask);

    private static ExpectedEndpoint Expected() => new(Namespace, EndpointIp, "pe-sb-nimbus-dev-namespace");

    private static PrivateEndpointDnsCheck Check(Func<string, IPAddress[]?> answer, FakeClock clock) =>
        new(
            new RecordingAzureCliRunner(),
            (host, _) => answer(host) is { } addresses
                ? Task.FromResult(addresses)
                : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)),
            clock.DelayAsync);

    private sealed class FakeClock
    {
        public TimeSpan Waited { get; private set; }

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            Waited += delay;
            return Task.CompletedTask;
        }
    }
}
