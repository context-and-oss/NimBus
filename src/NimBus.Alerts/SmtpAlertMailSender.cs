using System;
using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace NimBus.Alerts;

/// <summary>
/// Sends endpoint alert mail over SMTP: Azure Communication Services, Microsoft 365, a SendGrid
/// relay, or Mailpit locally. Each delivery is bounded by <see cref="AlertMailOptions.Timeout"/>.
/// </summary>
public partial class SmtpAlertMailSender : IAlertMailSender
{
    private readonly AlertMailOptions _options;
    private readonly ILogger _logger;

    /// <summary>Creates a sender.</summary>
    /// <param name="options">The alert mail settings.</param>
    public SmtpAlertMailSender(AlertMailOptions options)
        : this(options, null)
    {
    }

    /// <summary>Creates a sender with diagnostic logging.</summary>
    /// <param name="options">The alert mail settings.</param>
    /// <param name="logger">Optional logger for delivery diagnostics.</param>
    public SmtpAlertMailSender(AlertMailOptions options, ILogger<SmtpAlertMailSender>? logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? NullLogger<SmtpAlertMailSender>.Instance;
    }

    /// <inheritdoc />
    public async Task SendAsync(AlertMail mail, CancellationToken cancellationToken = default)
    {
        using var message = BuildMessage(mail);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        var startedAt = Stopwatch.GetTimestamp();
        await DeliverAsync(message, timeout.Token).ConfigureAwait(false);
        LogAlertMailDelivered(_logger, _options.Smtp.Host ?? "unknown", _options.Smtp.Port, (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
    }

    /// <summary>Builds the SMTP message: a plain-text body with an HTML alternative.</summary>
    /// <param name="mail">The composed mail.</param>
    public MailMessage BuildMessage(AlertMail mail)
    {
        ArgumentNullException.ThrowIfNull(mail);

        var message = new MailMessage
        {
            From = new MailAddress(_options.From!, _options.FromName),
            Subject = mail.Subject,
            SubjectEncoding = Encoding.UTF8,
            Body = mail.TextBody,
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = false,
        };

        try
        {
            message.To.Add(new MailAddress(mail.To));
            message.AlternateViews.Add(
                AlternateView.CreateAlternateViewFromString(mail.HtmlBody, Encoding.UTF8, MediaTypeNames.Text.Html));
            return message;
        }
        catch
        {
            message.Dispose();
            throw;
        }
    }

    /// <summary>Hands the built message to the SMTP server. Virtual so tests can observe delivery.</summary>
    /// <param name="message">The built message.</param>
    /// <param name="cancellationToken">Cancels the delivery.</param>
    protected virtual async Task DeliverAsync(MailMessage message, CancellationToken cancellationToken)
    {
        using var client = new SmtpClient(_options.Smtp.Host, _options.Smtp.Port)
        {
            EnableSsl = _options.Smtp.UseSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network,
        };

        if (!string.IsNullOrEmpty(_options.Smtp.Username))
        {
            client.Credentials = new NetworkCredential(_options.Smtp.Username, _options.Smtp.Password);
        }

        await client.SendMailAsync(message, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Delivered alert email via SMTP {Host}:{Port} in {ElapsedMs} ms.")]
    private static partial void LogAlertMailDelivered(ILogger logger, string host, int port, long elapsedMs);
}
