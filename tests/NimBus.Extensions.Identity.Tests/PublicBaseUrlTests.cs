#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.Extensions.Identity.Tests;

/// <summary>
/// Security review M5: <see cref="NimBusIdentityOptions.PublicBaseUrl"/> is the only source of the
/// host in confirm-email and password-reset links, so a value that cannot carry the account path
/// is rejected at registration. These tests need no database.
/// </summary>
[TestClass]
public class PublicBaseUrlTests
{
    private const string Connection = "Server=localhost;Database=unused;Integrated Security=true";

    [TestMethod]
    [DataRow("/nimbus", "absolute")]
    [DataRow("nimbus.example.com", "absolute")]
    [DataRow("ftp://nimbus.example.com", "http")]
    [DataRow("https://nimbus.example.com/?source=email", "query")]
    [DataRow("https://nimbus.example.com/#section", "fragment")]
    [DataRow("https://nimbus.example.com/?", "query")]
    [DataRow("https://nimbus.example.com/#", "fragment")]
    [DataRow("https://nimbus.example.com?", "query")]
    public void AddNimBusIdentity_rejects_an_unusable_public_base_url(string value, string rule)
    {
        var services = new ServiceCollection();

        var exception = Assert.ThrowsExactly<ArgumentException>(() => services.AddNimBusIdentity(o =>
        {
            o.ConnectionString = Connection;
            o.PublicBaseUrl = value;
        }));

        StringAssert.Contains(exception.Message, "PublicBaseUrl", StringComparison.Ordinal);
        StringAssert.Contains(exception.Message, rule, StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    [DataRow("https://nimbus.example.com")]
    [DataRow("http://localhost:5000/")]
    [DataRow("https://nimbus.example.com/nimbus")]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void AddNimBusIdentity_accepts_a_usable_or_unset_public_base_url(string? value)
    {
        var services = new ServiceCollection();

        services.AddNimBusIdentity(o =>
        {
            o.ConnectionString = Connection;
            o.PublicBaseUrl = value;
        });

        var options = (NimBusIdentityOptions)services.Single(s => s.ServiceType == typeof(NimBusIdentityOptions)).ImplementationInstance!;
        Assert.AreEqual(value, options.PublicBaseUrl);
    }

    [TestMethod]
    [DataRow("https://nimbus.example.com")]
    [DataRow("https://nimbus.example.com/")]
    public void Link_has_exactly_one_slash_before_the_account_path(string baseUrl)
    {
        var link = IdentityEmailLinks.Build(baseUrl, "/account/reset-password", [new("token", "abc")]);

        Assert.AreEqual("https://nimbus.example.com/account/reset-password?token=abc", link);
    }

    [TestMethod]
    public void Link_keeps_a_path_prefix()
    {
        var link = IdentityEmailLinks.Build("https://nimbus.example.com/nimbus/", "/account/confirm-email",
            [new("userId", "u1"), new("token", "t")]);

        Assert.AreEqual("https://nimbus.example.com/nimbus/account/confirm-email?userId=u1&token=t", link);
    }

    [TestMethod]
    public void Link_url_encodes_query_values_so_they_decode_back()
    {
        const string token = "CfDJ8+a/b==c&d?e#f";
        var link = IdentityEmailLinks.Build("https://nimbus.example.com", "/account/confirm-email",
            [new("userId", "id/+="), new("token", token)]);

        Assert.IsFalse(link.Contains('#', StringComparison.Ordinal), link);
        Assert.AreEqual(link.IndexOf("/account/confirm-email", StringComparison.Ordinal) + "/account/confirm-email".Length,
            link.IndexOf('?', StringComparison.Ordinal));
        Assert.IsFalse(link.Contains('+', StringComparison.Ordinal), link);

        var query = ParseQuery(new Uri(link).Query);
        Assert.AreEqual(token, query["token"]);
        Assert.AreEqual("id/+=", query["userId"]);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("  ")]
    public void Unset_base_url_is_reported_as_unconfigured(string? value)
    {
        Assert.IsFalse(IdentityEmailLinks.IsConfigured(value));
    }

    internal static Dictionary<string, string> ParseQuery(string query)
        => query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]));
}
