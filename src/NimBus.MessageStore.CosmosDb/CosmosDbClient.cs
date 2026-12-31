using Microsoft.Extensions.Logging;
using NimBus.Core.Messages;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using Microsoft.Azure.Cosmos;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace NimBus.MessageStore;

public partial class CosmosDbClient : NimBus.MessageStore.Abstractions.INimBusMessageStore, IHeartbeatHistoryStore, ISubscriptionNotificationStore, IMonitorMetricsStore, IDashboardTokenStore, IOperatorOperationStore, IAlertRuleStore, IAlertSignalStore, IApprovalRequestStore
{
    /// <inheritdoc />
    public bool PrunesHeartbeatHistoryAutomatically => _heartbeatHistory.PrunesHeartbeatHistoryAutomatically;

    private readonly ICosmosClientAdapter _cosmosClient;
    private readonly ILogger? _logger;

    // Cosmos container handles are lightweight client-side proxies the SDK
    // recommends caching for the client's lifetime. Every data operation used to
    // call CreateContainerIfNotExistsAsync, which issues a control-plane
    // round-trip on each call even when the container already exists. Cache the
    // resolved handle (running the one-time "ensure exists" once per container)
    // so steady-state reads/writes skip that round-trip. Keyed by container id,
    // which is unique per physical container in the database.
    private readonly ConcurrentDictionary<string, Task<ICosmosContainerAdapter>> _containerCache = new();

    private readonly CosmosDbMetricsStore _metrics;
    private readonly CosmosDbAccessControlStore _accessControl;
    private readonly CosmosDbEventSchemaStore _eventSchemas;
    private readonly CosmosDbSubscriptionStore _subscriptions;
    private readonly CosmosDbHeartbeatHistoryStore _heartbeatHistory;
    private readonly CosmosDbServiceHealthStore _serviceHealth;
    private readonly CosmosDbEndpointAcknowledgementStore _acknowledgements;
    private readonly CosmosDbOperatorOperationStore _operations;
    private readonly CosmosDbApprovalRequestStore _approvals;
    private readonly CosmosDbAlertRuleStore _alertRules;
    private readonly CosmosDbAlertSignalStore _alertSignals;
    private readonly CosmosDbEndpointMetadataStore _endpointMetadata;
    private readonly CosmosDbMessageTrackingStore _messageTracking;

    internal const string DatabaseId = "MessageDatabase";

    /// <summary>
    /// Structured log event id emitted once per client and container when
    /// <see cref="CosmosDbMessageStoreOptions.EnableMessagesAndAuditsContainerTtl"/> is enabled
    /// and the resolved container already exists with Time to Live disabled.
    /// </summary>
    internal const int ContainerTtlDisabledEventId = 4200;

    // Hot-path writes only ever inspect StatusCode on the response; skipping the
    // response body (which echoes the whole document, EventJson included) saves
    // egress bytes and response-deserialization on every tracked message.

    private const string PendingStatus = "Pending";
    private const string FailedStatus = "Failed";
    private const string DeferredStatus = "Deferred";
    private const string DLQStatus = "DeadLettered";
    private const string UnsupportedStatus = "Unsupported";
    private const string CompletedStatus = "Completed";
    private const string SkippedStatus = "Skipped";

    private const string PublisherRole = "Publisher";
    private const string SubscriptionsContainer = "subscriptions";
    private const string MessagesContainer = "messages";
    private const string AuditsContainer = "audits";
    private const string EventSchemasContainer = "eventschemas";
    private const string EventReportsContainer = "eventreports";
    private const string AccessControlContainer = "accesscontrol";
    private const string MetadataContainer = "Metadata";

    // The heartbeat schedule and the service-health rows must NOT live in Metadata:
    // its "SELECT * FROM c" reads would surface them as phantom endpoints.
    private const string SettingsContainer = "settings";
    private const string ServiceHealthContainer = "servicehealth";
    private const string HeartbeatUptimeDaysContainer = "heartbeatuptimedays";
    private const string HeartbeatGapsContainer = "heartbeatgaps";
    private const string EndpointAcknowledgementsContainer = "endpointacknowledgements";
    // Operator operation journal. TTL on; items carry a 30-day ttl.
    private const string OperatorOperationsContainer = "operatoroperations";
    // Alert rules and the evaluator lease, partitioned by endpoint. No TTL.
    private const string AlertRulesContainer = "alertrules";
    // Approval requests and the pending slot of each message. TTL on; items carry their own ttl.
    private const string ApprovalRequestsContainer = "approvalrequests";
    private const int HeartbeatHistoryTtlSeconds = 90 * 24 * 60 * 60;

    // Seconds stamped as the document ttl on non-terminal tracking rows. -1 disables
    // expiry, which is the default and the behaviour before the option existed.
    private readonly int _unresolvedTtlSeconds;
    private readonly bool _enableMessagesAndAuditsContainerTtl;
    private readonly ConcurrentDictionary<string, byte> _ttlDisabledWarnedContainers = new(StringComparer.Ordinal);

    public CosmosDbClient(CosmosClient cosmosClient, ILogger<CosmosDbClient>? logger = null)
        : this(cosmosClient, logger, new CosmosDbMessageStoreOptions())
    {
    }

