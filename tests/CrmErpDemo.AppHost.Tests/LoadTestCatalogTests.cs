#pragma warning disable CA1707, CA2007
using System.Linq;
using CrmErpDemo.Contracts;
using CrmErpDemo.Contracts.LoadTest;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// The catalog the provisioner and nimbus-ops use under the load-test switch: the demo catalog with
/// the pipeline path's two endpoints added, and nothing about the demo changed.
/// </summary>
[TestClass]
public sealed class LoadTestCatalogTests
{
    private static readonly CrmErpPlatformConfiguration Demo = new();
    private static readonly CrmErpLoadTestPlatformConfiguration LoadTest = new();

    [TestMethod]
    public void The_load_test_catalog_passes_platform_validation()
    {
        var errors = PlatformValidation.ValidateCommandConsumers(LoadTest);

        Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
    }

    [TestMethod]
    public void It_adds_two_endpoints_and_leaves_the_demo_endpoints_as_they_are()
    {
        var demo = Demo.Endpoints.ToList();
        var loadTest = LoadTest.Endpoints.ToList();

        CollectionAssert.AreEquivalent(
            demo.Select(e => e.Id).Append(LoadSourceEndpoint.EndpointId).Append(LoadSinkEndpoint.EndpointId).ToList(),
            loadTest.Select(e => e.Id).ToList());
        foreach (var endpoint in demo)
        {
            var same = loadTest.Single(e => e.Id == endpoint.Id);
            CollectionAssert.AreEqual(Ids(endpoint.EventTypesProduced), Ids(same.EventTypesProduced), endpoint.Id);
            CollectionAssert.AreEqual(Ids(endpoint.EventTypesConsumed), Ids(same.EventTypesConsumed), endpoint.Id);
        }
    }

    [TestMethod]
    public void The_load_test_message_goes_from_the_source_to_the_sink_and_nowhere_else()
    {
        var message = LoadTest.EventTypes.Single(t => t.Id == nameof(LoadTestMessage));

        CollectionAssert.AreEqual(new[] { LoadSinkEndpoint.EndpointId }, LoadTest.GetConsumers(message).Select(e => e.Id).ToList());
        CollectionAssert.AreEqual(new[] { LoadSourceEndpoint.EndpointId }, LoadTest.GetProducers(message).Select(e => e.Id).ToList());
        Assert.IsFalse(Demo.EventTypes.Any(t => t.Id == nameof(LoadTestMessage)), "The demo catalog has no load-test event.");
    }

    [TestMethod]
    public void Its_event_and_every_field_are_described()
    {
        var message = LoadTest.EventTypes.Single(t => t.Id == nameof(LoadTestMessage));

        Assert.IsFalse(string.IsNullOrWhiteSpace(message.Description));
        var missing = message.Properties.Where(p => string.IsNullOrWhiteSpace(p.Description)).Select(p => p.Name).ToList();
        Assert.AreEqual(0, missing.Count, "Properties without [Description]: " + string.Join(", ", missing));
    }

    [TestMethod]
    public void The_message_is_keyed_by_the_session_the_tool_chose()
    {
        var message = new LoadTestMessage { SessionKey = "lt-run-s3" };

        Assert.AreEqual("lt-run-s3", message.GetSessionId());
    }

    private static List<string> Ids(IEnumerable<NimBus.Core.Events.IEventType> types) => types.Select(t => t.Id).Order().ToList();
}
