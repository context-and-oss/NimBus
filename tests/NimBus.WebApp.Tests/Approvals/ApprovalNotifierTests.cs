#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Alerts;
using NimBus.MessageStore;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Services.AlertRules;
using NimBus.WebApp.Services.Approvals;

namespace NimBus.WebApp.Tests.Approvals;

/// <summary>
/// Spec 051 §3.7: a Teams webhook set in Settings is told about a new approval request, with a
/// link to the inbox and no payload or evidence; mail to the endpoint's alert subscribers is the
/// fallback.
/// </summary>
[TestClass]
public class ApprovalNotifierTests
{
    private const string Webhook = "https://example.webhook.office.com/webhookb2/secret-token";

    private static ApprovalRequest Request() => new()
    {
        RequestId = "0123456789abcdef0123456789abcdef",
        EndpointId = "CrmEndpoint",
        EventId = "evt-1",
        EventTypeId = "CustomerCorrected",
        MessageId = "err-1",
        Summary = "SUMMARY-FROM-THE-AGENT",
        Fields =
        [
            new ApprovalSuspectField { Path = "$.CountryCode", Reason = "REASON-FROM-THE-AGENT", EvidenceValue = "EVIDENCE-VALUE" },
        ],
        State = ApprovalRequestState.Pending,
        ExpiresAtUtc = new DateTime(2026, 12, 4, 9, 30, 0, DateTimeKind.Utc),
    };

    private static async Task<(InMemoryMessageStore Store, Handler Http, MailSender Mail, ApprovalNotifier Sut)> CreateAsync(
        string? webhook, bool mail = true, string? webAppUrl = "https://nimbus.example.com/")
    {
        var store = new InMemoryMessageStore();
        if (webhook is not null)
            Assert.IsTrue(await store.TrySetMcpAccessSettings(new McpAccessSettings { Revision = "r1", ApprovalWebhookUrl = webhook }, null));
        await store.SubscribeToEndpointNotification("CrmEndpoint", "ops@example.com", "mail", "author", string.Empty, [], string.Empty, 60);
        await store.SubscribeToEndpointNotification("CrmEndpoint", "OPS@example.com", "mail;webhook", "author", "https://hooks.example.com/x", [], string.Empty, 60);
        await store.SubscribeToEndpointNotification("CrmEndpoint", "hook@example.com", "webhook", "author", "https://hooks.example.com/y", [], string.Empty, 60);
        await store.SubscribeToEndpointNotification("ErpEndpoint", "erp@example.com", "mail", "author", string.Empty, [], string.Empty, 60);

        var handler = new Handler();
        var sender = new MailSender();
        var delivery = new AlertRuleDelivery(mail ? sender : null, null, null, webAppUrl);
        return (store, handler, sender, new ApprovalNotifier(store, store, delivery, new HttpClient(handler), NullLogger<ApprovalNotifier>.Instance));
    }

    [TestMethod]
    public async Task The_webhook_gets_a_card_with_the_endpoint_and_a_link_and_nobody_is_mailed()
    {
        var (_, http, mail, sut) = await CreateAsync(Webhook);

        await sut.NotifyAsync(Request(), origin: null);

        var post = http.Posts.Single();
        Assert.AreEqual(Webhook, post.Url);
        StringAssert.Contains(post.Body, "application/vnd.microsoft.card.adaptive", StringComparison.Ordinal);
        StringAssert.Contains(post.Body, "\"$schema\"", StringComparison.Ordinal);
        StringAssert.Contains(post.Body, "CrmEndpoint", StringComparison.Ordinal);
        StringAssert.Contains(post.Body, "CustomerCorrected", StringComparison.Ordinal);
        StringAssert.Contains(post.Body, "https://nimbus.example.com/Approvals?open=0123456789abcdef0123456789abcdef", StringComparison.Ordinal);
        AssertCarriesNothingFromTheCaller(post.Body);
        Assert.AreEqual(0, mail.Sent.Count);
    }

