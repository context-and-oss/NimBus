#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Alerts;
using NimBus.MessageStore;

namespace NimBus.Alerts.Tests;

[TestClass]
public sealed class AlertSenderLoggingTests
{
    [TestMethod]
    public async Task AlertWebhookSender_LogsDebugOnSuccessAndWarningOnFailure()
    {
        var logger = new CapturingLogger<AlertWebhookSender>();
        var options = new AlertWebhookOptions
        {
            SigningKey = "test-signing-key-at-least-32-chars-long!",
            AllowPrivateNetworks = true,
            AllowInsecureHttp = true,
        };
        var handler = new StubHandler(HttpStatusCode.OK);
        using var sender = new AlertWebhookSender(options, new HttpClient(handler), credential: null, TimeProvider.System, logger);
        var webhook = new AlertWebhook(
            SubscriptionId: "sub-1",
            Url: new Uri("http://example.test/hook"),
            Context: new EndpointAlertContext
            {
                EndpointId = "Billing",
                EventId = "evt-1",
                SessionId = "sess-1",
                EventTypeId = "OrderPlaced",
                Status = ResolutionStatus.Failed,
                OccurredAtUtc = DateTimeOffset.UtcNow,
            });

        await sender.SendAsync(webhook);

        Assert.IsTrue(logger.Entries.Any(e => e.Level == LogLevel.Debug && e.Message.Contains("example.test", StringComparison.Ordinal)));

        handler.StatusCode = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsExactlyAsync<AlertWebhookDeliveryException>(() => sender.SendAsync(webhook));

        Assert.IsTrue(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("503", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task SmtpAlertMailSender_LogsDebugOnDeliveryWithoutExposingRecipient()
    {
        var logger = new CapturingLogger<SmtpAlertMailSender>();
        var options = new AlertMailOptions
        {
            From = "alerts@example.test",
            Smtp = new AlertSmtpOptions { Host = "smtp.example.test", Port = 587 },
        };
        var sender = new FakeSmtpSender(options, logger);

        await sender.SendAsync(new AlertMail("operator@example.test", "Alert", "text", "<p>html</p>"));

        var debug = logger.Entries.Single(e => e.Level == LogLevel.Debug);
        StringAssert.Contains(debug.Message, "smtp.example.test", StringComparison.Ordinal);
        Assert.IsFalse(debug.Message.Contains("operator@example.test", StringComparison.Ordinal), "Mail delivery log must not leak recipient email PII.");
    }

    private sealed class FakeSmtpSender(AlertMailOptions options, ILogger<SmtpAlertMailSender> logger)
        : SmtpAlertMailSender(options, logger)
    {
        protected override Task DeliverAsync(MailMessage message, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StubHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        public HttpStatusCode StatusCode { get; set; } = statusCode;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(StatusCode));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception, formatter(state, exception)));
    }
}
