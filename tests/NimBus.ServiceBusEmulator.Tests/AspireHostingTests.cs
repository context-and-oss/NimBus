#pragma warning disable CA1707, CA2007

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;

namespace NimBus.ServiceBusEmulator.Tests;

[TestClass]
public sealed class AspireHostingTests
{
    [TestMethod]
    [DataRow("servicebus")]
    [DataRow("localbus")]
    public void Add_emulator_project_adds_the_project_by_path_and_its_connection_string(string name)
    {
        var builder = DistributedApplication.CreateBuilder([]);

        var emulator = builder.AddNimBusServiceBusEmulatorProject(name, FakeProject.FindProject());

        IResourceBuilder<DotnetProjectResource> project = emulator.Project;
        Assert.AreEqual($"{name}-emulator", project.Resource.Name);
        Assert.AreEqual(name, emulator.ConnectionString.Resource.Name);
        StringAssert.Contains(
            emulator.ConnectionString.Resource.ConnectionStringExpression.ValueExpression,
            "UseDevelopmentEmulator=true",
            StringComparison.Ordinal);
        Assert.IsTrue(
            project.Resource.Annotations.OfType<EndpointAnnotation>().Any(endpoint => endpoint.Name == "tcp"),
            "The emulator's AMQP and admin endpoint.");
        Assert.IsTrue(
            project.Resource.Annotations.OfType<HealthCheckAnnotation>().Any(check => check.Key == $"{name}-emulator-readiness"),
            "Consumers wait on the connection string, which waits for the emulator to be ready.");
    }

    [TestMethod]
    public void ScopedResourceName_separates_distinct_AppHost_directories_and_is_deterministic()
    {
        var first = NimBusServiceBusEmulatorBuilderExtensions.ScopedResourceName(
            Path.Combine(Path.GetTempPath(), "apphost-a"),
            "servicebus");
        var firstAgain = NimBusServiceBusEmulatorBuilderExtensions.ScopedResourceName(
            Path.Combine(Path.GetTempPath(), "apphost-a") + Path.DirectorySeparatorChar,
            "servicebus");
        var second = NimBusServiceBusEmulatorBuilderExtensions.ScopedResourceName(
            Path.Combine(Path.GetTempPath(), "apphost-b"),
            "servicebus");

        Assert.AreEqual(first, firstAgain);
        Assert.AreNotEqual(first, second);
        Assert.IsTrue(first.StartsWith("servicebus-", StringComparison.Ordinal));
        Assert.AreEqual("servicebus", NimBusServiceBusEmulatorBuilderExtensions.ScopedResourceName(null, "servicebus"));
    }

    [TestMethod]
    public async Task Add_emulator_project_scopes_the_topology_journal_resource_name_to_the_AppHost_directory()
    {
        var builder = DistributedApplication.CreateBuilder([]);

        var emulator = builder.AddNimBusServiceBusEmulatorProject("servicebus", FakeProject.FindProject());

        var values = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(builder.ExecutionContext, emulator.Project.Resource, values);
        foreach (var annotation in emulator.Project.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            await annotation.Callback(context);
        }

        Assert.IsTrue(values.TryGetValue("NIMBUS_SBEMULATOR_RESOURCE_NAME", out var resourceName));
        var expected = NimBusServiceBusEmulatorBuilderExtensions.ScopedResourceName(builder.AppHostDirectory, "servicebus");
        Assert.AreEqual(expected, resourceName);
        Assert.AreNotEqual("servicebus", resourceName);
    }

    private static class FakeProject
    {
        internal static string FindProject()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                var candidate = Path.Combine(
                    directory.FullName,
                    "src",
                    "NimBus.ServiceBusEmulator",
                    "NimBus.ServiceBusEmulator.csproj");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }

            throw new InvalidOperationException("Could not locate the emulator project.");
        }
    }
}
