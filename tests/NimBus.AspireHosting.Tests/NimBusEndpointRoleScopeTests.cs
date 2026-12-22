#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Azure.Provisioning.ServiceBus;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.ServiceBus.Provisioning;

namespace NimBus.AspireHosting.Tests;

/// <summary>
/// The Service Bus roles an endpoint app's managed identity gets in Azure, read from the Bicep a real
/// <c>aspire publish</c> writes: only on its own endpoint's topic and subscriptions, because a role on
/// the namespace would reach every other endpoint.
/// </summary>
[TestClass]
public sealed class NimBusEndpointRoleScopeTests
{
    private const string Sender = "69a216fc-b8fb-44d8-bc22-1f3c2cd27a39";
    private const string Receiver = "4f6d3b9b-027b-4f4c-9142-0e5a2a2247e0";

    private string _outputDirectory = null!;

    [TestInitialize]
    public void Setup() => _outputDirectory = Directory.CreateTempSubdirectory("nimbus-roles-").FullName;

    [TestCleanup]
    public void TearDown() => Directory.Delete(_outputDirectory, recursive: true);

    [TestMethod]
    public async Task Publish_GivesEachAppRolesOnItsOwnEndpointOnly()
    {
        var (builder, nimbus) = CreateStack();
        builder.AddContainer("storefront", "example/storefront").WithReference(nimbus, o => o.Endpoint("StorefrontEndpoint"));
        builder.AddContainer("billing", "example/billing").WithReference(nimbus, o => o.Endpoint("BillingEndpoint"));

        await PublishAsync(builder);

        CollectionAssert.AreEquivalent(ExpectedGrants("StorefrontEndpoint"), await GrantsOf("storefront"));
        CollectionAssert.AreEquivalent(ExpectedGrants("BillingEndpoint"), await GrantsOf("billing"));
    }

    [TestMethod]
    public async Task Publish_AppHostingSeveralEndpoints_GetsRolesOnEach_AcrossRepeatedReferences()
    {
        var (builder, nimbus) = CreateStack();
        builder.AddContainer("hub", "example/hub")
            // Both ids normalize to the same Bicep identifier.
            .WithReference(nimbus, o => o.Endpoint("Hub-01").Endpoint("hub-01"))
            .WithReference(nimbus, o => o.Endpoint("Hub_01").Endpoint("HUB_01"))
            .WithReference(nimbus);

        await PublishAsync(builder);

        CollectionAssert.AreEquivalent(
            ExpectedGrants("Hub-01").Concat(ExpectedGrants("Hub_01")).ToList(), await GrantsOf("hub"));
    }

    [TestMethod]
    public async Task Publish_BindsTheAppsIdentity_AndTheNamespacesResourceGroup()
    {
        var (builder, nimbus) = CreateStack();
        nimbus.WithAzureDeployment(o => o.ResourceGroup = "rg-platform");
        var identity = builder.AddAzureUserAssignedIdentity("billing-id");
        builder.AddContainer("billing", "example/billing")
            .WithAzureUserAssignedIdentity(identity)
            .WithReference(nimbus, o => o.Endpoint("BillingEndpoint"));

        await PublishAsync(builder);

        CollectionAssert.AreEquivalent(ExpectedGrants("BillingEndpoint"), await GrantsOf("billing"));
        var module = await RoleModuleReference("billing_roles_nimbus_servicebus");
        Assert.Contains("scope: resourceGroup('rg-platform')", module, StringComparison.Ordinal);
        Assert.Contains("principalId: billing_id.outputs.principalId", module, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Publish_AfterSwappingTheServiceBus_ScopesRolesOnTheReplacement()
    {
        var (builder, nimbus) = CreateStack();
        builder.AddContainer("billing", "example/billing").WithReference(nimbus, o => o.Endpoint("BillingEndpoint"));

        // A literal, because publishing would ask for a parameter's value and save it in the user's profile.
        nimbus.WithServiceBus(builder.AddConnectionString(
            "external-bus", ReferenceExpression.Create($"Endpoint=sb://external.example")));
        // Passed as the interface, which must not hide that it is an Azure Service Bus.
        IResourceBuilder<IResourceWithConnectionString> own =
            builder.CreateResourceBuilder<IResourceWithConnectionString>(builder.AddAzureServiceBus("own-bus").Resource);
        nimbus.WithServiceBus(own);

        await PublishAsync(builder);

        CollectionAssert.AreEquivalent(ExpectedGrants("BillingEndpoint"), await GrantsOf("billing", "own-bus"));
        Assert.IsFalse(File.Exists(RoleModule("billing", "nimbus-servicebus")));
    }

    [TestMethod]
    public void InPublishMode_AnAppThatNamesNoEndpoint_IsRejected_AndLeavesTheModelUnchanged()
    {
        var (builder, nimbus) = CreateStack();
        var app = builder.AddContainer("billing", "example/billing");
        var annotations = app.Resource.Annotations.Count;
        var resources = builder.Resources.Count;

        var reference = Assert.ThrowsExactly<InvalidOperationException>(() => app.WithReference(nimbus));
        Assert.Contains("o.Endpoint(", reference.Message, StringComparison.Ordinal);
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.AddEndpoint("worker", "../Worker/Worker.csproj"));

        Assert.HasCount(annotations, app.Resource.Annotations);
        Assert.HasCount(resources, builder.Resources);
    }

    [TestMethod]
    public void InPublishMode_SwappingToAzureServiceBus_IsRejectedWhileAnAppNamesNoEndpoint()
    {
        var (builder, nimbus) = CreateStack();
        var external = builder.AddConnectionString("external-bus");
        nimbus.WithServiceBus(external);
        builder.AddContainer("billing", "example/billing").WithReference(nimbus);
        var own = builder.AddAzureServiceBus("own-bus");

        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithServiceBus(own));

        Assert.AreSame<IResource>(external.Resource, nimbus.Resource.ServiceBus.Resource);
    }