    /// <summary>
    /// Creates the store with explicit options. The third parameter is non-optional so
    /// existing one- and two-argument calls keep binding the overload above.
    /// </summary>
    public CosmosDbClient(CosmosClient cosmosClient, ILogger<CosmosDbClient>? logger, CosmosDbMessageStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _unresolvedTtlSeconds = options.ResolveUnresolvedTimeToLiveSeconds();
        _enableMessagesAndAuditsContainerTtl = options.EnableMessagesAndAuditsContainerTtl;
        _logger = logger;
        _cosmosClient = new CosmosClientAdapter(cosmosClient, _logger);
        _metrics = new CosmosDbMetricsStore(GetMessagesContainer);
        _accessControl = new CosmosDbAccessControlStore(GetAccessControlContainer);
        _eventSchemas = new CosmosDbEventSchemaStore(GetEventSchemasContainer);
        _subscriptions = new CosmosDbSubscriptionStore(GetSubscriptionsContainer, GetEndpointErrorList, _logger);
        _heartbeatHistory = new CosmosDbHeartbeatHistoryStore(GetHeartbeatUptimeDaysContainer, GetHeartbeatGapsContainer, GetSettingsContainer);
        _serviceHealth = new CosmosDbServiceHealthStore(GetServiceHealthContainer, _logger);
        _acknowledgements = new CosmosDbEndpointAcknowledgementStore(GetEndpointAcknowledgementsContainer);
        _operations = new CosmosDbOperatorOperationStore(GetOperatorOperationsContainer);
        _approvals = new CosmosDbApprovalRequestStore(GetApprovalRequestsContainer);
        _alertRules = new CosmosDbAlertRuleStore(GetAlertRulesContainer);
        _alertSignals = new CosmosDbAlertSignalStore(GetMessagesContainer, GetEndpointContainer);
        _endpointMetadata = new CosmosDbEndpointMetadataStore(GetMetadataContainer, GetSettingsContainer, _logger);
        _messageTracking = new CosmosDbMessageTrackingStore(GetEndpointContainer, GetMessagesContainer, GetAuditsContainer, GetEventReportsContainer, _logger, _unresolvedTtlSeconds);
    }

    public CosmosDbClient(ICosmosClientAdapter cosmosClient, ILogger<CosmosDbClient>? logger = null)
        : this(cosmosClient, logger, new CosmosDbMessageStoreOptions())
    {
    }

    /// <summary>
    /// Creates the store with explicit options. The third parameter is non-optional so
    /// existing one- and two-argument calls keep binding the overload above.
    /// </summary>
    public CosmosDbClient(ICosmosClientAdapter cosmosClient, ILogger<CosmosDbClient>? logger, CosmosDbMessageStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _unresolvedTtlSeconds = options.ResolveUnresolvedTimeToLiveSeconds();
        _enableMessagesAndAuditsContainerTtl = options.EnableMessagesAndAuditsContainerTtl;
        _logger = logger;
        _cosmosClient = new TransientTranslatingCosmosClientAdapter(cosmosClient, _logger);
        _metrics = new CosmosDbMetricsStore(GetMessagesContainer);
        _accessControl = new CosmosDbAccessControlStore(GetAccessControlContainer);
        _eventSchemas = new CosmosDbEventSchemaStore(GetEventSchemasContainer);
        _subscriptions = new CosmosDbSubscriptionStore(GetSubscriptionsContainer, GetEndpointErrorList, _logger);
        _heartbeatHistory = new CosmosDbHeartbeatHistoryStore(GetHeartbeatUptimeDaysContainer, GetHeartbeatGapsContainer, GetSettingsContainer);
        _serviceHealth = new CosmosDbServiceHealthStore(GetServiceHealthContainer, _logger);
        _acknowledgements = new CosmosDbEndpointAcknowledgementStore(GetEndpointAcknowledgementsContainer);
        _operations = new CosmosDbOperatorOperationStore(GetOperatorOperationsContainer);
        _approvals = new CosmosDbApprovalRequestStore(GetApprovalRequestsContainer);
        _alertRules = new CosmosDbAlertRuleStore(GetAlertRulesContainer);
        _alertSignals = new CosmosDbAlertSignalStore(GetMessagesContainer, GetEndpointContainer);
        _endpointMetadata = new CosmosDbEndpointMetadataStore(GetMetadataContainer, GetSettingsContainer, _logger);
        _messageTracking = new CosmosDbMessageTrackingStore(GetEndpointContainer, GetMessagesContainer, GetAuditsContainer, GetEventReportsContainer, _logger, _unresolvedTtlSeconds);
    }

    // ───────── Subscription store — implementation in CosmosDbSubscriptionStore ─────────
    public Task<EndpointSubscription?> SubscribeToEndpointNotification(string endpointId, string mail, string type, string author, string url, List<string> eventTypes, string payload, int frequency)
        => _subscriptions.SubscribeToEndpointNotification(endpointId, mail, type, author, url, eventTypes, payload, frequency);

    public Task<IEnumerable<EndpointSubscription>> GetSubscriptionsOnEndpoint(string endpointId)
        => _subscriptions.GetSubscriptionsOnEndpoint(endpointId);

    public Task<IEnumerable<EndpointSubscription>> GetSubscriptionsOnEndpointWithEventtype(string endpoint, string eventtypes, string payload, string errorText)
        => _subscriptions.GetSubscriptionsOnEndpointWithEventtype(endpoint, eventtypes, payload, errorText);

    public Task<bool> UpdateSubscription(EndpointSubscription subscription)
        => _subscriptions.UpdateSubscription(subscription);

    public Task<bool> UnsubscribeById(string endpointId, string id)
        => _subscriptions.UnsubscribeById(endpointId, id);

    public Task<bool> UnsubscribeByMail(string endpointId, string mail)
        => _subscriptions.UnsubscribeByMail(endpointId, mail);

    public Task<bool> DeleteSubscription(string subscriptionId)
        => _subscriptions.DeleteSubscription(subscriptionId);

