#pragma warning disable CA1707, CA1515, CA2007
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.Alerts.Tests;

/// <summary>
/// <see cref="AlertWebhookOptions.CarriesBearerToken"/> decides exactly as the sender's
/// <see cref="AlertWebhookBearerToken.Covers"/>, so the WebApp and the Resolver agree on which
/// URLs get a token, and <see cref="AlertWebhookOptions.GetBearerTokenPrefixes"/> never returns an
/// audience.
/// </summary>
[TestClass]
public class AlertWebhookOptionsBearerTests
{
    private static AlertWebhookOptions Options() => new()
    {
        BearerTokens =
        {
            new AlertWebhookBearerToken { UrlPrefix = "https://agent.example.com/api/triggers", Audience = "https://azuresre.dev" },
            new AlertWebhookBearerToken { UrlPrefix = "https://other.example.com/hooks/", Audience = "api://other" },
            new AlertWebhookBearerToken { UrlPrefix = "http://insecure.example.com/", Audience = "api://insecure" },
            new AlertWebhookBearerToken { UrlPrefix = null, Audience = "api://none" },
        },
    };

    [TestMethod]
    [DataRow("https://agent.example.com/api/triggers", true)]
    [DataRow("https://agent.example.com/api/triggers/abc", true)]
    [DataRow("https://AGENT.example.com/api/triggers/abc?x=1", true)]
    [DataRow("https://other.example.com/hooks/x", true)]
    [DataRow("https://agent.example.com/api/triggersevil/abc", false)]
    [DataRow("https://agent.example.com/other", false)]
    [DataRow("https://agent.example.com:8443/api/triggers/abc", false)]
    [DataRow("https://evil.example.com/api/triggers/abc", false)]
    [DataRow("https://agent.example.com.evil.example/api/triggers/abc", false)]
    [DataRow("http://agent.example.com/api/triggers/abc", false)]
    [DataRow("http://insecure.example.com/x", false)]
    [DataRow("https://user:pass@agent.example.com/api/triggers/abc", true)]
    [DataRow("https://agent.example.com/api/triggers/%2e%2e/admin", false)]
    [DataRow("https://agent.example.com/api/triggers/..%2fadmin", false)]
    [DataRow("https://agent.example.com/api/triggers/..%5cadmin", false)]
    public void CarriesBearerToken_matches_Covers(string url, bool expected)
    {
        var options = Options();
        var uri = new Uri(url);

        var covers = options.BearerTokens.Any(entry => entry.Covers(uri));

        Assert.AreEqual(covers, options.CarriesBearerToken(uri), "CarriesBearerToken must decide as Covers does.");
        Assert.AreEqual(expected, options.CarriesBearerToken(uri));
    }

    [TestMethod]
    public void CarriesBearerToken_is_false_for_null_or_no_prefixes()
    {
        Assert.IsFalse(Options().CarriesBearerToken(null));
        Assert.IsFalse(new AlertWebhookOptions().CarriesBearerToken(new Uri("https://agent.example.com/api/triggers")));
    }

    [TestMethod]
    public void GetBearerTokenPrefixes_returns_valid_prefixes_and_never_audiences()
    {
        var options = Options();
        options.BearerTokens.Add(new AlertWebhookBearerToken { UrlPrefix = "  https://trimmed.example.com/x  ", Audience = "api://trimmed" });

        var prefixes = options.GetBearerTokenPrefixes();

        CollectionAssert.AreEqual(
            new[] { "https://agent.example.com/api/triggers", "https://other.example.com/hooks/", "https://trimmed.example.com/x" },
            prefixes.ToArray());
        Assert.IsFalse(prefixes.Any(p => p.Contains("azuresre", StringComparison.Ordinal) || p.StartsWith("api://", StringComparison.Ordinal)));
    }
}
