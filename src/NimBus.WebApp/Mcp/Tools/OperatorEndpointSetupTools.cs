using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NimBus.Alerts;
using NimBus.Core;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Mcp.Tools;

/// <summary>
/// Endpoint setup tools for a person's agent with Owner on the endpoint (or site Owner):
/// ownership metadata and bearer-authenticated webhook alert subscriptions. Never available to
/// unattended workloads or MCP agent keys; no webhook signing secret is ever derived or returned.
/// </summary>
[McpServerToolType]
public sealed class OperatorEndpointSetupTools
{
    /// <summary>Longest reason accepted on endpoint setup mutations.</summary>
    public const int MaxReasonLength = 500;

    private readonly IPlatform _platform;
    private readonly OperatorEndpointCatalog _catalog;
    private readonly OperatorActionAccess _access;
    private readonly OperatorMutationLimiter _limiter;
    private readonly IEndpointMetadataStore _metadataStore;
    private readonly ISubscriptionStore _subscriptionStore;
    private readonly EndpointOwnershipEditor _ownershipEditor;
    private readonly EndpointAlertSubscriptionRules _subscriptionRules;
    private readonly IEndpointAuthorizationService _authorization;
    private readonly IAuditLogService _audit;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly McpOperatorRuntime _runtime;

    /// <summary>Creates the endpoint setup tools for one request.</summary>
    public OperatorEndpointSetupTools(
        IPlatform platform,
        OperatorEndpointCatalog catalog,
        OperatorActionAccess access,
        OperatorMutationLimiter limiter,
        IEndpointMetadataStore metadataStore,
        ISubscriptionStore subscriptionStore,
        EndpointOwnershipEditor ownershipEditor,
        EndpointAlertSubscriptionRules subscriptionRules,
        IEndpointAuthorizationService authorization,
        IAuditLogService audit,
        IHttpContextAccessor httpContextAccessor,
        McpOperatorRuntime runtime)
    {
        _platform = platform;
        _catalog = catalog;
        _access = access;
        _limiter = limiter;
        _metadataStore = metadataStore;
        _subscriptionStore = subscriptionStore;
        _ownershipEditor = ownershipEditor;
        _subscriptionRules = subscriptionRules;
        _authorization = authorization;
        _audit = audit;
        _httpContextAccessor = httpContextAccessor;
        _runtime = runtime;
    }