    /// <inheritdoc />
    public Task<bool> TrySetNotifiedAtAsync(string subscriptionId, string? expectedNotifiedAt, string? notifiedAt, CancellationToken cancellationToken = default)
        => _subscriptions.TrySetNotifiedAtAsync(subscriptionId, expectedNotifiedAt, notifiedAt, cancellationToken);
    // Resolves a container handle through _containerCache, running "ensure
    // exists" exactly once per container id and caching the resulting handle.
    // A faulted creation is never left cached: the faulted entry is evicted
    // (key + value match, so a newer good entry is never removed) and the
    // next caller retries.
    // defaultTimeToLive is null for containers whose TTL stays disabled at container level,
    // and -1 for containers that use item-level TTL (per-endpoint tracking containers,
    // operatoroperations, approvalrequests, heartbeat history, and messages/audits when
    // EnableMessagesAndAuditsContainerTtl is enabled). Keying the cache by container id
    // alone stays safe because reserved ids are rejected below, so an id can never be
    // reached with two different TTL modes.
    private async Task<ICosmosContainerAdapter> GetCachedContainerAsync(
        string containerId,
        string partitionKeyPath,
        int? defaultTimeToLive = null,
        bool warnIfTtlDisabled = false)
    {
        var containerTask = _containerCache.GetOrAdd(
            containerId,
            id => EnsureContainerExistsAsync(id, partitionKeyPath, defaultTimeToLive, warnIfTtlDisabled));
        try
        {
            return await containerTask;
        }
        catch
        {
            _containerCache.TryRemove(new KeyValuePair<string, Task<ICosmosContainerAdapter>>(containerId, containerTask));
            throw;
        }
    }

    private async Task<ICosmosContainerAdapter> EnsureContainerExistsAsync(
        string containerId,
        string partitionKeyPath,
        int? defaultTimeToLive,
        bool warnIfTtlDisabled)
    {
        var db = _cosmosClient.GetDatabase(DatabaseId);

        if (defaultTimeToLive is null)
        {
            // Containers without a container-level TTL setting keep TTL disabled.
            return await CosmosExceptionTranslation.TranslateTransientAsync(
                () => db.CreateContainerIfNotExistsAsync(containerId, partitionKeyPath),
                CancellationToken.None,
                _logger);
        }

        var properties = new ContainerProperties(containerId, partitionKeyPath)
        {
            DefaultTimeToLive = defaultTimeToLive,
        };
        var container = await CosmosExceptionTranslation.TranslateTransientAsync(
            () => db.CreateContainerIfNotExistsAsync(properties),
            CancellationToken.None,
            _logger);

        if (warnIfTtlDisabled
            && _logger is not null
            && container.ResolvedProperties is { DefaultTimeToLive: null }
            && _ttlDisabledWarnedContainers.TryAdd(containerId, 0))
        {
            LogCosmosContainerTtlDisabled(_logger, containerId);
        }

        return container;
    }

    private Task<ICosmosContainerAdapter> GetEndpointContainer(string endpointId)
    {
        if (string.IsNullOrEmpty(endpointId))
        {
            throw new ArgumentNullException(nameof(endpointId), "EndpointId cannot be null or empty");
        }

        // An endpoint id equal to one of the store's own container ids resolves to the same
        // physical container and the same _containerCache entry, so call order would decide the
        // container's partition key path and TTL mode. Reject instead.
        CosmosContainerDefaults.EnsureNotReservedEndpointId(endpointId);

        return GetCachedContainerAsync(
            endpointId,
            CosmosContainerDefaults.EndpointPartitionKeyPath,
            CosmosContainerDefaults.EndpointContainerDefaultTimeToLive);
    }

    private Task<ICosmosContainerAdapter> GetSubscriptionsContainer() =>
        GetCachedContainerAsync(SubscriptionsContainer, "/id");

    private Task<ICosmosContainerAdapter> GetMetadataContainer() =>
        GetCachedContainerAsync(MetadataContainer, "/id");

    private Task<ICosmosContainerAdapter> GetMessagesContainer() =>
        _enableMessagesAndAuditsContainerTtl
            ? GetCachedContainerAsync(
                MessagesContainer,
                "/eventId",
                CosmosContainerDefaults.EndpointContainerDefaultTimeToLive,
                warnIfTtlDisabled: true)
            : GetCachedContainerAsync(MessagesContainer, "/eventId");

    private Task<ICosmosContainerAdapter> GetAuditsContainer() =>
        _enableMessagesAndAuditsContainerTtl
            ? GetCachedContainerAsync(
                AuditsContainer,
                "/eventId",
                CosmosContainerDefaults.EndpointContainerDefaultTimeToLive,
                warnIfTtlDisabled: true)
            : GetCachedContainerAsync(AuditsContainer, "/eventId");

    private Task<ICosmosContainerAdapter> GetEventSchemasContainer() =>
        GetCachedContainerAsync(EventSchemasContainer, "/id");

    // EventReport serializes with PascalCase names (only "id" is attributed), so
    // the partition path is /EndpointId — all lookups are endpoint-scoped.
    private Task<ICosmosContainerAdapter> GetEventReportsContainer() =>
        GetCachedContainerAsync(EventReportsContainer, "/EndpointId");

    private Task<ICosmosContainerAdapter> GetAccessControlContainer() =>
        GetCachedContainerAsync(AccessControlContainer, "/id");

    private Task<ICosmosContainerAdapter> GetSettingsContainer() =>
        GetCachedContainerAsync(SettingsContainer, "/id");

    private Task<ICosmosContainerAdapter> GetServiceHealthContainer() =>
        GetCachedContainerAsync(ServiceHealthContainer, "/id");

    private Task<ICosmosContainerAdapter> GetEndpointAcknowledgementsContainer() =>
        GetCachedContainerAsync(EndpointAcknowledgementsContainer, "/id");

    private Task<ICosmosContainerAdapter> GetOperatorOperationsContainer() =>
        GetCachedContainerAsync(OperatorOperationsContainer, "/id", CosmosContainerDefaults.EndpointContainerDefaultTimeToLive);

