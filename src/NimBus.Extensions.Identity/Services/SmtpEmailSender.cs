using System.Net;
using System.Net.Mail;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.Extensions.Logging;

namespace NimBus.Extensions.Identity.Services;

/// <summary>
/// Sends emails via SMTP for account confirmation and password reset.
/// </summary>
public partial class SmtpEmailSender : IEmailSender
{
    private readonly SmtpOptions _options;
    private readonly ILogger<SmtpEmailSender> _logger;

    public SmtpEmailSender(NimBusIdentityOptions identityOptions, ILogger<SmtpEmailSender> logger)
    {
        _options = identityOptions.Smtp;
        _logger = logger;
    }

    public async Task SendEmailAsync(string email, string subject, string htmlMessage)
    {
        if (string.IsNullOrEmpty(_options.Host))
        {
            LogSmtpNotConfigured(_logger, MaskEmail(email), subject);
            return;
        }

        using var client = new SmtpClient(_options.Host, _options.Port)
        {
            EnableSsl = _options.UseSsl,
            Credentials = string.IsNullOrEmpty(_options.Username)
                ? null
                : new NetworkCredential(_options.Username, _options.Password)
        };

        var message = new MailMessage
        {
            From = new MailAddress(_options.FromAddress, _options.FromName),
            Subject = subject,
            Body = htmlMessage,
            IsBodyHtml = true
        };
        message.To.Add(email);

        await client.SendMailAsync(message);
        LogEmailSent(_logger, MaskEmail(email), subject);
    }

    internal static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.IndexOfAny(['\r', '\n']) >= 0)
            return "***";

        var parts = email.Split([',', ';'], StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Any(string.IsNullOrEmpty))
            return "***";

        var masked = new string[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!MailAddress.TryCreate(parts[i], out var address)
                || string.IsNullOrEmpty(address.User)
                || string.IsNullOrEmpty(address.Host))
            {
                return "***";
            }

            masked[i] = address.User.Length <= 1
                ? $"***@{address.Host}"
                : $"{address.User[0]}***@{address.Host}";
        }

        return string.Join(", ", masked);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "SMTP not configured. Email to {MaskedRecipient} with subject '{Subject}' was not sent. Configure NimBusIdentity:Smtp to enable email delivery.")]
    private static partial void LogSmtpNotConfigured(ILogger logger, string maskedRecipient, string subject);

    [LoggerMessage(Level = LogLevel.Information, Message = "Email sent to {MaskedRecipient}: {Subject}")]
    private static partial void LogEmailSent(ILogger logger, string maskedRecipient, string subject);
}
