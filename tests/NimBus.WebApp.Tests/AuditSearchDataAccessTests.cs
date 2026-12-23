#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Security review M2: an endpoint-scoped audit search is open to endpoint Readers, but a
/// row's Data (search terms, alert-rule targets, access-list entries) is returned only to
/// callers who are Owner on that endpoint, and for an audit type whose Data can hold message
/// content only when they are PiiReader too.
/// </summary>
[TestClass]
public class AuditSearchDataAccessTests
{
    private const string Orders = "Orders";
    private const string OrdersArchive = "OrdersArchive";
    private const string SearchData = "{\"eventFilter\":{\"payload\":\"\\\"ssn\\\":\\\"123-45-6789\\\"\"}}";
    private const string AlertData = "{\"targets\":[{\"Address\":\"ops@example.com\",\"Url\":\"https://hooks.slack.com/services/T000/B000/XXXX\"}]}";
    private const string GrantData = "{\"entry\":\"mallory@example.com\",\"label\":\"Mallory Contractor\"}";
    private static readonly string[] HiddenValues =
        ["123-45-6789", "ops@example.com", "https://hooks.slack.com/services/T000/B000/XXXX", "mallory@example.com", "Mallory Contractor"];

    private static readonly DateTime Timestamp = new(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);

    private InMemoryMessageStore _store = null!;

    [TestInitialize]
    public async Task Seed()
    {
        _store = new InMemoryMessageStore();
        await Store(Orders, MessageAuditType.SearchEvents, SearchData, "search");
        await Store(Orders, MessageAuditType.AlertRuleCreated, AlertData, "alert");
        await Store(Orders, MessageAuditType.GrantRole, GrantData, "grant");
        await Store(OrdersArchive, MessageAuditType.SearchEvents, SearchData, "archive");
    }

    private Task Store(string endpointId, MessageAuditType type, string data, string comment)
        => _store.StoreMessageAudit(string.Empty, new MessageAuditEntity
        {
            AuditorName = "alice",
            AuditTimestamp = Timestamp,
            AuditType = type,
            Comment = comment,
            AccessDenied = false,
            Data = data,
        }, endpointId, "OrderPlaced");

    private AuditImplementation Sut(Roles roles)
        => new(_store, roles);

    private static AuditSearchRequest Scoped(AuditEntryAuditType? type = null) => new()
    {
        Filter = new AuditSearchFilter { EndpointId = Orders, AuditType = type is null ? null : Enum.Parse<AuditSearchFilterAuditType>(type.ToString()!) },
    };

    private static AuditSearchResponse Ok(ActionResult<AuditSearchResponse> result)
    {
        Assert.IsNotNull(result.Value, $"Expected 200, got {result.Result?.GetType().Name}");
        return result.Value;
    }

    [TestMethod]
    [DataRow(AccessRole.Reader)]
    [DataRow(AccessRole.Contributor)]
    public async Task Endpoint_reader_or_contributor_gets_rows_without_data(AccessRole role)
    {
        var response = Ok(await Sut(Roles.OnEndpoint(Orders, role)).PostAuditsSearchAsync(Scoped()));

        Assert.AreEqual(3, response.Audits.Count);
        var stored = (await _store.SearchAudits(new AuditFilter { EndpointId = Orders, EndpointIdExact = true }, null, 50)).Audits.ToList();
        foreach (var row in response.Audits)
        {
            Assert.IsNull(row.Data, $"{row.AuditType} row leaked Data.");
            var expected = stored.Single(s => s.Audit.Comment == row.Comment);
            Assert.AreEqual(expected.EventId, row.EventId);
            Assert.AreEqual(Orders, row.EndpointId);
            Assert.AreEqual(expected.EventTypeId, row.EventTypeId);
            Assert.AreEqual("alice", row.AuditorName);
            Assert.AreEqual(Timestamp, row.AuditTimestamp);
            Assert.AreEqual(expected.Audit.AuditType.ToString(), row.AuditType.ToString());
            Assert.IsFalse(row.AccessDenied);
            Assert.AreEqual(expected.CreatedAt, row.CreatedAt);
        }
        CollectionAssert.AreEquivalent(new[] { "search", "alert", "grant" }, response.Audits.Select(a => a.Comment).ToArray());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(AuditEntryAuditType.SearchEvents)]
    [DataRow(AuditEntryAuditType.AlertRuleCreated)]
    [DataRow(AuditEntryAuditType.GrantRole)]
    public async Task Endpoint_reader_cannot_read_search_terms_webhook_urls_or_acl_entries(AuditEntryAuditType? type)
    {
        var response = Ok(await Sut(Roles.OnEndpoint(Orders, AccessRole.Reader)).PostAuditsSearchAsync(Scoped(type)));

        Assert.IsTrue(response.Audits.Count > 0);
        var body = JsonConvert.SerializeObject(response);
        foreach (var hidden in HiddenValues)
            Assert.IsFalse(body.Contains(hidden, StringComparison.Ordinal), $"Response leaked '{hidden}'.");
    }