    private Task<ICosmosContainerAdapter> GetApprovalRequestsContainer() =>
        GetCachedContainerAsync(ApprovalRequestsContainer, "/id", CosmosContainerDefaults.EndpointContainerDefaultTimeToLive);

    private Task<ICosmosContainerAdapter> GetAlertRulesContainer() =>
        GetCachedContainerAsync(AlertRulesContainer, "/endpointId");

    private Task<ICosmosContainerAdapter> GetHeartbeatUptimeDaysContainer() =>
        GetCachedContainerAsync(HeartbeatUptimeDaysContainer, "/EndpointId", CosmosContainerDefaults.EndpointContainerDefaultTimeToLive);

    private Task<ICosmosContainerAdapter> GetHeartbeatGapsContainer() =>
        GetCachedContainerAsync(HeartbeatGapsContainer, "/EndpointId", CosmosContainerDefaults.EndpointContainerDefaultTimeToLive);

    // ── IAccessControlStore — implementation in CosmosDbAccessControlStore ──

    public Task<AccessControlList?> GetSiteAccessControl() => _accessControl.GetSiteAccessControl();

    public Task SetSiteAccessControl(AccessControlList accessControl) => _accessControl.SetSiteAccessControl(accessControl);

    public Task<AccessControlList?> GetEndpointAccessControl(string endpointId) => _accessControl.GetEndpointAccessControl(endpointId);

    public Task<IReadOnlyList<AccessControlList>> GetEndpointAccessControls() => _accessControl.GetEndpointAccessControls();

    public Task SetEndpointAccessControl(string endpointId, AccessControlList accessControl) => _accessControl.SetEndpointAccessControl(endpointId, accessControl);

    // ── IEventSchemaStore — implementation in CosmosDbEventSchemaStore ──

    public Task<EventSchema?> GetSchema(string eventTypeId) => _eventSchemas.GetSchema(eventTypeId);

    public Task<IReadOnlyList<EventSchema>> GetSchemas() => _eventSchemas.GetSchemas();

    public Task<EventSchema> DefineEventType(EventSchema schema) => _eventSchemas.DefineEventType(schema);