    [TestMethod]
    public async Task Without_a_webhook_the_endpoints_mail_subscribers_are_told_once_each()
    {
        var (_, http, mail, sut) = await CreateAsync(webhook: null);

        await sut.NotifyAsync(Request(), origin: null);

        Assert.AreEqual(0, http.Posts.Count);
        // The mail subscribers of this endpoint, whatever else their subscription holds; one mail per address.
        CollectionAssert.AreEqual(new[] { "ops@example.com" }, mail.Sent.Select(m => m.To.ToLowerInvariant()).ToList());
        var sent = mail.Sent.Single();
        StringAssert.Contains(sent.Subject, "CrmEndpoint", StringComparison.Ordinal);
        foreach (var body in new[] { sent.TextBody, sent.HtmlBody, sent.Subject })
            AssertCarriesNothingFromTheCaller(body);
        StringAssert.Contains(sent.TextBody, "https://nimbus.example.com/Approvals?open=0123456789abcdef0123456789abcdef", StringComparison.Ordinal);
        StringAssert.Contains(sent.HtmlBody, "href=\"https://nimbus.example.com/Approvals?open=0123456789abcdef0123456789abcdef\"", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Gone)]
    [DataRow(null, DisplayName = "the connection fails")]
    public async Task A_webhook_that_does_not_take_the_card_falls_back_to_mail(HttpStatusCode? answer)
    {
        var (_, http, mail, sut) = await CreateAsync(Webhook);
        http.Answer = answer;

        await sut.NotifyAsync(Request(), origin: null);

        Assert.AreEqual(1, http.Posts.Count);
        Assert.AreEqual(1, mail.Sent.Count);
    }

    [TestMethod]
    public async Task With_neither_a_webhook_nor_mail_nothing_is_sent_and_nothing_fails()
    {
        var (_, http, mail, sut) = await CreateAsync(webhook: null, mail: false);

        await sut.NotifyAsync(Request(), origin: null);

        Assert.AreEqual(0, http.Posts.Count);
        Assert.AreEqual(0, mail.Sent.Count);
    }

    [TestMethod]
    public async Task A_failing_mail_does_not_stop_the_others()
    {
        var (store, _, mail, sut) = await CreateAsync(webhook: null);
        await store.SubscribeToEndpointNotification("CrmEndpoint", "second@example.com", "mail", "author", string.Empty, [], string.Empty, 60);
        mail.FailFor = "ops@example.com";

        await sut.NotifyAsync(Request(), origin: null);

        CollectionAssert.AreEqual(new[] { "second@example.com" }, mail.Sent.Select(m => m.To).ToList());
    }

    [TestMethod]
    public void The_link_is_under_the_configured_url_else_under_the_host_that_took_the_request()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("nimbus.internal:8443");
        context.Request.PathBase = "/ops";

        Assert.AreEqual("https://nimbus.example.com/Approvals?open=abc", ApprovalNotifier.InboxLink("https://nimbus.example.com/", context.Request, "abc"));
        Assert.AreEqual("https://nimbus.internal:8443/ops/Approvals?open=abc", ApprovalNotifier.InboxLink(null, context.Request, "abc"));
        Assert.AreEqual("https://nimbus.internal:8443/ops/Approvals?open=abc", ApprovalNotifier.InboxLink(" ", context.Request, "abc"));
        Assert.IsNull(ApprovalNotifier.InboxLink(null, null, "abc"));
    }

    [TestMethod]
    public void A_card_without_a_link_has_no_action()
    {
        var card = ApprovalNotifier.Card(Request(), link: null);

        StringAssert.Contains(card, "\"actions\":[]", StringComparison.Ordinal);
        AssertCarriesNothingFromTheCaller(card);
    }

    // The summary, the reasons and the evidence are shown only to people who may act on the
    // endpoint, after they sign in: a channel or a mailbox is wider than that.
    private static void AssertCarriesNothingFromTheCaller(string text)
    {
        foreach (var secret in new[] { "SUMMARY-FROM-THE-AGENT", "REASON-FROM-THE-AGENT", "EVIDENCE-VALUE", "evt-1", "$.CountryCode" })
            Assert.IsFalse(text.Contains(secret, StringComparison.Ordinal), $"'{secret}' in: {text}");
    }

    private sealed class Handler : HttpMessageHandler
    {
        public List<(string Url, string Body)> Posts { get; } = [];

        /// <summary>The status to answer; null throws as a failed connection does.</summary>
        public HttpStatusCode? Answer { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Posts.Add((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
            return Answer is { } status ? new HttpResponseMessage(status) : throw new HttpRequestException("Connection refused.");
        }
    }

    private sealed class MailSender : IAlertMailSender
    {
        public List<AlertMail> Sent { get; } = [];

        public string? FailFor { get; set; }

        public Task SendAsync(AlertMail mail, CancellationToken cancellationToken = default)
        {
            if (string.Equals(mail.To, FailFor, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The mail server refused it.");
            Sent.Add(mail);
            return Task.CompletedTask;
        }
    }
}
