using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using NimBus.Alerts;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.WebApp.Services.AlertRules;

namespace NimBus.WebApp.Services.Approvals;

/// <summary>Tells people that an approval request waits for them (Spec 051 §3.7).</summary>
public interface IApprovalNotifier
{
    /// <summary>
    /// Tells people about <paramref name="request"/>. Best-effort: a person who is not told still
    /// finds the request in the inbox.
    /// </summary>
    /// <param name="request">The request that was filed.</param>
    /// <param name="origin">The request that filed it, for the link when no WebApp URL is configured.</param>
    /// <param name="cancellationToken">Cancels the delivery.</param>
    Task NotifyAsync(ApprovalRequest request, HttpRequest? origin, CancellationToken cancellationToken = default);
}

/// <summary>
/// Posts a card to the Teams webhook a site Owner set in Settings → MCP access; without one, or
/// when the post fails, mails the endpoint's mail subscribers when alert mail is configured. The
/// message names the endpoint and the event type and links to the inbox. It never carries the
/// caller's summary, a payload or an evidence value: those are shown only to people who may act on
/// the endpoint, after they sign in.
/// </summary>
public sealed partial class ApprovalNotifier : IApprovalNotifier
{
    /// <summary>How long one delivery may take; a slow receiver must not hold up the caller.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly IEndpointMetadataStore _settings;
    private readonly ISubscriptionStore? _subscriptions;
    private readonly AlertRuleDelivery? _delivery;
    private readonly HttpClient _http;
    private readonly ILogger<ApprovalNotifier> _logger;