    // ── IMessageTrackingStore — implementation in CosmosDbMessageTrackingStore ──
    public Task<EndpointStateCount> DownloadEndpointStateCount(string endpointId) => _messageTracking.DownloadEndpointStateCount(endpointId);
    public Task<SessionStateCount> DownloadEndpointSessionStateCount(string endpointId, string sessionId) => _messageTracking.DownloadEndpointSessionStateCount(endpointId, sessionId);
    public Task<IEnumerable<SessionStateCount>> DownloadEndpointSessionStateCountBatch(string endpointId, IEnumerable<string> sessionIds) => _messageTracking.DownloadEndpointSessionStateCountBatch(endpointId, sessionIds);
    public Task<EndpointState?> DownloadEndpointStatePaging(string endpointId, int pageSize, string continuationToken) => _messageTracking.DownloadEndpointStatePaging(endpointId, pageSize, continuationToken);
    public Task<bool> UploadDeferredMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _messageTracking.UploadDeferredMessage(eventId, sessionId, endpointId, content);
    public Task<bool> UploadFailedMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _messageTracking.UploadFailedMessage(eventId, sessionId, endpointId, content);
    public Task<bool> UploadPendingMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _messageTracking.UploadPendingMessage(eventId, sessionId, endpointId, content);
    public Task<bool> UploadDeadletteredMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _messageTracking.UploadDeadletteredMessage(eventId, sessionId, endpointId, content);
    public Task<bool> UploadUnsupportedMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _messageTracking.UploadUnsupportedMessage(eventId, sessionId, endpointId, content);
    public Task<bool> UploadSkippedMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _messageTracking.UploadSkippedMessage(eventId, sessionId, endpointId, content);
    public Task<bool> UploadCompletedMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _messageTracking.UploadCompletedMessage(eventId, sessionId, endpointId, content);
    public Task<bool> TryCompletePendingMessage(string eventId, string sessionId, string endpointId, string? expectedLastMessageId, UnresolvedEvent content) => _messageTracking.TryCompletePendingMessage(eventId, sessionId, endpointId, expectedLastMessageId, content);
    public Task<bool> TrySkipDeferredMessage(string eventId, string sessionId, string endpointId, string? expectedLastMessageId, DateTime expectedUpdatedAt) => _messageTracking.TrySkipDeferredMessage(eventId, sessionId, endpointId, expectedLastMessageId, expectedUpdatedAt);
    public Task<bool> TryArchiveUnresolvedEvent(string eventId, string sessionId, string endpointId, ResolutionStatus expectedStatus, string? expectedLastMessageId, DateTime expectedUpdatedAt) => _messageTracking.TryArchiveUnresolvedEvent(eventId, sessionId, endpointId, expectedStatus, expectedLastMessageId, expectedUpdatedAt);
    public Task<bool> TryRestoreArchivedEvent(string eventId, string sessionId, string endpointId, ResolutionStatus expectedStatus, string? expectedLastMessageId, DateTime expectedUpdatedAt) => _messageTracking.TryRestoreArchivedEvent(eventId, sessionId, endpointId, expectedStatus, expectedLastMessageId, expectedUpdatedAt);
    public Task<bool> RemoveMessage(string eventId, string sessionId, string endpointId) => _messageTracking.RemoveMessage(eventId, sessionId, endpointId);
    public Task<bool> PurgeMessages(string endpointId, string sessionId) => _messageTracking.PurgeMessages(endpointId, sessionId);
    public Task<bool> PurgeMessages(string endpointId) => _messageTracking.PurgeMessages(endpointId);
    public Task<UnresolvedEvent?> GetPendingEvent(string endpointId, string eventId, string sessionId) => _messageTracking.GetPendingEvent(endpointId, eventId, sessionId);
    public Task<UnresolvedEvent?> GetFailedEvent(string endpointId, string eventId, string sessionId) => _messageTracking.GetFailedEvent(endpointId, eventId, sessionId);
    public Task<UnresolvedEvent?> GetDeferredEvent(string endpointId, string eventId, string sessionId) => _messageTracking.GetDeferredEvent(endpointId, eventId, sessionId);
    public Task<UnresolvedEvent?> GetDeadletteredEvent(string endpointId, string eventId, string sessionId) => _messageTracking.GetDeadletteredEvent(endpointId, eventId, sessionId);
    public Task<UnresolvedEvent?> GetUnsupportedEvent(string endpointId, string eventId, string sessionId) => _messageTracking.GetUnsupportedEvent(endpointId, eventId, sessionId);
    public Task<UnresolvedEvent?> GetEvent(string endpointId, string eventId) => _messageTracking.GetEvent(endpointId, eventId);
    public Task<UnresolvedEvent?> GetEventById(string endpointId, string id) => _messageTracking.GetEventById(endpointId, id);
    public Task<List<UnresolvedEvent>> GetEventsByIds(string endpointId, IEnumerable<string> eventIds) => _messageTracking.GetEventsByIds(endpointId, eventIds);
    public Task<UnresolvedEvent?> GetPendingHandoffByExternalJobId(string endpointId, string externalJobId, CancellationToken cancellationToken = default) => _messageTracking.GetPendingHandoffByExternalJobId(endpointId, externalJobId, cancellationToken);
    public Task<UnresolvedEvent?> GetNextPendingHandoffEvent(string endpointId, IReadOnlyCollection<string>? eventTypeIds) => _messageTracking.GetNextPendingHandoffEvent(endpointId, eventTypeIds);
    public Task<IEnumerable<UnresolvedEvent>> GetCompletedEventsOnEndpoint(string endpointId) => _messageTracking.GetCompletedEventsOnEndpoint(endpointId);
    public Task<SearchResponse> GetEventsByFilter(EventFilter filter, string continuationToken, int maxSearchItemsCount) => _messageTracking.GetEventsByFilter(filter, continuationToken, maxSearchItemsCount);
    public Task<EventFilterCount> CountEventsByFilter(EventFilter filter, DateTime updatedBeforeUtc) => _messageTracking.CountEventsByFilter(filter, updatedBeforeUtc);
    public Task<SearchResponse> GetFailedEventsAcrossEndpoints(EventFilter filter, IReadOnlyCollection<string> endpointIds, string? continuationToken, int maxItemCount) => _messageTracking.GetFailedEventsAcrossEndpoints(filter, endpointIds, continuationToken, maxItemCount);
    public Task<FailedEventErrors> GetFailedEventErrors(EventFilter filter, IReadOnlyCollection<string> endpointIds, int maxCount) => _messageTracking.GetFailedEventErrors(filter, endpointIds, maxCount);
    public Task<FailedEventHistogram> GetFailedEventHistogram(EventFilter filter, IReadOnlyCollection<string> endpointIds, DateTime fromUtc, DateTime toUtc, TimeSpan bucketSize) => _messageTracking.GetFailedEventHistogram(filter, endpointIds, fromUtc, toUtc, bucketSize);
    public Task<BlockedMessageEventPage> GetBlockedEventsOnSession(string endpointId, string sessionId, int skip, int take) => _messageTracking.GetBlockedEventsOnSession(endpointId, sessionId, skip, take);
    public Task<IEnumerable<UnresolvedEvent>?> GetPendingEventsOnSession(string endpointId) => _messageTracking.GetPendingEventsOnSession(endpointId);
    public Task<IEnumerable<BlockedMessageEvent>> GetInvalidEventsOnSession(string endpointId) => _messageTracking.GetInvalidEventsOnSession(endpointId);
    public Task<MessageSearchResult> SearchMessages(MessageFilter filter, string? continuationToken, int maxItemCount) => _messageTracking.SearchMessages(filter, continuationToken, maxItemCount);
    public Task StoreMessage(MessageEntity message) => _messageTracking.StoreMessage(message);
    public Task RemoveStoredMessage(string eventId, string messageId) => _messageTracking.RemoveStoredMessage(eventId, messageId);
    public Task<int> PurgeStoredMessages(string endpointId) => _messageTracking.PurgeStoredMessages(endpointId);
    public Task<MessageEntity?> GetMessage(string eventId, string messageId) => _messageTracking.GetMessage(eventId, messageId);
    public Task<IEnumerable<MessageEntity>> GetEventHistory(string eventId) => _messageTracking.GetEventHistory(eventId);
    public Task<MessageEntity?> GetLatestEventRequestMessage(string eventId) => _messageTracking.GetLatestEventRequestMessage(eventId);
    /// <inheritdoc />
    public Task<DateTime?> GetHandoffEventRequestEnqueuedTime(string eventId) => _messageTracking.GetHandoffEventRequestEnqueuedTime(eventId);
    public Task<MessageEntity?> GetFailedMessage(string eventId, string endpointId) => _messageTracking.GetFailedMessage(eventId, endpointId);
    public Task<MessageEntity?> GetDeadletteredMessage(string eventId, string endpointId) => _messageTracking.GetDeadletteredMessage(eventId, endpointId);
    public Task StoreMessageAudit(string eventId, MessageAuditEntity auditEntity, string? endpointId = null, string? eventTypeId = null) => _messageTracking.StoreMessageAudit(eventId, auditEntity, endpointId, eventTypeId);
    public Task<IEnumerable<MessageAuditEntity>> GetMessageAudits(string eventId) => _messageTracking.GetMessageAudits(eventId);
    public Task<AuditSearchResult> SearchAudits(AuditFilter filter, string? continuationToken, int maxItemCount) => _messageTracking.SearchAudits(filter, continuationToken, maxItemCount);
    public Task<IReadOnlyDictionary<string, int>> GetResubmitCounts(string endpointId, IReadOnlyCollection<string> eventIds) => _messageTracking.GetResubmitCounts(endpointId, eventIds);
    public Task SetEventReport(string endpointId, string eventId, bool isReported, string? reportedBy, string? ticketId) => _messageTracking.SetEventReport(endpointId, eventId, isReported, reportedBy, ticketId);
    public Task<EventReportMarkResult> MarkEventReportedIfUnmarked(string endpointId, string eventId, string? reportedBy, string? ticketId) => _messageTracking.MarkEventReportedIfUnmarked(endpointId, eventId, reportedBy, ticketId);
    public Task<IReadOnlyDictionary<string, EventReport>> GetEventReports(string endpointId, IReadOnlyCollection<string> eventIds) => _messageTracking.GetEventReports(endpointId, eventIds);
    public Task<IReadOnlyList<EventReport>> FindEventReports(string endpointId, string? ticketId, int limit) => _messageTracking.FindEventReports(endpointId, ticketId, limit);
    public Task<EventReportPage> FindEventReportsPage(string endpointId, string? ticketId, int limit, string? continuationToken) => _messageTracking.FindEventReportsPage(endpointId, ticketId, limit, continuationToken);
    public Task ArchiveFailedEvent(string eventId, string sessionId, string endpointId) => _messageTracking.ArchiveFailedEvent(eventId, sessionId, endpointId);
    public Task<EventErasureResult> EraseEventCopyAsync(EventErasureRequest request, CancellationToken cancellationToken = default) => _messageTracking.EraseEventCopyAsync(request, cancellationToken);
    public Task<RetentionPurgeResult> PurgeExpiredData(RetentionPeriods periods, DateTime nowUtc, int batchSize, CancellationToken cancellationToken = default) => _messageTracking.PurgeExpiredData(periods, nowUtc, batchSize, cancellationToken);
    public Task<string> GetEndpointErrorList(string endpointId) => _messageTracking.GetEndpointErrorList(endpointId);

