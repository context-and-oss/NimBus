#pragma warning disable CA1707, CA2007
#pragma warning disable CA1861

using McMaster.Extensions.CommandLineUtils;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>The <c>--alert-mail-*</c> options shared by <c>nb infra apply</c> and <c>nb setup</c>.</summary>
[TestClass]
public sealed class AlertMailSelectionTests
{
    private static AlertMailDeployment? Parse(
        string? smtpHost = null,
        string? from = null,
        string? smtpPort = null,
        string? smtpUseSsl = null,
        string? smtpUsername = null,
        string? webAppUrl = null,
        string? smtpPassword = null)
        => AlertMailSelection.Parse(smtpHost, from, smtpPort, smtpUseSsl, smtpUsername, webAppUrl, smtpPassword);

    [TestMethod]
    public void No_options_leave_alert_mail_off()
        => Assert.IsNull(Parse());

    [TestMethod]
    public void A_password_alone_does_not_turn_alert_mail_on()
        => Assert.IsNull(Parse(smtpPassword: "secret"));

    [TestMethod]
    public void Host_and_sender_turn_alert_mail_on_with_template_defaults()
    {
        var mail = Parse(smtpHost: " smtp.azurecomm.net ", from: "alerts@contoso.example");

        Assert.AreEqual(new AlertMailDeployment("smtp.azurecomm.net", "alerts@contoso.example"), mail);
    }

    [TestMethod]
    public void Every_option_is_carried()
    {
        var mail = Parse("smtp.example.com", "alerts@contoso.example", "2525", "false", "nimbus", "https://ops.contoso.example", "secret");

        Assert.AreEqual(
            new AlertMailDeployment("smtp.example.com", "alerts@contoso.example", 2525, false, "nimbus", "secret", "https://ops.contoso.example"),
            mail);
    }

    [TestMethod]
    [DataRow("smtp.example.com", null)]
    [DataRow(null, "alerts@contoso.example")]
    public void Host_and_sender_are_required_together(string? smtpHost, string? from)
    {
        var error = Assert.ThrowsExactly<CommandException>(() => Parse(smtpHost: smtpHost, from: from));

        Assert.Contains("--alert-mail-smtp-host", error.Message, StringComparison.Ordinal);
        Assert.Contains("--alert-mail-from", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("2525", null, null, null)]
    [DataRow(null, "true", null, null)]
    [DataRow(null, null, "nimbus", null)]
    [DataRow(null, null, null, "https://ops.contoso.example")]
    public void Other_alert_mail_options_need_a_host_and_sender(string? smtpPort, string? smtpUseSsl, string? smtpUsername, string? webAppUrl)
        => Assert.ThrowsExactly<CommandException>(() => Parse(smtpPort: smtpPort, smtpUseSsl: smtpUseSsl, smtpUsername: smtpUsername, webAppUrl: webAppUrl));

    [TestMethod]
    [DataRow("not an address")]
    [DataRow("alerts@")]
    public void An_invalid_sender_is_rejected(string from)
    {
        var error = Assert.ThrowsExactly<CommandException>(() => Parse(smtpHost: "smtp.example.com", from: from));

        Assert.Contains("--alert-mail-from", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("65536")]
    [DataRow("smtp")]
    public void An_invalid_port_is_rejected(string port)
        => Assert.ThrowsExactly<CommandException>(() => Parse(smtpHost: "smtp.example.com", from: "alerts@contoso.example", smtpPort: port));

    [TestMethod]
    [DataRow("TRUE", true)]
    [DataRow("false", false)]
    public void Use_ssl_accepts_true_or_false(string value, bool expected)
        => Assert.AreEqual(expected, Parse(smtpHost: "smtp.example.com", from: "alerts@contoso.example", smtpUseSsl: value)!.SmtpUseSsl);

    [TestMethod]
    public void Use_ssl_rejects_anything_else()
        => Assert.ThrowsExactly<CommandException>(() => Parse(smtpHost: "smtp.example.com", from: "alerts@contoso.example", smtpUseSsl: "yes"));

    [TestMethod]
    [DataRow("/relative")]
    [DataRow("ftp://ops.contoso.example")]
    public void A_WebApp_url_must_be_absolute_http(string url)
        => Assert.ThrowsExactly<CommandException>(() => Parse(smtpHost: "smtp.example.com", from: "alerts@contoso.example", webAppUrl: url));
}
