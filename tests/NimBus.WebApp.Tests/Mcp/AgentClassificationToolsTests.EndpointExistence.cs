#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Protocol;
using NimBus.Extensions.IntegrationIntelligence;
using NimBus.Extensions.IntegrationIntelligence.Controllers;
using NimBus.MessageStore;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Services.IntegrationIntelligence;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// Which endpoints failure classification finds, through the WebApp's own host adapter: every
/// catalog endpoint the caller may read, with or without saved settings, and nothing that tells
/// a caller without access more than before.
/// </summary>
public partial class AgentClassificationToolsTests
{
    // In the test catalog, but not among the endpoints the caller may read.
    private const string Unreadable = "BillingEndpoint";

    [TestMethod]
    public async Task Evidence_is_served_for_an_endpoint_without_saved_settings()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess(), webAppHost: true);
        await SeedFailureAsync(host);
        Assert.IsNull(await host.Get<InMemoryMessageStore>().GetEndpointMetadata(Endpoint), "The endpoint must have no saved settings.");
        await using var client = await host.CreateClientAsync();

        var evidence = await CallAsync(client, "nimbus_get_failure_evidence", new() { ["endpointId"] = Endpoint, ["eventId"] = EventId });

        Assert.AreEqual(Attempt, evidence.GetProperty("messageId").GetString());
    }

    [TestMethod]
    public async Task A_classification_is_recorded_and_read_for_an_endpoint_without_saved_settings()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true }, webAppHost: true);
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();

        await CallAsync(client, "nimbus_record_classification", Answers());
        var read = await CallAsync(client, "nimbus_get_classification", new() { ["endpointId"] = Endpoint, ["eventId"] = EventId });

        Assert.AreEqual("Agent", read.GetProperty("classification").GetProperty("provider").GetString());
    }

    [TestMethod]
    public async Task The_rest_route_finds_a_failure_on_an_endpoint_without_saved_settings()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess(), webAppHost: true);
        await SeedFailureAsync(host);
        using var scope = host.Get<IServiceScopeFactory>().CreateScope();
        var controller = new IntegrationIntelligenceReadController(scope.ServiceProvider.GetRequiredService<FailureClassificationReader>());

        // The failure is found; it only has no classification yet.
        AssertAnswer(await controller.GetClassification(EventId, Attempt, CancellationToken.None), 404, "ClassificationNotFound");
        AssertAnswer(await controller.GetHistory(EventId, Attempt, CancellationToken.None), 200, null);
    }

    [TestMethod]
    [DataRow(Endpoint, false, false, 200, null, DisplayName = "Reader, no saved settings: found")]
    [DataRow("crmendpoint", false, false, 200, null, DisplayName = "Reader, no saved settings, other casing: found")]
    [DataRow(Endpoint, true, false, 200, null, DisplayName = "Reader, saved settings: found")]
    [DataRow(Unreadable, true, false, 403, "Forbidden", DisplayName = "No access, saved settings: forbidden")]
    [DataRow(Unreadable, false, false, 404, "EndpointNotFound", DisplayName = "No access, no saved settings: not found, as an unknown endpoint")]
    [DataRow("NoSuchEndpoint", false, false, 404, "EndpointNotFound", DisplayName = "Unknown endpoint: not found")]
    [DataRow("NoSuchEndpoint", false, true, 404, "EndpointNotFound", DisplayName = "Unknown endpoint, site Owner: not found")]
    [DataRow("RetiredEndpoint", true, true, 200, null, DisplayName = "Left the catalog, saved settings: found")]
    public async Task The_status_route_answers_by_catalog_settings_and_access(
        string endpointId, bool savedSettings, bool siteOwner, int status, string? code)
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { SiteOwner = siteOwner }, webAppHost: true);
        if (savedSettings)
            await host.Get<InMemoryMessageStore>().SetEndpointMetadata(new EndpointMetadata { EndpointId = endpointId });
        using var scope = host.Get<IServiceScopeFactory>().CreateScope();
        var controller = new IntegrationIntelligenceStatusController(new IntegrationIntelligenceStatusService(
            scope.ServiceProvider.GetRequiredService<FailureClassificationOptions>(),
            new IntegrationIntelligenceActivation(true, []) { Readable = true, Recordable = true },
            scope.ServiceProvider.GetRequiredService<IIntegrationIntelligenceHost>()));

        AssertAnswer(await controller.GetStatus(endpointId, CancellationToken.None), status, code);
    }

    [TestMethod]
    [DataRow(Unreadable, true, DisplayName = "No access, saved settings")]
    [DataRow(Unreadable, false, DisplayName = "No access, no saved settings")]
    [DataRow("NoSuchEndpoint", false, DisplayName = "Unknown endpoint")]
    public async Task Evidence_answers_alike_for_an_unreadable_and_an_unknown_endpoint(string endpointId, bool savedSettings)
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess(), webAppHost: true);
        await SeedFailureAsync(host);
        if (savedSettings)
            await host.Get<InMemoryMessageStore>().SetEndpointMetadata(new EndpointMetadata { EndpointId = endpointId });
        await using var client = await host.CreateClientAsync();

        var result = await client.CallToolAsync("nimbus_get_failure_evidence",
            new Dictionary<string, object?> { ["endpointId"] = endpointId, ["eventId"] = EventId });

        AssertError(result, "EndpointNotFound");
    }

    [TestMethod]
    [DataRow("nimbus_get_failure_evidence", false, "PermissionDenied", DisplayName = "Evidence, endpoint not enabled for classification")]
    [DataRow("nimbus_record_classification", false, "PermissionDenied", DisplayName = "Recording, endpoint not enabled for classification")]
    [DataRow("nimbus_get_failure_evidence", true, "ActionNotAllowed", DisplayName = "Evidence, attempt no longer failed")]
    [DataRow("nimbus_record_classification", true, "ActionNotAllowed", DisplayName = "Recording, attempt no longer failed")]
    public async Task A_refusal_is_the_same_with_and_without_saved_settings(string tool, bool resolved, string code)
    {
        var refusals = new List<string>();
        foreach (var savedSettings in new[] { true, false })
        {
            var recording = tool == "nimbus_record_classification";
            await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = recording }, webAppHost: true);
            await SeedFailureAsync(host, resolved ? ResolutionStatus.Completed : ResolutionStatus.Failed);
            if (savedSettings)
                await host.Get<InMemoryMessageStore>().SetEndpointMetadata(new EndpointMetadata { EndpointId = Endpoint });
            if (!resolved)
                host.Get<FailureClassificationOptions>().AllowedEndpoints = ["ErpEndpoint"];
            await using var client = await host.CreateClientAsync();

            var result = await client.CallToolAsync(tool, recording
                ? Answers()
                : new() { ["endpointId"] = Endpoint, ["eventId"] = EventId, ["messageId"] = Attempt });

            Assert.IsTrue(result.IsError);
            refusals.Add(string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
        }

        StringAssert.Contains(refusals[0], $"[{code}]", StringComparison.Ordinal, "With saved settings.");
        Assert.AreEqual(refusals[0], refusals[1], "Without saved settings.");
    }

    private static void AssertAnswer(IActionResult answer, int status, string? code)
    {
        var result = answer as ObjectResult;
        Assert.IsNotNull(result, $"Unexpected {answer.GetType().Name}.");
        Assert.AreEqual(status, result.StatusCode);
        if (code is not null)
            Assert.AreEqual(code, JsonSerializer.SerializeToElement(result.Value).GetProperty("code").GetString());
    }
}