    internal const string MessageSearchProjection = CosmosDbMessageTrackingStore.MessageSearchProjection;
    // ── IEndpointMetadataStore — implementation in CosmosDbEndpointMetadataStore ──
    public Task<EndpointMetadata?> GetEndpointMetadata(string endpointId) => _endpointMetadata.GetEndpointMetadata(endpointId);
    public Task<List<EndpointMetadata>?> GetMetadatas(IEnumerable<string> endpointIds) => _endpointMetadata.GetMetadatas(endpointIds);
    public Task<List<EndpointMetadata>> GetMetadatas() => _endpointMetadata.GetMetadatas();
    public Task<bool> SetEndpointMetadata(EndpointMetadata endpointMetadata) => _endpointMetadata.SetEndpointMetadata(endpointMetadata);
    public Task<bool> TrySetEndpointMetadata(EndpointMetadata endpointMetadata, string? expectedRevision) => _endpointMetadata.TrySetEndpointMetadata(endpointMetadata, expectedRevision);
    public Task<List<EndpointMetadata>> GetMetadatasWithEnabledHeartbeat() => _endpointMetadata.GetMetadatasWithEnabledHeartbeat();
    public Task EnableHeartbeatOnEndpoint(string endpointId, bool enable) => _endpointMetadata.EnableHeartbeatOnEndpoint(endpointId, enable);
    public Task<bool> SetHeartbeat(Heartbeat heartbeat, string endpointId) => _endpointMetadata.SetHeartbeat(heartbeat, endpointId);
    public Task<List<string>> SweepTimedOutHeartbeats(DateTime cutoffUtc) => _endpointMetadata.SweepTimedOutHeartbeats(cutoffUtc);
    public Task<HeartbeatSettings> GetHeartbeatSettings() => _endpointMetadata.GetHeartbeatSettings();
    public Task<bool> SetHeartbeatSettings(HeartbeatSettings settings) => _endpointMetadata.SetHeartbeatSettings(settings);
    public Task<bool> TryClaimHeartbeatSend(DateTime dueBefore) => _endpointMetadata.TryClaimHeartbeatSend(dueBefore);
    public Task<List<HeartbeatOverviewItem>> GetHeartbeatOverview() => _endpointMetadata.GetHeartbeatOverview();
    public Task<AuditSettings> GetAuditSettings() => _endpointMetadata.GetAuditSettings();
    public Task<bool> SetAuditSettings(AuditSettings settings) => _endpointMetadata.SetAuditSettings(settings);
    public Task<AzureCostSettings> GetAzureCostSettings() => _endpointMetadata.GetAzureCostSettings();
    public Task<bool> SetAzureCostSettings(AzureCostSettings settings) => _endpointMetadata.SetAzureCostSettings(settings);
    public Task<McpAccessSettings> GetMcpAccessSettings() => _endpointMetadata.GetMcpAccessSettings();
    public Task<bool> TrySetMcpAccessSettings(McpAccessSettings settings, string? expectedRevision)
        => _endpointMetadata.TrySetMcpAccessSettings(settings, expectedRevision);
    public Task<AgentApiKeySettings> GetAgentApiKeySettings() => _endpointMetadata.GetAgentApiKeySettings();
    public Task<bool> TrySetAgentApiKeySettings(AgentApiKeySettings settings, string? expectedRevision)
        => _endpointMetadata.TrySetAgentApiKeySettings(settings, expectedRevision);
    public Task<List<AgentApiKeyUsage>> GetAgentApiKeyUsage() => _endpointMetadata.GetAgentApiKeyUsage();
    public Task RecordAgentApiKeyUse(string keyId, DateTime usedAtUtc) => _endpointMetadata.RecordAgentApiKeyUse(keyId, usedAtUtc);

