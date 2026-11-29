#pragma warning disable CA1707, CA2007
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public class CommandRunnerClientFactoryTests
{
    private const string SbNamespace = "nimbus-test.servicebus.windows.net";
    private const string SbConnectionString =
        "Endpoint=sb://nimbus-test.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=Zm9vYmFyZm9vYmFy";

    private const string CosmosEndpoint = "https://nimbus-test.documents.azure.com/";
    private const string CosmosConnectionString =
        "AccountEndpoint=https://nimbus-test.documents.azure.com/;AccountKey=Zm9vYmFyZm9vYmFyZm9vYmFyZm9vYmFyZm9vYmFyZm9vYmFyZm9vYmFyZm9vYmFy;";

    [TestMethod]
    public async Task CreateServiceBusClient_WithConnectionString_UsesConnectionString()
    {
        await using var client = CommandRunner.CreateServiceBusClient(SbConnectionString);
        Assert.AreEqual(SbNamespace, client.FullyQualifiedNamespace);
    }

    [TestMethod]
    public async Task CreateServiceBusClient_WithFullyQualifiedNamespace_UsesEntraIdCredential()
    {
        await using var client = CommandRunner.CreateServiceBusClient(SbNamespace);
        Assert.AreEqual(SbNamespace, client.FullyQualifiedNamespace);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void CreateServiceBusClient_WithoutValue_ThrowsWithGuidance(string? value)
    {
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => CommandRunner.CreateServiceBusClient(value));
        Assert.Contains(CommandRunner.SbConnectionStringEnvName, ex.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void CreateServiceBusAdministrationClient_WithConnectionString_Succeeds()
    {
        var client = CommandRunner.CreateServiceBusAdministrationClient(SbConnectionString);
        Assert.IsNotNull(client);
    }

    [TestMethod]
    public void CreateServiceBusAdministrationClient_WithFullyQualifiedNamespace_Succeeds()
    {
        var client = CommandRunner.CreateServiceBusAdministrationClient(SbNamespace);
        Assert.IsNotNull(client);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    public void CreateServiceBusAdministrationClient_WithoutValue_ThrowsWithGuidance(string? value)
    {
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => CommandRunner.CreateServiceBusAdministrationClient(value));
        Assert.Contains(CommandRunner.SbConnectionStringEnvName, ex.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void CreateCosmosClient_WithConnectionString_UsesConnectionString()
    {
        using var client = CommandRunner.CreateCosmosClient(CosmosConnectionString);
        Assert.AreEqual(new Uri(CosmosEndpoint), client.Endpoint);
    }

    [TestMethod]
    public void CreateCosmosClient_WithAccountEndpoint_UsesEntraIdCredential()
    {
        using var client = CommandRunner.CreateCosmosClient(CosmosEndpoint);
        Assert.AreEqual(new Uri(CosmosEndpoint), client.Endpoint);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    public void CreateCosmosClient_WithoutValue_ThrowsWithGuidance(string? value)
    {
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => CommandRunner.CreateCosmosClient(value));
        Assert.Contains(CommandRunner.DbConnectionStringEnvName, ex.Message, StringComparison.Ordinal);
    }
}