    [TestMethod]
    public async Task PiiReader_without_endpoint_owner_gets_no_data()
    {
        var roles = Roles.OnEndpoint(Orders, AccessRole.Reader);
        roles.Pii = true;

        var response = Ok(await Sut(roles).PostAuditsSearchAsync(Scoped()));

        Assert.AreEqual(3, response.Audits.Count);
        Assert.IsTrue(response.Audits.All(a => a.Data is null));
    }

    [TestMethod]
    public async Task Endpoint_owner_with_PiiReader_gets_data_as_stored()
    {
        var roles = Roles.OnEndpoint(Orders, AccessRole.Owner);
        roles.Pii = true;

        AssertDataAsStored(Ok(await Sut(roles).PostAuditsSearchAsync(Scoped())), 3);
    }

    [TestMethod]
    public async Task Site_owner_with_PiiReader_gets_data_as_stored_in_scoped_and_unscoped_search()
    {
        var roles = Roles.Site(AccessRole.Owner);
        roles.Pii = true;

        AssertDataAsStored(Ok(await Sut(roles).PostAuditsSearchAsync(Scoped())), 3);
        AssertDataAsStored(Ok(await Sut(roles).PostAuditsSearchAsync(new AuditSearchRequest())), 4);
    }

    private static void AssertDataAsStored(AuditSearchResponse response, int expected)
    {
        Assert.AreEqual(expected, response.Audits.Count);
        foreach (var row in response.Audits)
        {
            var stored = row.Comment switch
            {
                "search" or "archive" => SearchData,
                "alert" => AlertData,
                "grant" => GrantData,
                _ => throw new AssertFailedException(row.Comment),
            };
            Assert.AreEqual(stored, row.Data);
        }
    }

    [TestMethod]
    public async Task Caller_without_endpoint_reader_is_forbidden()
    {
        var result = await Sut(Roles.OnEndpoint(OrdersArchive, AccessRole.Owner)).PostAuditsSearchAsync(Scoped());

        Assert.IsInstanceOfType<ForbidResult>(result.Result);
    }

    [TestMethod]
    public async Task Unscoped_search_requires_site_owner()
    {
        var result = await Sut(Roles.Site(AccessRole.Contributor)).PostAuditsSearchAsync(new AuditSearchRequest());

        Assert.IsInstanceOfType<ForbidResult>(result.Result);
    }

    [TestMethod]
    public async Task Scoped_search_does_not_return_prefix_sibling_rows()
    {
        var response = Ok(await Sut(Roles.OnEndpoint(Orders, AccessRole.Owner)).PostAuditsSearchAsync(Scoped()));

        Assert.IsFalse(response.Audits.Any(a => a.EndpointId == OrdersArchive || a.Comment == "archive"));
    }

    internal sealed class Roles : IEndpointAuthorizationService
    {
        private AccessRole _site;
        private readonly Dictionary<string, AccessRole> _endpoints = new(StringComparer.OrdinalIgnoreCase);

        public bool Pii { get; set; }

        public static Roles Site(AccessRole role) => new() { _site = role };

        public static Roles OnEndpoint(string endpointId, AccessRole role)
        {
            var roles = new Roles();
            roles._endpoints[endpointId] = role;
            return roles;
        }

        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null)
        {
            var effective = _site;
            if (endpointId is not null && _endpoints.TryGetValue(endpointId, out var onEndpoint) && onEndpoint > effective)
                effective = onEndpoint;
            return Task.FromResult(effective >= required);
        }

        public Task<bool> CanReadPiiAsync() => Task.FromResult(Pii);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());
        public string? GetCurrentUserName() => "caller";
    }
}