    // ── IOperatorOperationStore — implementation in CosmosDbOperatorOperationStore ──
    public Task<OperatorOperationCreateResult> TryCreateOperatorOperation(OperatorOperation operation) => _operations.TryCreateOperatorOperation(operation);
    public Task<OperatorOperation?> GetOperatorOperation(string operationId) => _operations.GetOperatorOperation(operationId);
    public Task<bool> TryUpdateOperatorOperation(OperatorOperation operation, string expectedVersion) => _operations.TryUpdateOperatorOperation(operation, expectedVersion);
    public Task<IReadOnlyList<OperatorOperation>> ListDueOperatorOperations(IReadOnlyCollection<OperatorOperationStatus> statuses, DateTime updatedBeforeUtc, int limit)
        => _operations.ListDueOperatorOperations(statuses, updatedBeforeUtc, limit);
    public Task<int> CountOperatorOperations(OperatorOperationQuery query) => _operations.CountOperatorOperations(query);
    public Task<int> PurgeExpiredOperatorOperations(DateTime nowUtc, int limit) => _operations.PurgeExpiredOperatorOperations(nowUtc, limit);

    // ── IApprovalRequestStore — implementation in CosmosDbApprovalRequestStore ──
    public Task<ApprovalRequestCreateResult> TryCreateApprovalRequest(ApprovalRequest request) => _approvals.TryCreateApprovalRequest(request);
    public Task<ApprovalRequest?> GetApprovalRequest(string requestId) => _approvals.GetApprovalRequest(requestId);
    public Task<bool> TryUpdateApprovalRequest(ApprovalRequest request, string expectedVersion) => _approvals.TryUpdateApprovalRequest(request, expectedVersion);
    public Task<IReadOnlyList<ApprovalRequest>> ListApprovalRequests(ApprovalRequestQuery query) => _approvals.ListApprovalRequests(query);
    public Task<bool> DeleteApprovalRequest(string requestId) => _approvals.DeleteApprovalRequest(requestId);
    public Task<int> PurgeExpiredApprovalRequests(DateTime nowUtc, int limit) => _approvals.PurgeExpiredApprovalRequests(nowUtc, limit);

    // ── IAlertRuleStore — implementation in CosmosDbAlertRuleStore ──
    /// <inheritdoc />
    public Task<IReadOnlyList<AlertRule>> ListAlertRulesByEndpoint(string endpointId) => _alertRules.ListAlertRulesByEndpoint(endpointId);
    /// <inheritdoc />
    public Task<IReadOnlyList<AlertRule>> ListAlertRulesToEvaluate(int limit) => _alertRules.ListAlertRulesToEvaluate(limit);
    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListEndpointsWithFiringAlertRules() => _alertRules.ListEndpointsWithFiringAlertRules();
    /// <inheritdoc />
    public Task<AlertRule?> GetAlertRule(string endpointId, string ruleId) => _alertRules.GetAlertRule(endpointId, ruleId);
    /// <inheritdoc />
    public Task<AlertRule?> TrySaveAlertRuleDefinition(AlertRule rule, long? expectedVersion) => _alertRules.TrySaveAlertRuleDefinition(rule, expectedVersion);
    /// <inheritdoc />
    public Task<long?> TrySaveAlertRuleState(string endpointId, string ruleId, long expectedVersion, AlertRuleState state)
        => _alertRules.TrySaveAlertRuleState(endpointId, ruleId, expectedVersion, state);
    /// <inheritdoc />
    public Task<bool> DeleteAlertRule(string endpointId, string ruleId, long expectedVersion) => _alertRules.DeleteAlertRule(endpointId, ruleId, expectedVersion);
    /// <inheritdoc />
    public Task<bool> TryClaimAlertRuleEvaluatorTick(DateTime dueBefore, DateTime nowUtc, string instanceId)
        => _alertRules.TryClaimAlertRuleEvaluatorTick(dueBefore, nowUtc, instanceId);
    /// <inheritdoc />
    public Task<bool> CompleteAlertRuleEvaluatorTick(DateTime claimedAtUtc, DateTime completedAtUtc)
        => _alertRules.CompleteAlertRuleEvaluatorTick(claimedAtUtc, completedAtUtc);
    /// <inheritdoc />
    public Task<AlertRuleEvaluatorStatus> GetAlertRuleEvaluatorStatus() => _alertRules.GetAlertRuleEvaluatorStatus();

    // ── IAlertSignalStore — implementation in CosmosDbAlertSignalStore ──
    /// <inheritdoc />
    public Task<int> CountFailedAttempts(string endpointId, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<string>? eventTypes, string? errorTextContains, int cap)
        => _alertSignals.CountFailedAttempts(endpointId, fromUtc, toUtc, eventTypes, errorTextContains, cap);
    /// <inheritdoc />
    public Task<BlockingEvent?> GetOldestBlockingEvent(string endpointId) => _alertSignals.GetOldestBlockingEvent(endpointId);
    /// <inheritdoc />
    public Task<bool> HasCompletedMessageSince(string endpointId, DateTime sinceUtc) => _alertSignals.HasCompletedMessageSince(endpointId, sinceUtc);
    /// <inheritdoc />
    public Task<IReadOnlyList<MinuteCount>> CountMessagesPerMinute(string endpointId, MessageType type, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<string>? eventTypes, string? errorTextContains)
        => _alertSignals.CountMessagesPerMinute(endpointId, type, fromUtc, toUtc, eventTypes, errorTextContains);
    /// <inheritdoc />
    public Task<FailedAttemptPage> ListFailedAttempts(string endpointId, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<string>? eventTypes, string? errorTextContains, int limit)
        => _alertSignals.ListFailedAttempts(endpointId, fromUtc, toUtc, eventTypes, errorTextContains, limit);

