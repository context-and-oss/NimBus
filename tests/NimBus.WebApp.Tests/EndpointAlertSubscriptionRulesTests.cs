#pragma warning disable CA1707, CA2007
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Alerts;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests;

/// <summary>
/// <see cref="EndpointAlertSubscriptionRules"/>: the checks REST and MCP share, the ones MCP adds,
/// and the audit row's data, which never holds a full URL or a mail address.
/// </summary>
[TestClass]
public sealed class EndpointAlertSubscriptionRulesTests
{
    private const string Endpoint = "ep-a";
    private const string SigningKey = "0123456789abcdef0123456789abcdef";

    private static EndpointAlertSubscriptionRules Rules(string? signingKey = SigningKey, bool withPrefix = true)
    {
        var options = new AlertWebhookOptions { SigningKey = signingKey };
        if (withPrefix)
        {
            options.BearerTokens.Add(new AlertWebhookBearerToken { UrlPrefix = "https://agent.example.com/api/triggers", Audience = "https://azuresre.dev" });
        }

        return new EndpointAlertSubscriptionRules(new RulesPlatform(), options);
    }

    [TestMethod]
    [DataRow("sms", null, 0, null, "type must be mail, webhook, or both separated by a semicolon.")]
    [DataRow("mail", "not-an-address", 0, null, "mail must be a mail address.")]
    [DataRow("mail", "ops@example.com", -1, null, "frequency must be zero or a number of seconds.")]
    [DataRow("webhook", null, 0, "http://agent.example.com/x", "url must be an absolute https URL without user information, at most 2000 characters.")]
    [DataRow("mail", "ops@example.com", 3600, null, null)]
    [DataRow("webhook", null, 0, "https://anywhere.example.com/x", null)]
    public void Validate_gives_the_REST_messages(string type, string? mail, int frequency, string? url, string? expected)
        => Assert.AreEqual(expected, Rules().Validate(type, mail, frequency, url, out _));

    [TestMethod]
    public void A_webhook_needs_a_signing_key()
        => Assert.AreEqual(
            "Alert webhooks are not configured on this deployment (NimBus:Alerts:Webhook:SigningKey).",
            Rules(signingKey: null).Validate("webhook", null, 0, "https://agent.example.com/x", out _));