    /// <summary>Updates an endpoint's ownership metadata by partial merge with optimistic version check.</summary>
    [McpServerTool(Name = "nimbus_set_endpoint_ownership", Title = "Set NimBus endpoint ownership", ReadOnly = false, Idempotent = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Updates an endpoint's ownership metadata by partial merge: omitted fields keep their stored value, explicit null clears a field, and a list replaces the whole list. Requires the ownershipVersion from nimbus_get_endpoint, the delegated nimbus.setup scope, Owner on the endpoint (or site Owner) and the Set up endpoints switch. Show the change and ask the user before calling.")]
    public async Task<SetEndpointOwnershipResult> SetEndpointOwnershipAsync(
        RequestContext<CallToolRequestParams> request,
        [Description("Endpoint id, as returned by nimbus_list_endpoints.")] string endpointId,
        [Description("ownershipVersion from nimbus_get_endpoint: the state you decided on.")] string ownershipVersion,
        [Description("Why you are changing ownership, 1-500 characters. Recorded in the audit log.")] string reason,
        [Description("The owner's name. Omit to keep stored value; pass null to clear.")] string? owner = null,
        [Description("The owning team. Omit to keep stored value; pass null to clear.")] string? team = null,
        [Description("The owner's email address. Omit to keep stored value; pass null to clear.")] string? email = null,
        [Description("Technical contacts; replaces the whole list. Omit to keep stored value; pass null to clear.")] TechnicalContactInput?[]? technicalContacts = null,
        [Description("The business system the adapter integrates. Omit to keep stored value; pass null to clear.")] string? sourceSystem = null,
        [Description("The adapter's source repository URL. Omit to keep stored value; pass null to clear.")] string? repositoryUrl = null,
        [Description("The issue tracker link template with {ticketId}. Omit to keep stored value; pass null to clear.")] string? ticketLinkTemplate = null,
        [Description("The adapter's read-only MCP server URL. Omit to keep stored value; pass null to clear.")] string? adapterMcpUrl = null,
        [Description("Record bindings; replaces the whole list. Omit to keep stored value; pass null to clear.")] RecordBindingInput?[]? recordBindings = null,
        [Description("Correctable field settings; replaces the whole list. Omit to keep stored value; pass null to clear.")] CorrectionSettingInput?[]? correctionSettings = null,
        [Description("Hours before an approval request expires (1-168). Omit to keep stored value; pass null to clear.")] int? approvalExpiryHours = null)
    {
        var endpoint = await RequireSetupEndpointAsync(OperatorAction.SetEndpointOwnership, endpointId).ConfigureAwait(false);
        var http = Http();
        _limiter.Acquire(http);

        var trimmedReason = RequireReason(reason);
        if (string.IsNullOrWhiteSpace(ownershipVersion))
            throw OperatorToolErrors.InvalidArgument("ownershipVersion is required. Read the endpoint with nimbus_get_endpoint first.");

        var existing = await _metadataStore.GetEndpointMetadata(endpoint).ConfigureAwait(false);
        var currentVersion = EndpointOwnershipEditor.Version(existing);
        if (!string.Equals(currentVersion, ownershipVersion.Trim(), StringComparison.Ordinal))
            throw OperatorToolErrors.StaleEndpoint($"Ownership for endpoint '{endpoint}' changed since you read it.");

        var arguments = request.Params?.Arguments;
        bool Has(string key) => arguments is not null && arguments.ContainsKey(key);

        var patch = new EndpointOwnershipPatch
        {
            Owner = Has("owner") ? PatchValue.Set(owner) : default,
            Team = Has("team") ? PatchValue.Set(team) : default,
            Email = Has("email") ? PatchValue.Set(email) : default,
            TechnicalContacts = Has("technicalContacts")
                ? PatchValue.Set<IReadOnlyList<TechnicalContact>?>(technicalContacts?
                    .Select(c => c is null ? null! : new TechnicalContact { Name = c.Name!, Email = c.Email! })
                    .ToList())
                : default,
            SourceSystem = Has("sourceSystem") ? PatchValue.Set(sourceSystem) : default,
            RepositoryUrl = Has("repositoryUrl") ? PatchValue.Set(repositoryUrl) : default,
            TicketLinkTemplate = Has("ticketLinkTemplate") ? PatchValue.Set(ticketLinkTemplate) : default,
            AdapterMcpUrl = Has("adapterMcpUrl") ? PatchValue.Set(adapterMcpUrl) : default,
            RecordBindings = Has("recordBindings")
                ? PatchValue.Set<IReadOnlyList<RecordBinding>?>(recordBindings?
                    .Select(b => b is null ? null! : new RecordBinding { EventTypeId = b.EventTypeId!, PayloadPath = b.PayloadPath!, Entity = b.Entity! })
                    .ToList())
                : default,
            CorrectionSettings = Has("correctionSettings")
                ? PatchValue.Set<IReadOnlyList<CorrectionSetting>?>(correctionSettings?
                    .Select(s => s is null ? null! : new CorrectionSetting
                    {
                        EventTypeId = s.EventTypeId!,
                        PayloadPath = s.PayloadPath!,
                        EvidenceRecordPath = s.EvidenceRecordPath,
                        EvidenceField = s.EvidenceField,
                    })
                    .ToList())
                : default,
            ApprovalExpiryHours = Has("approvalExpiryHours") ? PatchValue.Set(approvalExpiryHours) : default,
        };

        var merged = EndpointOwnershipEditor.Merge(endpoint, existing, patch).Merged;
        var write = _ownershipEditor.Prepare(merged, existing);
        if (write.Error is not null)
            throw OperatorToolErrors.InvalidArgument(write.Error);

        if (write.Unchanged)
            return new SetEndpointOwnershipResult(endpoint, OperatorMessageTools.ToOwnership(existing), currentVersion, [], true);

        var normalized = write.Normalized!;
        var clientId = McpCaller.From(http.User, _runtime.Mode).ClientId;
        try
        {
            await _audit.LogRequiredAuditAsync(
                MessageAuditType.UpdateEndpointMetadata,
                http,
                data: JsonSerializer.Serialize(new
                {
                    before = EndpointOwnershipEditor.Projection(existing),
                    after = EndpointOwnershipEditor.Projection(normalized),
                    channel = EndpointAlertSubscriptionRules.McpChannel,
                    clientId,
                    reason = trimmedReason,
                }),
                endpointId: endpoint).ConfigureAwait(false);
        }
        catch (AuditUnavailableException)
        {
            throw OperatorToolErrors.AuditUnavailable();
        }

        var saved = await EndpointMetadataWriter.TrySaveOwnershipAsync(
            _metadataStore,
            _ownershipEditor,
            endpoint,
            existing,
            normalized,
            patch).ConfigureAwait(false);
        if (!saved)
        {
            throw OperatorToolErrors.StaleEndpoint($"Ownership for endpoint '{endpoint}' changed since you read it.");
        }

        var newVersion = EndpointOwnershipEditor.Version(normalized);
        return new SetEndpointOwnershipResult(endpoint, OperatorMessageTools.ToOwnership(normalized), newVersion, write.Changed, false);
    }

    /// <summary>Subscribes a bearer-authenticated webhook to an endpoint's alerts.</summary>
    [McpServerTool(Name = "nimbus_subscribe_endpoint_alerts", Title = "Subscribe a webhook to NimBus endpoint alerts", ReadOnly = false, Idempotent = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Subscribes an HTTPS webhook URL under an administrator-configured BearerTokens prefix to an endpoint's alerts. Never returns a signing secret: the receiver authenticates requests by the Entra bearer token. Idempotent by trimmed URL: repeating for an existing webhook returns it with existing true. Requires the delegated nimbus.setup scope, Owner on the endpoint (or site Owner) and the Set up endpoints switch. Show the change and ask the user before calling.")]
    public async Task<SubscribeEndpointAlertsResult> SubscribeEndpointAlertsAsync(
        [Description("Endpoint id, as returned by nimbus_list_endpoints.")] string endpointId,
        [Description("Absolute HTTPS webhook URL under one of features.alertWebhookPrefixes from nimbus_get_capabilities.")] string url,
        [Description("Why you are subscribing this webhook, 1-500 characters. Recorded in the audit log.")] string reason,
        [Description("Minimum seconds between alerts: 0, 300, 900, 3600, 86400 or 604800. Default 300.")] int frequencySeconds = 300,
        [Description("Event type ids this endpoint produces or consumes; omit or pass empty for all.")] string[]? eventTypes = null)
    {
        var endpoint = await RequireSetupEndpointAsync(OperatorAction.ManageAlertSubscriptions, endpointId).ConfigureAwait(false);
        if (!_subscriptionRules.WebhooksConfigured)
            throw OperatorToolErrors.FeatureUnavailable($"Alert webhooks are not configured on this deployment ({AlertWebhookOptions.SectionName}:SigningKey).");

        var http = Http();
        _limiter.Acquire(http);

        var trimmedReason = RequireReason(reason);
        var urlError = _subscriptionRules.ValidateMcpWebhookUrl(url);
        if (urlError is not null)
            throw OperatorToolErrors.InvalidArgument(urlError);

        var frequencyError = EndpointAlertSubscriptionRules.ValidateMcpFrequency(frequencySeconds);
        if (frequencyError is not null)
            throw OperatorToolErrors.InvalidArgument(frequencyError);

        var eventTypesError = _subscriptionRules.ValidateEndpointEventTypes(endpoint, eventTypes);
        if (eventTypesError is not null)
            throw OperatorToolErrors.InvalidArgument(eventTypesError);

        var author = ResolveAuthor(http.User);
        if (string.IsNullOrEmpty(author))
            throw OperatorToolErrors.InvalidArgument("The authenticated identity carries no name claim to record as the subscription owner.");

        var trimmedUrl = url.Trim();
        var existingSubscriptions = await _subscriptionStore.GetSubscriptionsOnEndpoint(endpoint).ConfigureAwait(false);
        var existing = existingSubscriptions.FirstOrDefault(s =>
            EndpointSubscriptionTypes.TryParse(s.Type, out var types)
            && types.Contains(EndpointSubscriptionTypes.Webhook)
            && string.Equals(s.Url?.Trim(), trimmedUrl, StringComparison.Ordinal));
        if (existing is not null)
        {
            return new SubscribeEndpointAlertsResult(
                existing.Id,
                endpoint,
                EndpointSubscriptionTypes.Webhook,
                existing.Url ?? trimmedUrl,
                existing.Frequency,
                existing.EventTypes ?? [],
                "entra",
                Existing: true);
        }

        var normalizedEventTypes = (eventTypes ?? []).Select(e => e.Trim()).ToList();
        var clientId = McpCaller.From(http.User, _runtime.Mode).ClientId;
        try
        {
            await _audit.LogRequiredAuditAsync(
                MessageAuditType.AlertSubscriptionCreated,
                http,
                data: EndpointAlertSubscriptionRules.AuditData(new AlertSubscriptionAudit(
                    endpoint,
                    SubscriptionId: null,
                    Type: EndpointSubscriptionTypes.Webhook,
                    FrequencySeconds: frequencySeconds,
                    EventTypes: normalizedEventTypes,
                    Url: trimmedUrl,
                    Channel: EndpointAlertSubscriptionRules.McpChannel,
                    ClientId: clientId,
                    Reason: trimmedReason)),
                endpointId: endpoint).ConfigureAwait(false);
        }
        catch (AuditUnavailableException)
        {
            throw OperatorToolErrors.AuditUnavailable();
        }

        var created = await _subscriptionStore.SubscribeToEndpointNotification(
            endpoint,
            mail: string.Empty,
            type: EndpointSubscriptionTypes.Webhook,
            author: author,
            url: trimmedUrl,
            eventTypes: normalizedEventTypes,
            payload: string.Empty,
            frequency: frequencySeconds).ConfigureAwait(false);
        if (created is null)
            throw OperatorToolErrors.SourceUnavailable("The subscription could not be stored.");

        return new SubscribeEndpointAlertsResult(
            created.Id,
            endpoint,
            EndpointSubscriptionTypes.Webhook,
            created.Url ?? trimmedUrl,
            created.Frequency,
            created.EventTypes ?? [],
            "entra",
            Existing: false);
    }

    /// <summary>Removes an alert subscription from an endpoint.</summary>
    [McpServerTool(Name = "nimbus_unsubscribe_endpoint_alerts", Title = "Unsubscribe from NimBus endpoint alerts", ReadOnly = false, Idempotent = true, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Removes an alert subscription from an endpoint. Any subscription type may be removed by its author or a site Owner. Repeating for an already-removed subscription returns removed false without writing an audit row. Requires the delegated nimbus.setup scope, Owner on the endpoint (or site Owner) and the Set up endpoints switch. Show the change and ask the user before calling.")]
    public async Task<UnsubscribeEndpointAlertsResult> UnsubscribeEndpointAlertsAsync(
        [Description("Endpoint id, as returned by nimbus_list_endpoints.")] string endpointId,
        [Description("Subscription id, as returned by nimbus_list_endpoint_alert_subscriptions or nimbus_subscribe_endpoint_alerts.")] string subscriptionId,
        [Description("Why you are removing this subscription, 1-500 characters. Recorded in the audit log.")] string reason)
    {
        var endpoint = await RequireSetupEndpointAsync(OperatorAction.ManageAlertSubscriptions, endpointId).ConfigureAwait(false);
        var http = Http();
        _limiter.Acquire(http);

        if (string.IsNullOrWhiteSpace(subscriptionId))
            throw OperatorToolErrors.InvalidArgument("subscriptionId is required.");
        var trimmedId = subscriptionId.Trim();
        var trimmedReason = RequireReason(reason);

        var subscriptions = await _subscriptionStore.GetSubscriptionsOnEndpoint(endpoint).ConfigureAwait(false);
        var subscription = subscriptions.FirstOrDefault(s => string.Equals(s.Id, trimmedId, StringComparison.Ordinal));
        if (subscription is null)
        {
            foreach (var other in _platform.Endpoints)
            {
                if (string.Equals(other.Id, endpoint, StringComparison.OrdinalIgnoreCase))
                    continue;
                var otherSubs = await _subscriptionStore.GetSubscriptionsOnEndpoint(other.Id).ConfigureAwait(false);
                if (otherSubs.Any(s => string.Equals(s.Id, trimmedId, StringComparison.Ordinal)))
                    throw OperatorToolErrors.PermissionDenied($"Subscription '{trimmedId}' does not belong to endpoint '{endpoint}'.");
            }

            return new UnsubscribeEndpointAlertsResult(trimmedId, Removed: false);
        }

        var clientId = McpCaller.From(http.User, _runtime.Mode).ClientId;
        if (!await _authorization.HasRoleAsync(AccessRole.Owner).ConfigureAwait(false))
        {
            var candidates = new[] { _authorization.GetCurrentUserName(), GetCurrentUsersMail(http.User) };
            var isAuthor = candidates.Any(c => !string.IsNullOrEmpty(c)
                && string.Equals(subscription.AuthorId, c, StringComparison.OrdinalIgnoreCase));
            if (!isAuthor)
            {
                await _audit.LogAuditAsync(
                    MessageAuditType.AlertSubscriptionDeleted,
                    http,
                    accessDenied: true,
                    data: EndpointAlertSubscriptionRules.AuditData(new AlertSubscriptionAudit(
                        endpoint,
                        SubscriptionId: subscription.Id,
                        Type: subscription.Type,
                        FrequencySeconds: subscription.Frequency,
                        EventTypes: subscription.EventTypes,
                        Url: subscription.Url,
                        Channel: EndpointAlertSubscriptionRules.McpChannel,
                        ClientId: clientId,
                        Reason: trimmedReason)),
                    endpointId: endpoint).ConfigureAwait(false);
                throw OperatorToolErrors.PermissionDenied("Only the subscription's author or a site Owner may remove it.");
            }
        }

        try
        {
            await _audit.LogRequiredAuditAsync(
                MessageAuditType.AlertSubscriptionDeleted,
                http,
                data: EndpointAlertSubscriptionRules.AuditData(new AlertSubscriptionAudit(
                    endpoint,
                    SubscriptionId: subscription.Id,
                    Type: subscription.Type,
                    FrequencySeconds: subscription.Frequency,
                    EventTypes: subscription.EventTypes,
                    Url: subscription.Url,
                    Channel: EndpointAlertSubscriptionRules.McpChannel,
                    ClientId: clientId,
                    Reason: trimmedReason)),
                endpointId: endpoint).ConfigureAwait(false);
        }
        catch (AuditUnavailableException)
        {
            throw OperatorToolErrors.AuditUnavailable();
        }

        var removed = await _subscriptionStore.DeleteSubscription(subscription.Id).ConfigureAwait(false);
        return new UnsubscribeEndpointAlertsResult(subscription.Id, removed);
    }

    /// <summary>Lists all alert subscriptions on an endpoint.</summary>
    [McpServerTool(Name = "nimbus_list_endpoint_alert_subscriptions", Title = "List NimBus endpoint alert subscriptions", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Lists all alert subscriptions on an endpoint, omitting payload filters and marking whether each webhook carries an Entra bearer token (entra) or relies on the HMAC signature (signature). Requires the delegated nimbus.setup scope, Owner on the endpoint (or site Owner) and the Set up endpoints switch.")]
    public async Task<ListEndpointAlertSubscriptionsResult> ListEndpointAlertSubscriptionsAsync(
        [Description("Endpoint id, as returned by nimbus_list_endpoints.")] string endpointId)
    {
        var endpoint = await RequireSetupEndpointAsync(OperatorAction.ManageAlertSubscriptions, endpointId).ConfigureAwait(false);
        var subscriptions = await _subscriptionStore.GetSubscriptionsOnEndpoint(endpoint).ConfigureAwait(false);
        var items = subscriptions.Select(s => new EndpointAlertSubscriptionInfo(
            s.Id,
            s.Type,
            s.Url,
            s.Frequency,
            s.EventTypes ?? [],
            s.AuthorId,
            _subscriptionRules.CarriesBearerToken(s.Url) ? "entra" : "signature",
            s.Mail)).ToList();
        return new ListEndpointAlertSubscriptionsResult(items);
    }

    private async Task<string> RequireSetupEndpointAsync(OperatorAction action, string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
            throw OperatorToolErrors.InvalidArgument("endpointId is required.");

        var trimmed = endpointId.Trim();
        var catalogId = _platform.Endpoints
            .FirstOrDefault(e => string.Equals(e.Id, trimmed, StringComparison.OrdinalIgnoreCase))?.Id;
        await _access.RequireSetupAsync(action, catalogId ?? trimmed).ConfigureAwait(false);
        if (catalogId is null || !EndpointVisibility.IsListed(catalogId, _catalog.Environment))
            throw OperatorToolErrors.EndpointNotFound(trimmed);
        return catalogId;
    }

    private HttpContext Http()
        => _httpContextAccessor.HttpContext ?? throw new InvalidOperationException("No active HTTP request.");

    private static string RequireReason(string? reason)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxReasonLength)
            throw OperatorToolErrors.InvalidArgument($"reason is required and must be at most {MaxReasonLength} characters.");
        return trimmed;
    }

    private string? ResolveAuthor(ClaimsPrincipal? user)
    {
        var mail = GetCurrentUsersMail(user);
        return string.IsNullOrWhiteSpace(mail) ? _authorization.GetCurrentUserName() : mail;
    }

    private static string? GetCurrentUsersMail(ClaimsPrincipal? user)
    {
        if (user is null)
            return null;
        var name = user.Identities.FirstOrDefault()?.Name;
        if (string.IsNullOrEmpty(name))
            name = user.FindFirst(ClaimTypes.Name)?.Value;
        return name;
    }
}

/// <summary>Technical contact input for <c>nimbus_set_endpoint_ownership</c>.</summary>
/// <param name="Name">Contact name.</param>
/// <param name="Email">Contact email address.</param>
public sealed record TechnicalContactInput(string? Name, string? Email);

/// <summary>Record binding input for <c>nimbus_set_endpoint_ownership</c>.</summary>
/// <param name="EventTypeId">Event type id.</param>
/// <param name="PayloadPath">JSON path in the event payload.</param>
/// <param name="Entity">Business entity name.</param>
public sealed record RecordBindingInput(string? EventTypeId, string? PayloadPath, string? Entity);

/// <summary>Correction setting input for <c>nimbus_set_endpoint_ownership</c>.</summary>
/// <param name="EventTypeId">Event type id.</param>
/// <param name="PayloadPath">JSON path in the event payload.</param>
/// <param name="EvidenceRecordPath">Path to the evidence record.</param>
/// <param name="EvidenceField">Field name in the evidence record.</param>
public sealed record CorrectionSettingInput(string? EventTypeId, string? PayloadPath, string? EvidenceRecordPath, string? EvidenceField);

/// <summary>Result of <c>nimbus_set_endpoint_ownership</c>.</summary>
/// <param name="EndpointId">The endpoint updated.</param>
/// <param name="Ownership">The resulting ownership block.</param>
/// <param name="OwnershipVersion">The new canonical ownership version.</param>
/// <param name="Changed">Names of ownership fields changed; empty when unchanged.</param>
/// <param name="Unchanged">True when the patch produced no change; nothing was written or audited.</param>
public sealed record SetEndpointOwnershipResult(
    string EndpointId,
    EndpointOwnership Ownership,
    string OwnershipVersion,
    IReadOnlyList<string> Changed,
    bool Unchanged);

/// <summary>Result of <c>nimbus_subscribe_endpoint_alerts</c>. Never carries a signing secret.</summary>
/// <param name="SubscriptionId">The subscription id.</param>
/// <param name="EndpointId">The endpoint.</param>
/// <param name="Type">Always <c>webhook</c>.</param>
/// <param name="Url">The webhook URL.</param>
/// <param name="FrequencySeconds">Minimum seconds between alerts.</param>
/// <param name="EventTypes">Event type ids subscribed to; empty means all.</param>
/// <param name="Authentication">Always <c>entra</c> for MCP-created webhook subscriptions.</param>
/// <param name="Existing">True when an existing webhook for this URL was returned without writing.</param>
public sealed record SubscribeEndpointAlertsResult(
    string SubscriptionId,
    string EndpointId,
    string Type,
    string Url,
    int FrequencySeconds,
    IReadOnlyList<string> EventTypes,
    string Authentication,
    bool Existing);

/// <summary>Result of <c>nimbus_unsubscribe_endpoint_alerts</c>.</summary>
/// <param name="SubscriptionId">The subscription id.</param>
/// <param name="Removed">True when removed; false when already gone.</param>
public sealed record UnsubscribeEndpointAlertsResult(string SubscriptionId, bool Removed);

/// <summary>Result of <c>nimbus_list_endpoint_alert_subscriptions</c>.</summary>
/// <param name="Subscriptions">Alert subscriptions on the endpoint, without payload filters.</param>
public sealed record ListEndpointAlertSubscriptionsResult(IReadOnlyList<EndpointAlertSubscriptionInfo> Subscriptions);

/// <summary>One alert subscription on an endpoint, without payload filters.</summary>
/// <param name="Id">Subscription id.</param>
/// <param name="Type">Subscription type (e.g. webhook, mail, teams).</param>
/// <param name="Url">Webhook URL, when applicable.</param>
/// <param name="FrequencySeconds">Minimum seconds between alerts.</param>
/// <param name="EventTypes">Event type ids subscribed to; empty means all.</param>
/// <param name="AuthorId">Who created the subscription.</param>
/// <param name="Authentication"><c>entra</c> when the webhook URL matches a BearerTokens prefix; <c>signature</c> otherwise.</param>
/// <param name="Mail">Mail address for mail/Teams subscriptions, when present.</param>
public sealed record EndpointAlertSubscriptionInfo(
    string Id,
    string? Type,
    string? Url,
    int FrequencySeconds,
    IReadOnlyList<string> EventTypes,
    string? AuthorId,
    string Authentication,
    string? Mail = null);
