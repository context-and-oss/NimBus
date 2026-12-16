using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using NimBus.Alerts;
using NimBus.Core;
using NimBus.MessageStore.States;

namespace NimBus.WebApp.Services;

/// <summary>
/// The rules for an endpoint alert subscription, shared by the REST API and MCP so the same input
/// gets the same answer: the type, mail, frequency and webhook URL checks, the bearer-prefix test,
/// and the data an audit row records. MCP adds its own, stricter checks on top (webhook only, a
/// bearer-token prefix, fixed frequencies and the endpoint's own event types).
/// </summary>
public sealed class EndpointAlertSubscriptionRules
{
    /// <summary>The audit channel of a change made in the Web UI or over REST.</summary>
    public const string UiChannel = "ui";

    /// <summary>The audit channel of a change made over MCP.</summary>
    public const string McpChannel = "mcp";

    /// <summary>The frequencies, in seconds, a subscription made over MCP may have: the Web UI's set plus 0.</summary>
    public static readonly IReadOnlyList<int> McpFrequencies = [0, 300, 900, 3600, 86400, 604800];

    private readonly IPlatform _platform;

    /// <summary>Creates the rules.</summary>
    /// <param name="platform">The platform catalog, for the endpoint's event types.</param>
    /// <param name="options">The WebApp's copy of the alert webhook settings.</param>
    public EndpointAlertSubscriptionRules(IPlatform platform, AlertWebhookOptions options)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(options);
        _platform = platform;
        Options = options;
    }

    /// <summary>The alert webhook settings the rules read.</summary>
    public AlertWebhookOptions Options { get; }

    /// <summary>Whether webhook subscriptions can be made: a signing key is set.</summary>
    public bool WebhooksConfigured => Options.IsConfigured;

    /// <summary>Binds <see cref="AlertWebhookOptions"/> from <paramref name="configuration"/>, or the defaults when it has none.</summary>
    /// <param name="configuration">The application configuration.</param>
    public static AlertWebhookOptions OptionsFrom(IConfiguration? configuration)
        => configuration?.GetSection(AlertWebhookOptions.SectionName).Get<AlertWebhookOptions>() ?? new AlertWebhookOptions();

    /// <summary>
    /// Null when a subscription of <paramref name="type"/> may be stored; otherwise why not. These
    /// are the REST API's checks, also applied over MCP.
    /// </summary>
    /// <param name="type">The type as sent: mail, teams, webhook, or several separated by semicolons.</param>
    /// <param name="mail">The mail address, needed for mail and Teams.</param>
    /// <param name="frequencySeconds">The least time between two alerts, in seconds.</param>
    /// <param name="url">The webhook URL, needed for a webhook.</param>
    /// <param name="types">The parsed types, when the type is valid.</param>
    public string? Validate(string? type, string? mail, int frequencySeconds, string? url, out IReadOnlyList<string> types)
    {
        if (!EndpointSubscriptionTypes.TryParse(type, out types))
            return "type must be mail, webhook, or both separated by a semicolon.";

        var needsMail = types.Contains(EndpointSubscriptionTypes.Mail) || types.Contains(EndpointSubscriptionTypes.Teams);
        if (needsMail && !MailAddress.TryCreate(mail, out _))
            return "mail must be a mail address.";

        if (frequencySeconds < 0)
            return "frequency must be zero or a number of seconds.";

        if (types.Contains(EndpointSubscriptionTypes.Webhook))
        {
            if (!WebhooksConfigured)
                return $"Alert webhooks are not configured on this deployment ({AlertWebhookOptions.SectionName}:SigningKey).";

            if (!EndpointAlertWebhook.IsValidUrl(url, Options.AllowInsecureHttp))
                return $"url must be an absolute https URL without user information, at most {EndpointAlertWebhook.MaxUrlLength} characters.";
        }

        return null;
    }

    /// <summary>
    /// Whether a webhook request to <paramref name="url"/> carries the sender's Entra bearer token,
    /// by the test the Resolver applies.
    /// </summary>
    /// <param name="url">The webhook URL.</param>
    public bool CarriesBearerToken(string? url)
        => Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && Options.CarriesBearerToken(uri);

    /// <summary>
    /// Null when <paramref name="url"/> may be the URL of a webhook subscription made over MCP: a
    /// valid webhook URL at or below a bearer-token prefix. Otherwise why not, naming the accepted
    /// prefixes.
    /// </summary>
    /// <param name="url">The webhook URL.</param>
    public string? ValidateMcpWebhookUrl(string? url)
    {
        if (!EndpointAlertWebhook.IsValidUrl(url, Options.AllowInsecureHttp))
            return $"url must be an absolute https URL without user information, at most {EndpointAlertWebhook.MaxUrlLength} characters.";

        if (!CarriesBearerToken(url))
        {
            var prefixes = Options.GetBearerTokenPrefixes();
            return prefixes.Count == 0
                ? $"No webhook URL prefix carries a bearer token on this deployment ({AlertWebhookOptions.SectionName}:BearerTokens), so no subscription can be made over MCP."
                : $"url must be at or below one of these prefixes: {string.Join(", ", prefixes)}.";
        }

        return null;
    }

    /// <summary>Null when <paramref name="frequencySeconds"/> is one of <see cref="McpFrequencies"/>; otherwise why not.</summary>
    /// <param name="frequencySeconds">The least time between two alerts, in seconds.</param>
    public static string? ValidateMcpFrequency(int frequencySeconds)
        => McpFrequencies.Contains(frequencySeconds)
            ? null
            : $"frequencySeconds must be one of {string.Join(", ", McpFrequencies)}.";

    /// <summary>
    /// Null when every id in <paramref name="eventTypes"/> is an event type
    /// <paramref name="endpointId"/> produces or consumes on this platform; otherwise why not.
    /// </summary>
    /// <param name="endpointId">The endpoint.</param>
    /// <param name="eventTypes">The event type ids; none means all.</param>
    public string? ValidateEndpointEventTypes(string endpointId, IEnumerable<string>? eventTypes)
    {
        var endpoint = _platform.Endpoints.FirstOrDefault(e => string.Equals(e.Id, endpointId, StringComparison.OrdinalIgnoreCase));
        var known = new HashSet<string>(
            (endpoint?.EventTypesProduced ?? []).Concat(endpoint?.EventTypesConsumed ?? []).Select(t => t.Id),
            StringComparer.OrdinalIgnoreCase);
        var unknown = (eventTypes ?? []).Where(id => string.IsNullOrWhiteSpace(id) || !known.Contains(id.Trim())).ToList();
        return unknown.Count == 0
            ? null
            : $"eventTypes must be event types {endpointId} produces or consumes; unknown: {string.Join(", ", unknown)}.";
    }

    /// <summary>
    /// The data of an <c>AlertSubscriptionCreated</c> or <c>AlertSubscriptionDeleted</c> audit row,
    /// as JSON. It holds the webhook URL's scheme and host only, and never a mail address: endpoint
    /// Readers can search the audit, and a URL path or query may carry a token.
    /// </summary>
    /// <param name="audit">What the row records.</param>
    public static string AuditData(AlertSubscriptionAudit audit)
    {
        ArgumentNullException.ThrowIfNull(audit);
        return JsonSerializer.Serialize(new
        {
            endpointId = audit.EndpointId,
            subscriptionId = audit.SubscriptionId,
            type = audit.Type,
            frequencySeconds = audit.FrequencySeconds,
            eventTypes = audit.EventTypes ?? [],
            urlHost = UrlHost(audit.Url),
            channel = audit.Channel,
            clientId = audit.ClientId,
            reason = audit.Reason,
        });
    }

    /// <summary>The scheme and host (with a non-default port) of <paramref name="url"/>, or null when it is not an absolute URL.</summary>
    /// <param name="url">The webhook URL.</param>
    public static string? UrlHost(string? url)
        => Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
            ? uri.GetLeftPart(UriPartial.Scheme) + uri.Host + (uri.IsDefaultPort ? string.Empty : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))
            : null;
}

/// <summary>What an alert subscription audit row records. See <see cref="EndpointAlertSubscriptionRules.AuditData"/>.</summary>
/// <param name="EndpointId">The endpoint.</param>
/// <param name="SubscriptionId">The subscription id; deletes only, since the store assigns it after the audit on create.</param>
/// <param name="Type">The subscription type.</param>
/// <param name="FrequencySeconds">The least time between two alerts, in seconds.</param>
/// <param name="EventTypes">The event types the subscription is limited to; none means all.</param>
/// <param name="Url">The webhook URL. Only its scheme and host are recorded.</param>
/// <param name="Channel"><see cref="EndpointAlertSubscriptionRules.UiChannel"/> or <see cref="EndpointAlertSubscriptionRules.McpChannel"/>.</param>
/// <param name="ClientId">The MCP client application; null for the Web UI.</param>
/// <param name="Reason">Why the caller made the change, when given.</param>
public sealed record AlertSubscriptionAudit(
    string EndpointId,
    string? SubscriptionId,
    string? Type,
    int FrequencySeconds,
    IReadOnlyList<string>? EventTypes,
    string? Url,
    string Channel,
    string? ClientId = null,
    string? Reason = null);