    [TestMethod]
    public void The_options_bind_from_configuration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NimBus:Alerts:Webhook:SigningKey"] = SigningKey,
            ["NimBus:Alerts:Webhook:AllowInsecureHttp"] = "true",
            ["NimBus:Alerts:Webhook:BearerTokens:0:UrlPrefix"] = "https://agent.example.com/api/triggers",
            ["NimBus:Alerts:Webhook:BearerTokens:0:Audience"] = "https://azuresre.dev",
        }).Build();

        var options = EndpointAlertSubscriptionRules.OptionsFrom(configuration);

        Assert.AreEqual(SigningKey, options.SigningKey);
        Assert.IsTrue(options.AllowInsecureHttp);
        CollectionAssert.AreEqual(new[] { "https://agent.example.com/api/triggers" }, options.GetBearerTokenPrefixes().ToArray());
        Assert.IsFalse(EndpointAlertSubscriptionRules.OptionsFrom(null).IsConfigured);
    }

    [TestMethod]
    [DataRow("https://agent.example.com/api/triggers/abc", true)]
    [DataRow("https://agent.example.com/other", false)]
    [DataRow("https://agent.example.com/api/triggers/..%2fadmin", false)]
    [DataRow("not a url", false)]
    [DataRow(null, false)]
    public void CarriesBearerToken_uses_the_configured_prefixes(string? url, bool expected)
        => Assert.AreEqual(expected, Rules().CarriesBearerToken(url));

    [TestMethod]
    public void An_MCP_webhook_outside_every_prefix_names_the_accepted_prefixes()
    {
        var message = Rules().ValidateMcpWebhookUrl("https://evil.example.com/hook");

        Assert.IsNotNull(message);
        StringAssert.Contains(message, "https://agent.example.com/api/triggers");
        Assert.IsFalse(message.Contains("azuresre", System.StringComparison.Ordinal), "Audiences are never named.");
        Assert.IsNull(Rules().ValidateMcpWebhookUrl("https://agent.example.com/api/triggers/abc"));
        Assert.IsNotNull(Rules(withPrefix: false).ValidateMcpWebhookUrl("https://agent.example.com/api/triggers/abc"));
        Assert.IsNotNull(Rules().ValidateMcpWebhookUrl("https://user:pw@agent.example.com/api/triggers/abc"));
    }

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(300, true)]
    [DataRow(900, true)]
    [DataRow(3600, true)]
    [DataRow(86400, true)]
    [DataRow(604800, true)]
    [DataRow(60, false)]
    [DataRow(-1, false)]
    public void MCP_frequencies_are_fixed(int frequency, bool valid)
        => Assert.AreEqual(valid, EndpointAlertSubscriptionRules.ValidateMcpFrequency(frequency) is null);

    [TestMethod]
    public void MCP_event_types_must_be_the_endpoints_own()
    {
        var rules = Rules();

        Assert.IsNull(rules.ValidateEndpointEventTypes(Endpoint, null));
        Assert.IsNull(rules.ValidateEndpointEventTypes(Endpoint, [nameof(RulesProduced), nameof(RulesConsumed).ToUpperInvariant()]));
        StringAssert.Contains(rules.ValidateEndpointEventTypes(Endpoint, [nameof(RulesProduced), "Other"]), "Other");
        Assert.IsNotNull(rules.ValidateEndpointEventTypes("unknown-endpoint", [nameof(RulesProduced)]));
    }

    [TestMethod]
    public void The_audit_data_holds_the_scheme_and_host_only_and_never_a_mail_address()
    {
        var data = EndpointAlertSubscriptionRules.AuditData(new AlertSubscriptionAudit(
            Endpoint, "sub-1", "mail;webhook", 300, ["A"],
            "https://agent.example.com:8443/api/triggers/secret-token?code=abc", EndpointAlertSubscriptionRules.McpChannel, "client-1", "onboarding"));

        using var json = System.Text.Json.JsonDocument.Parse(data);
        var root = json.RootElement;
        Assert.AreEqual("https://agent.example.com:8443", root.GetProperty("urlHost").GetString());
        Assert.AreEqual("sub-1", root.GetProperty("subscriptionId").GetString());
        Assert.AreEqual("mcp", root.GetProperty("channel").GetString());
        Assert.AreEqual("client-1", root.GetProperty("clientId").GetString());
        Assert.AreEqual("onboarding", root.GetProperty("reason").GetString());
        Assert.AreEqual(300, root.GetProperty("frequencySeconds").GetInt32());
        Assert.IsFalse(data.Contains("secret-token", System.StringComparison.Ordinal));
        Assert.IsFalse(data.Contains("code=abc", System.StringComparison.Ordinal));
        Assert.IsFalse(data.Contains('@', System.StringComparison.Ordinal));
        Assert.IsFalse(root.TryGetProperty("mail", out _));
        Assert.IsFalse(root.TryGetProperty("url", out _));
    }

    [TestMethod]
    public void The_audit_host_of_a_mail_subscription_is_null()
    {
        using var json = System.Text.Json.JsonDocument.Parse(EndpointAlertSubscriptionRules.AuditData(
            new AlertSubscriptionAudit(Endpoint, null, "mail", 0, null, null, EndpointAlertSubscriptionRules.UiChannel)));

        Assert.AreEqual(System.Text.Json.JsonValueKind.Null, json.RootElement.GetProperty("urlHost").ValueKind);
        Assert.AreEqual("ui", json.RootElement.GetProperty("channel").GetString());
    }

    public class RulesProduced : Event
    {
    }

    public class RulesConsumed : Event
    {
    }

    private sealed class RulesPlatform : IPlatform
    {
        public IEnumerable<IEndpoint> Endpoints => [new RulesEndpoint()];
        public IEnumerable<IEventType> EventTypes => [new EventType<RulesProduced>(), new EventType<RulesConsumed>()];
        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => [];
        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => [];
    }

    private sealed class RulesEndpoint : IEndpoint
    {
        public string Id => Endpoint;
        public string Name => Id;
        public string Description => string.Empty;
        public string Namespace => string.Empty;
        public string SecurityGroupName => string.Empty;
        public ISystem System => null!;
        public IEnumerable<IEventType> EventTypesProduced => [new EventType<RulesProduced>()];
        public IEnumerable<IEventType> EventTypesConsumed => [new EventType<RulesConsumed>()];
        public IEnumerable<IRoleAssignment> RoleAssignments => [];
    }
}