    [TestMethod]
    public void InPublishMode_AnEntityOfAnAzureServiceBus_IsRejectedAsTheStacksServiceBus()
    {
        // An app that referenced it would get Aspire's default role on the parent namespace.
        var (builder, nimbus) = CreateStack();
        var topic = builder.AddAzureServiceBus("own-bus").AddServiceBusTopic("orders");
        var subscription = topic.AddServiceBusSubscription("audit");
        var before = nimbus.Resource.ServiceBus.Resource;

        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithServiceBus(topic));
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithServiceBus(subscription));

        Assert.AreSame(before, nimbus.Resource.ServiceBus.Resource);
    }

    [TestMethod]
    public void InPublishMode_AConnectionStringBuiltFromAnAzureServiceBus_IsRejected()
    {
        // Aspire follows the expression to the namespace and would assign its default role there.
        var (builder, nimbus) = CreateStack();
        var bus = builder.AddAzureServiceBus("own-bus");
        var alias = builder.AddConnectionString("alias", ReferenceExpression.Create($"{bus.Resource}"));
        var nested = builder.AddConnectionString("nested", ReferenceExpression.Create($"{alias.Resource}"));
        var hostName = builder.AddConnectionString("host", ReferenceExpression.Create($"Endpoint={bus.Resource.HostName}"));
        var before = nimbus.Resource.ServiceBus.Resource;

        var custom = builder.AddResource(new ServiceBusAlias("custom", bus));

        foreach (var wrapper in new IResourceBuilder<IResourceWithConnectionString>[] { alias, nested, hostName, custom })
            Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithServiceBus(wrapper));

        Assert.AreSame(before, nimbus.Resource.ServiceBus.Resource);
    }

    [TestMethod]
    public async Task Publish_ConnectionThatRefersToAnAzureServiceBusLater_Fails()
    {
        var (builder, nimbus) = CreateStack();
        var alias = new ServiceBusAlias("alias", null);
        nimbus.WithServiceBus(builder.AddResource(alias));
        builder.AddContainer("billing", "example/billing").WithReference(nimbus);
        alias.ServiceBus = builder.AddAzureServiceBus("team-bus");

        var exitCode = System.Environment.ExitCode;
        try
        {
            await PublishAsync(builder);
        }
        catch (Exception exception) when (exception is InvalidOperationException or AggregateException or DistributedApplicationException)
        {
            // Whether a failed publish throws or only reports is up to Aspire.
        }
        finally
        {
            System.Environment.ExitCode = exitCode;
        }

        Assert.IsFalse(File.Exists(RoleModule("billing", "team-bus")), "No role on the namespace may be written.");
    }

    [TestMethod]
    public async Task Publish_WithAnExternalServiceBusAndNoAzureEnvironment_Succeeds()
    {
        var builder = CreatePublishBuilder();
        var nimbus = builder.AddNimBus("nimbus", @"C:\repo\Acme.dll", "Acme.OrdersPlatform", "5.14.0");
        nimbus.WithServiceBus(builder.AddConnectionString(
            "external-bus", ReferenceExpression.Create($"Endpoint=sb://external.example")));
        builder.AddContainer("billing", "example/billing").WithReference(nimbus);

        await PublishAsync(builder);
    }

    [TestMethod]
    public async Task Publish_AppInTwoStacksOnOneServiceBus_GetsEachEndpointsRolesOnce()
    {
        var (builder, first) = CreateStack();
        var second = builder.AddNimBus("second", @"C:\repo\Other.dll", "Other.Platform", "5.14.0");
        var bus = builder.AddAzureServiceBus("team-bus");
        first.WithServiceBus(bus);
        second.WithServiceBus(bus);
        builder.AddContainer("hub", "example/hub")
            .WithReference(first, o => o.Endpoint("BillingEndpoint"))
            .WithReference(second, o => o.Endpoint("StorefrontEndpoint").Endpoint("billingendpoint"));

        await PublishAsync(builder);

        CollectionAssert.AreEquivalent(
            ExpectedGrants("BillingEndpoint").Concat(ExpectedGrants("StorefrontEndpoint")).ToList(),
            await GrantsOf("hub", "team-bus"));
    }

    [TestMethod]
    public async Task Publish_NamespaceNamedByAParameter_KeepsBicepIdentifiersUnique()
    {
        var (builder, nimbus) = CreateStack();
        var bus = builder.AddAzureServiceBus("team-bus")
            .PublishAsExisting(builder.AddParameter("team-bus-endpoint0", "sb-team"), null);
        nimbus.WithServiceBus(bus);
        builder.AddContainer("billing", "example/billing").WithReference(nimbus, o => o.Endpoint("BillingEndpoint"));

        await PublishAsync(builder);

        CollectionAssert.AreEquivalent(ExpectedGrants("BillingEndpoint"), await GrantsOf("billing", "team-bus"));
        Assert.Contains(
            "param team_bus_endpoint0 string", await File.ReadAllTextAsync(RoleModule("billing", "team-bus")), StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Publish_KeepsTheNamespaceOfTheAppHostsOwnServiceBus(bool deploymentConfiguredFirst)
    {
        var (builder, nimbus) = CreateStack();
        // The name the first topic's Bicep identifier would otherwise take.
        var bus = builder.AddAzureServiceBus("endpoint0")
            .PublishAsExisting("sb-team", "rg-team");

        if (deploymentConfiguredFirst)
            nimbus.WithAzureDeployment(o => o.SkipPlatformDeploy = true).WithServiceBus(bus);
        else
            nimbus.WithServiceBus(bus).WithAzureDeployment(o => o.SkipPlatformDeploy = true);
        builder.AddContainer("billing", "example/billing").WithReference(nimbus, o => o.Endpoint("BillingEndpoint"));

        await PublishAsync(builder);

        CollectionAssert.AreEquivalent(ExpectedGrants("BillingEndpoint"), await GrantsOf("billing", "endpoint0"));
        Assert.Contains("name: 'sb-team'", await File.ReadAllTextAsync(RoleModule("billing", "endpoint0")), StringComparison.Ordinal);
        Assert.Contains("scope: resourceGroup('rg-team')", await RoleModuleReference("billing_roles_endpoint0"), StringComparison.Ordinal);
    }

    [TestMethod]
    public void InRunMode_AnAppNeedsNoEndpointName()
    {
        var builder = AppModel.CreateBuilder("5.14.0");
        var nimbus = builder.AddNimBus("nimbus", @"C:\repo\Acme.dll", "Acme.OrdersPlatform");

        var app = builder.AddExecutable("billing", "dotnet", ".").WithReference(nimbus);

        Assert.IsTrue(AppModel.WaitsFor(app.Resource, "nimbus-topology"));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(" ")]
    [DataRow("Resolver")]
    [DataRow("resolver")]
    [DataRow("Deferred")]
    [DataRow("deferredprocessor")]
    [DataRow("Billing/subscriptions/Billing")]
    [DataRow("-Billing")]
    [DataRow("A234567890123456789012345678901234567890TooLong")]
    public void Endpoint_RejectsWhatCannotBeAnEndpointId(string endpointId) =>
        Assert.Throws<ArgumentException>(() => new NimBusReferenceOptions().Endpoint(endpointId));

    [TestMethod]
    public void ReceivedSubscriptions_AreTheOnesTheTopologyCreatesForTheEndpointToRead()
    {
        // A subscription that forwards is read by the broker, not by the endpoint.
        var platform = new OrdersPlatform();
        var expected = TopologyDescriptor.ForEndpointTopic(platform.Endpoints.Single(), platform)
            .Where(s => s.ForwardTo is null)
            .Select(s => s.Name)
            .ToList();

        CollectionAssert.AreEquivalent(expected, NimBusEndpointRoles.ReceivedSubscriptions("BillingEndpoint").ToList());
        Assert.IsTrue(TopologyDescriptor.IsSystemTopic(NimBusEndpointRoles.ResolverTopic));
    }

    private (IDistributedApplicationBuilder Builder, IResourceBuilder<NimBusResource> Nimbus) CreateStack()
    {
        var builder = CreatePublishBuilder();
        builder.AddAzureContainerAppEnvironment("aca");
        return (builder, builder.AddNimBus("nimbus", @"C:\repo\Acme.dll", "Acme.OrdersPlatform", "5.14.0"));
    }

    private IDistributedApplicationBuilder CreatePublishBuilder() =>
        // Without --clear-cache, publishing saves parameter values in the user's profile.
        DistributedApplication.CreateBuilder(
            ["--operation", "publish", "--step", "publish", "--output-path", _outputDirectory, "--clear-cache", "true"]);

    private static async Task PublishAsync(IDistributedApplicationBuilder builder)
    {
        using var app = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await app.RunAsync(timeout.Token);
        Assert.IsFalse(timeout.IsCancellationRequested, "aspire publish did not finish; it may be waiting for input.");
    }

    private string RoleModule(string app, string serviceBus)
    {
        var name = $"{app}-roles-{serviceBus}";
        return Path.Combine(_outputDirectory, name, $"{name}.bicep");
    }

    private async Task<string> RoleModuleReference(string identifier)
    {
        var main = (await File.ReadAllTextAsync(Path.Combine(_outputDirectory, "main.bicep"))).ReplaceLineEndings("\n");
        var module = main[main.IndexOf($"module {identifier} ", StringComparison.Ordinal)..];
        return module[..module.IndexOf("\n}\n", StringComparison.Ordinal)];
    }

    private static List<string> ExpectedGrants(string endpoint) =>
    [
        $"{Sender} on ns/{endpoint}",
        $"{Receiver} on ns/{endpoint}/{endpoint}",
        $"{Receiver} on ns/{endpoint}/{endpoint}-reply",
        $"{Receiver} on ns/{endpoint}/Deferred",
        $"{Receiver} on ns/{endpoint}/DeferredProcessor",
    ];

    /// <summary>
    /// Every role assignment in the app's module as "role id on entity path", where <c>ns</c> alone would
    /// be the whole namespace. Each must name the app's principal and use its own scope in its name.
    /// </summary>
    private async Task<List<string>> GrantsOf(string app, string serviceBus = "nimbus-servicebus")
    {
        var bicep = (await File.ReadAllTextAsync(RoleModule(app, serviceBus))).ReplaceLineEndings("\n");
        var declared = Regex.Matches(bicep, @"^(?:param|var|resource) (\w+) ", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        CollectionAssert.AllItemsAreUnique(declared);
        var resources = Regex.Matches(bicep, @"^resource (\w+) '([^'@]+)@[^']+' (existing )?= \{\n(.*?)^\}", RegexOptions.Multiline | RegexOptions.Singleline)
            .ToDictionary(m => m.Groups[1].Value, m => (Type: m.Groups[2].Value, Body: m.Groups[4].Value), StringComparer.Ordinal);

        string PathOf(string id)
        {
            var (type, body) = resources[id];
            if (type == "Microsoft.ServiceBus/namespaces")
                return "ns";
            var name = Regex.Match(body, "^  name: '([^']+)'", RegexOptions.Multiline).Groups[1].Value;
            return $"{PathOf(Regex.Match(body, @"^  parent: (\w+)$", RegexOptions.Multiline).Groups[1].Value)}/{name}";
        }

        var grants = new List<string>();
        foreach (var (_, body) in resources.Values.Where(r => r.Type == "Microsoft.Authorization/roleAssignments"))
        {
            var scope = Regex.Match(body, @"^  scope: (\w+)$", RegexOptions.Multiline).Groups[1].Value;
            Assert.Contains($"guid({scope}.id, principalId, ", body, StringComparison.Ordinal);
            Assert.Contains("    principalId: principalId\n", body, StringComparison.Ordinal);
            Assert.Contains("    principalType: 'ServicePrincipal'\n", body, StringComparison.Ordinal);
            var role = Regex.Match(body, "roleDefinitionId: .*'([0-9a-f-]{36})'").Groups[1].Value;
            grants.Add($"{role} on {PathOf(scope)}");
        }

        return grants;
    }

    private sealed class ServiceBusAlias(string name, IResourceBuilder<AzureServiceBusResource>? serviceBus)
        : Resource(name), IResourceWithConnectionString
    {
        public IResourceBuilder<AzureServiceBusResource>? ServiceBus { get; set; } = serviceBus;

        public ReferenceExpression ConnectionStringExpression => ReferenceExpression.Create($"sb-team.servicebus.windows.net");

        IEnumerable<object> IValueWithReferences.References => ServiceBus is null ? [] : [ServiceBus];
    }

    private sealed class OrdersPlatform : Platform
    {
        public OrdersPlatform() => AddEndpoint(new BillingEndpoint());
    }

    private sealed class BillingEndpoint : Endpoint;
}