    /// <summary>Creates the notifier.</summary>
    /// <param name="settings">Holds the MCP access settings, with the webhook address.</param>
    /// <param name="subscriptions">The endpoint alert subscriptions, for the mail fallback.</param>
    /// <param name="delivery">The WebApp's alert channels, for the mail fallback and the WebApp's URL.</param>
    /// <param name="http">The client the card is posted with: no redirects, public addresses only.</param>
    /// <param name="logger">The logger.</param>
    public ApprovalNotifier(
        IEndpointMetadataStore settings,
        ISubscriptionStore? subscriptions,
        AlertRuleDelivery? delivery,
        HttpClient http,
        ILogger<ApprovalNotifier> logger)
    {
        _settings = settings;
        _subscriptions = subscriptions;
        _delivery = delivery;
        _http = http;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task NotifyAsync(ApprovalRequest request, HttpRequest? origin, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var link = InboxLink(_delivery?.WebAppUrl, origin, request.RequestId);

        var webhook = (await _settings.GetMcpAccessSettings().ConfigureAwait(false))?.ApprovalWebhookUrl;
        if (!string.IsNullOrWhiteSpace(webhook) && EndpointAlertWebhook.IsValidUrl(webhook) && await PostCardAsync(webhook, request, link, cancellationToken).ConfigureAwait(false))
            return;

        await MailSubscribersAsync(request, link, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The link to a request in the inbox: under the configured WebApp URL, else under the host that took the request.</summary>
    /// <param name="webAppUrl">The configured public URL of the WebApp, when there is one.</param>
    /// <param name="origin">The request that filed the approval request.</param>
    /// <param name="requestId">The approval request.</param>
    public static string? InboxLink(string? webAppUrl, HttpRequest? origin, string requestId)
    {
        var root = !string.IsNullOrWhiteSpace(webAppUrl)
            ? webAppUrl.TrimEnd('/')
            : origin is null ? null : $"{origin.Scheme}://{origin.Host}{origin.PathBase}";
        return root is null ? null : $"{root}/Approvals?open={Uri.EscapeDataString(requestId)}";
    }

    /// <summary>The Adaptive Card a Teams webhook takes, as JSON. It holds ids and the link only.</summary>
    /// <param name="request">The request.</param>
    /// <param name="link">The link to the inbox, when known.</param>
    public static string Card(ApprovalRequest request, string? link)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = new object[]
        {
            new { type = "TextBlock", weight = "Bolder", size = "Medium", wrap = true, text = "NimBus: an approval request is waiting" },
            new
            {
                type = "TextBlock",
                wrap = true,
                text = "An agent flagged fields of a failed message as wrong. A person supplies the corrected values and decides; nothing is sent until then.",
            },
            new
            {
                type = "FactSet",
                facts = new object[]
                {
                    new { title = "Endpoint", value = request.EndpointId },
                    new { title = "Event type", value = request.EventTypeId },
                    new { title = "Fields", value = request.Fields.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                    new { title = "Expires (UTC)", value = request.ExpiresAtUtc.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) },
                },
            },
        };
        var content = new
        {
            type = "AdaptiveCard",
            version = "1.4",
            body,
            actions = link is null ? [] : new object[] { new { type = "Action.OpenUrl", title = "Open the Approvals inbox", url = link } },
        };
        // The "$schema" member needs a name C# cannot spell, so the card is wrapped by hand.
        var card = Newtonsoft.Json.Linq.JObject.FromObject(content);
        card.AddFirst(new Newtonsoft.Json.Linq.JProperty("$schema", "http://adaptivecards.io/schemas/adaptive-card.json"));
        return JsonConvert.SerializeObject(new
        {
            type = "message",
            attachments = new object[] { new { contentType = "application/vnd.microsoft.card.adaptive", content = card } },
        });
    }

    private async Task<bool> PostCardAsync(string webhook, ApprovalRequest request, string? link, CancellationToken cancellationToken)
    {
        // The address is a credential for its channel: only its host is ever logged.
        var host = new Uri(webhook).Host;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            using var content = new StringContent(Card(request, link), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(new Uri(webhook), content, timeout.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return true;

            LogWebhookRefused(_logger, host, (int)response.StatusCode, request.RequestId);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or AlertWebhookBlockedException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested)
                throw;
            LogWebhookFailed(_logger, ex, host, request.RequestId);
        }

        return false;
    }

    private async Task MailSubscribersAsync(ApprovalRequest request, string? link, CancellationToken cancellationToken)
    {
        if (_subscriptions is null || _delivery is not { CanSendMail: true })
            return;

        var recipients = (await _subscriptions.GetSubscriptionsOnEndpoint(request.EndpointId).ConfigureAwait(false) ?? [])
            .Where(s => EndpointSubscriptionTypes.Includes(s.Type, EndpointSubscriptionTypes.Mail) && !string.IsNullOrWhiteSpace(s.Mail))
            .Select(s => s.Mail!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToList();

        foreach (var recipient in recipients)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(Timeout);
                await _delivery.SendMailAsync(Mail(recipient, request, link), timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogMailFailed(_logger, ex, request.RequestId);
            }
        }
    }

    /// <summary>The mail one subscriber gets. It holds ids and the link only.</summary>
    /// <param name="to">The recipient.</param>
    /// <param name="request">The request.</param>
    /// <param name="link">The link to the inbox, when known.</param>
    public static AlertMail Mail(string to, ApprovalRequest request, string? link)
    {
        ArgumentNullException.ThrowIfNull(request);
        var endpoint = OneLine(request.EndpointId);
        var subject = $"NimBus: an approval request is waiting on {endpoint}";
        var expires = request.ExpiresAtUtc.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var text = new StringBuilder()
            .AppendLine("An agent flagged fields of a failed message as wrong. A person supplies the corrected values and decides; nothing is sent until then.")
            .AppendLine()
            .AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Endpoint: {endpoint}")
            .AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Event type: {OneLine(request.EventTypeId)}")
            .AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Fields: {request.Fields.Count}")
            .AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Expires (UTC): {expires}");
        if (link is not null)
            text.AppendLine().AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Open the Approvals inbox: {link}");

        var html = new StringBuilder()
            .Append("<p>An agent flagged fields of a failed message as wrong. A person supplies the corrected values and decides; nothing is sent until then.</p>")
            .Append("<table>")
            .Append(System.Globalization.CultureInfo.InvariantCulture, $"<tr><td>Endpoint</td><td>{WebUtility.HtmlEncode(endpoint)}</td></tr>")
            .Append(System.Globalization.CultureInfo.InvariantCulture, $"<tr><td>Event type</td><td>{WebUtility.HtmlEncode(OneLine(request.EventTypeId))}</td></tr>")
            .Append(System.Globalization.CultureInfo.InvariantCulture, $"<tr><td>Fields</td><td>{request.Fields.Count}</td></tr>")
            .Append(System.Globalization.CultureInfo.InvariantCulture, $"<tr><td>Expires (UTC)</td><td>{expires}</td></tr>")
            .Append("</table>");
        if (link is not null)
            html.Append(System.Globalization.CultureInfo.InvariantCulture, $"<p><a href=\"{WebUtility.HtmlEncode(link)}\">Open the Approvals inbox</a></p>");

        return new AlertMail(to, subject, html.ToString(), text.ToString());
    }

    private static string OneLine(string? value)
        => (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');

    [LoggerMessage(Level = LogLevel.Warning, Message = "The approval notification webhook on {Host} answered {StatusCode} for request {RequestId}; falling back to mail")]
    private static partial void LogWebhookRefused(ILogger logger, string host, int statusCode, string requestId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Posting to the approval notification webhook on {Host} failed for request {RequestId}; falling back to mail")]
    private static partial void LogWebhookFailed(ILogger logger, Exception exception, string host, string requestId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mailing a subscriber about approval request {RequestId} failed")]
    private static partial void LogMailFailed(ILogger logger, Exception exception, string requestId);
}