    // ── IDashboardTokenStore — implementation in CosmosDbEndpointMetadataStore ──
    public Task<DashboardTokenSettings> GetDashboardTokenSettings() => _endpointMetadata.GetDashboardTokenSettings();
    public Task<bool> TrySetDashboardTokenSettings(DashboardTokenSettings settings, string? expectedRevision)
        => _endpointMetadata.TrySetDashboardTokenSettings(settings, expectedRevision);
    public Task<List<DashboardTokenUsage>> GetDashboardTokenUsage() => _endpointMetadata.GetDashboardTokenUsage();
    public Task RecordDashboardTokenUse(string tokenId, DateTime usedAtUtc) => _endpointMetadata.RecordDashboardTokenUse(tokenId, usedAtUtc);
    // ── Durable endpoint heartbeat history — implementation in CosmosDbHeartbeatHistoryStore ──
    public Task<List<HeartbeatUptimeDay>> GetHeartbeatUptimeDays(DateTime fromDayUtc)
        => _heartbeatHistory.GetHeartbeatUptimeDays(fromDayUtc);

    public Task<bool> UpsertHeartbeatUptimeDays(IEnumerable<HeartbeatUptimeDay> days)
        => _heartbeatHistory.UpsertHeartbeatUptimeDays(days);

    public Task<List<HeartbeatGap>> GetHeartbeatGaps(DateTime fromUtc)
        => _heartbeatHistory.GetHeartbeatGaps(fromUtc);

    public Task<bool> UpsertHeartbeatGaps(IEnumerable<HeartbeatGap> gaps)
        => _heartbeatHistory.UpsertHeartbeatGaps(gaps);

    public Task<bool> TryClaimHeartbeatHistoryFold(DateTime dueBefore)
        => _heartbeatHistory.TryClaimHeartbeatHistoryFold(dueBefore);

    public Task PruneHeartbeatHistory(DateTime cutoffUtc)
        => _heartbeatHistory.PruneHeartbeatHistory(cutoffUtc);
    // ── Service health — implementation in CosmosDbServiceHealthStore ──
    public Task<List<ServiceHealth>> GetServiceHealth() => _serviceHealth.GetServiceHealth();

    public Task<bool> TryClaimServiceProbe(string serviceId, DateTime dueBefore, string probeMessageId)
        => _serviceHealth.TryClaimServiceProbe(serviceId, dueBefore, probeMessageId);

    public Task<bool> SetServiceHealth(ServiceHealth serviceHealth)
        => _serviceHealth.SetServiceHealth(serviceHealth);

    public Task<List<string>> SweepTimedOutServiceProbes(DateTime cutoffUtc)
        => _serviceHealth.SweepTimedOutServiceProbes(cutoffUtc);

    // ── Monitor acknowledgements — implementation in CosmosDbEndpointAcknowledgementStore ──
    public Task<IReadOnlyList<EndpointAcknowledgement>> GetEndpointAcknowledgements() => _acknowledgements.GetEndpointAcknowledgements();

    public Task SetEndpointAcknowledgement(EndpointAcknowledgement acknowledgement) => _acknowledgements.SetEndpointAcknowledgement(acknowledgement);

    public Task<bool> RemoveEndpointAcknowledgement(string endpointId, string? expectedAcknowledgementId = null)
        => _acknowledgements.RemoveEndpointAcknowledgement(endpointId, expectedAcknowledgementId);
    // ── IMetricsStore — implementation in CosmosDbMetricsStore ──

    public Task<EndpointMetricsResult> GetEndpointMetrics(DateTime from, DateTime to) => _metrics.GetEndpointMetrics(from, to);

    public Task<EndpointLatencyMetricsResult> GetEndpointLatencyMetrics(DateTime from, DateTime to) => _metrics.GetEndpointLatencyMetrics(from, to);

    public Task<List<FailedMessageInfo>> GetFailedMessageInsights(DateTime from, DateTime to) => _metrics.GetFailedMessageInsights(from, to);

    public Task<TimeSeriesResult> GetTimeSeriesMetrics(DateTime from, DateTime to, int substringLength, string bucketLabel) => _metrics.GetTimeSeriesMetrics(from, to, substringLength, bucketLabel);

    public Task<EventTypeTimeSeriesResult> GetEventTypeTimeSeriesMetrics(DateTime from, DateTime to, int substringLength, string bucketLabel) => _metrics.GetEventTypeTimeSeriesMetrics(from, to, substringLength, bucketLabel);

    // ── IMonitorMetricsStore — implementation in CosmosDbMetricsStore and CosmosDbMessageTrackingStore ──

    public Task<LatencyTimeSeriesResult> GetLatencyTimeSeriesMetrics(DateTime from, DateTime to, int substringLength, string bucketLabel) => _metrics.GetLatencyTimeSeriesMetrics(from, to, substringLength, bucketLabel);

    public Task<int> GetBlockedSessionCount(string endpointId) => _messageTracking.GetBlockedSessionCount(endpointId);

    [LoggerMessage(
        EventId = ContainerTtlDisabledEventId,
        EventName = "CosmosContainerTtlDisabled",
        Level = LogLevel.Warning,
        Message = "Cosmos container '{ContainerId}' already exists with Time to Live disabled (DefaultTimeToLive is unset). EnableMessagesAndAuditsContainerTtl only applies when creating new containers; existing containers are never modified automatically. Enable Time to Live (On, no default) on '{ContainerId}' manually so document TTLs take effect.")]
    private static partial void LogCosmosContainerTtlDisabled(ILogger logger, string containerId);
}
