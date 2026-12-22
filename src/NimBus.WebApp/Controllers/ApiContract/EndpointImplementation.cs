using System.Globalization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.WebApp.ManagementApi;
using Microsoft.AspNetCore.Http;
using NimBus.Core;
using NimBus.Core.Endpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NimBus.Management.ServiceBus;
using NimBus.ServiceBus.Provisioning;
using System.Security.Claims;
using System.Text;
using System.Reflection;
using System.IO;
using NimBus.MessageStore.States;
using EndpointSubscription = NimBus.WebApp.ManagementApi.EndpointSubscription;
using System.Collections.Concurrent;
using TechnicalContact = NimBus.MessageStore.States.TechnicalContact;
using RecordBinding = NimBus.MessageStore.States.RecordBinding;
using CorrectionSetting = NimBus.MessageStore.States.CorrectionSetting;
using NimBus.WebApp.Services;
using System.Threading;
using Microsoft.Azure.Cosmos;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace NimBus.WebApp.Controllers;

public partial class EndpointImplementation : IEndpointApiController
{
    private readonly IPlatform platform;
    private readonly IConfiguration configuration;
    private readonly IMessageTrackingStore messageStore;
    private readonly ISubscriptionStore _subscriptionStore;
    private readonly IEndpointMetadataStore _metadataStore;
    private readonly IServiceBusManagement serviceBusManagement;
    private readonly IEndpointAuthorizationService _authorizationService;
    private readonly HttpContext _context;
    private readonly ILogger<EndpointImplementation> _logger;
    private readonly IAuditLogService _auditLogService;
    private readonly IStoreResultCache _storeResultCache;
    private readonly PayloadRedaction _payloadRedaction;
    private readonly EndpointOwnershipEditor _ownershipEditor;
    private readonly EndpointAlertSubscriptionRules _subscriptionRules;
    private const int InitialEvents = 40;
    private const int PagingEvents = 40;

    // Async storage and Service Bus admin calls are network I/O bound, not CPU bound.
    // Capping by ProcessorCount (4, or 2 on a small App Service) serialized large endpoint lists.
    private static readonly ParallelOptions IoBoundParallelOptions = new()
    {
        MaxDegreeOfParallelism = Math.Clamp(System.Environment.ProcessorCount * 4, 8, 16),
    };

    public EndpointImplementation(
        IHttpContextAccessor contextAccessor,
        IPlatform platform,
        IConfiguration configuration,
        IMessageTrackingStore messageStore,
        ISubscriptionStore subscriptionStore,
        IEndpointMetadataStore metadataStore,
        IServiceBusManagement serviceBusManagement,
        IEndpointAuthorizationService authorizationService,
        ILogger<EndpointImplementation> logger,
        IAuditLogService auditLogService,
        IStoreResultCache storeResultCache,
        PayloadRedaction payloadRedaction,
        EndpointOwnershipEditor? ownershipEditor = null,
        EndpointAlertSubscriptionRules? subscriptionRules = null)
    {
        this.platform = platform;
        this.configuration = configuration;
        this.messageStore = messageStore;
        _subscriptionStore = subscriptionStore;
        _metadataStore = metadataStore;
        this.serviceBusManagement = serviceBusManagement;
        this._authorizationService = authorizationService;
        _context = contextAccessor.HttpContext!;
        _logger = logger;
        _auditLogService = auditLogService;
        _storeResultCache = storeResultCache;
        _payloadRedaction = payloadRedaction;
        _ownershipEditor = ownershipEditor ?? new EndpointOwnershipEditor(platform);
        _subscriptionRules = subscriptionRules ?? new EndpointAlertSubscriptionRules(platform, EndpointAlertSubscriptionRules.OptionsFrom(configuration));
    }

    // The endpoint lists are filtered per-user: any role on the endpoint (or any
    // site role) makes it visible. Resolution is memoized per request, so the
    // sequential loop costs one snapshot lookup per endpoint, not one store hit.
    private async Task<List<string>> GetVisibleEndpointIdsAsync()
    {
        var visible = new List<string>();
        foreach (var endpoint in platform.Endpoints)
        {
            if (ShowEndpoint(endpoint.Id) && await _authorizationService.HasRoleAsync(AccessRole.Reader, endpoint.Id))
                visible.Add(endpoint.Id);
        }

        return visible;
    }

    public async Task<ActionResult<IEnumerable<string>>> EndpointIdsAllAsync()
    {
        var endpointIds = await GetVisibleEndpointIdsAsync();

        return new OkObjectResult(endpointIds);
    }

    public async Task<ActionResult<IEnumerable<EndpointStatusCount>>> EndpointstatusAllAsync()
    {
        var endpointIds = await GetVisibleEndpointIdsAsync();

        // Each count is an independent storage aggregate query (~100-500ms against
        // Cosmos); run them concurrently (bounded) rather than serially so a
        // 40-endpoint list doesn't block for many seconds. Results go into a
        // pre-sized array by index to preserve endpoint order.
        var endpointStateCounts = new EndpointStateCount[endpointIds.Count];

        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, endpointIds.Count), IoBoundParallelOptions, async (i, _) =>
            {
                endpointStateCounts[i] = await messageStore.DownloadEndpointStateCount(endpointIds[i]);
            });
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new NotFoundObjectResult("Endpoint container not found in database");
        }
        catch (EndpointNotFoundException)
        {
            return new NotFoundObjectResult("Endpoint container not found in database");
        }

        return new OkObjectResult(endpointStateCounts.Select(Mapper.EndpointStatusCountFromEndpointStateCount));
    }

    public async Task<ActionResult<IEnumerable<Event>>> EndpointstatusAsync(string endpointName)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointName);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointName))
            return new ForbidResult();

        try
        {
            var endpointState = await messageStore.DownloadEndpointStatePaging(endpointName, InitialEvents, "");
            if (endpointState == null)
            {
                return new NotFoundObjectResult("Endpoint not found");
            }

            var eventIds = endpointState.FailedEvents
                .Concat(endpointState.DeferredEvents)
                .Concat(endpointState.PendingEvents)
                .Distinct()
                .ToList();

            var events = await messageStore.GetEventsByIds(endpointName, eventIds);
            var res = events.ToDictionary(e => e.EventId, Mapper.EventFromMessageStoreEvent);

            if (!await _authorizationService.CanReadPiiAsync())
                await _payloadRedaction.RedactAsync(res.Values, messageStore);

            return new OkObjectResult(res);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }
        catch (EndpointNotFoundException)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }
    }

    public async Task<ActionResult<EndpointStatus>> GetApiEndpointstatusStatusEndpointNameAsync(string endpointName)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointName);
        if (endpointIdValid)
        {
            if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointName))
                return new ForbidResult();

            var endpoint = await messageStore.DownloadEndpointStatePaging(endpointName, InitialEvents, "");
            var status = Mapper.EndpointStatusFromEndpointState(endpoint!);
            if (!await _authorizationService.CanReadPiiAsync())
                await _payloadRedaction.RedactAsync(status.EnrichedUnresolvedEvents.ToList(), messageStore);
            return new OkObjectResult(status);
        }
        return new NotFoundObjectResult("Endpoint not found");
    }

    public async Task<ActionResult<SessionStatus>> GetEndpointSessionStatusAsync(string endpointId,
        string sessionId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (endpointIdValid)
        {
            if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
                return new ForbidResult();

            try
            {
                var sessionState = await messageStore.DownloadEndpointSessionStateCount(endpointId, sessionId);
                return new OkObjectResult(Mapper.SessionStatusFromSessionState(sessionState));
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
            }
            catch (EndpointNotFoundException)
            {
                return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
            }
        }
        return new NotFoundObjectResult("Endpoint not found");
    }

    public async Task<ActionResult<EndpointStatus>> PostApiEndpointStatusEndpointNameTokenAsync(
        ContinuationToken body, string endpointName)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointName);
        if (endpointIdValid)
        {
            if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointName))
                return new ForbidResult();

            var endpoint = await messageStore.DownloadEndpointStatePaging(endpointName, PagingEvents, body.Token);
            var status = Mapper.EndpointStatusFromEndpointState(endpoint!);
            if (!await _authorizationService.CanReadPiiAsync())
                await _payloadRedaction.RedactAsync(status.EnrichedUnresolvedEvents.ToList(), messageStore);
            return new OkObjectResult(status);
        }
        return new NotFoundObjectResult("Endpoint not found");
    }

    private bool ShowEndpoint(string endpointId)
        => EndpointVisibility.IsListed(endpointId, configuration.GetValue<string>("Environment"));


    public async Task<ActionResult<IEnumerable<EndpointStatusCount>>> GetEndpointStatusCountAllAsync()
    {
        var endpointIds = await GetVisibleEndpointIdsAsync();
        var counts = await DownloadCountsWithSubscriptionStatusAsync(endpointIds);
        return new OkObjectResult(counts);
    }

    public async Task<ActionResult<IEnumerable<EndpointStatusCount>>> PostApiEndpointStatusCountAsync(IEnumerable<string> body)
    {
        var endpointIds = new List<string>();
        foreach (var id in body as string[] ?? body.ToArray())
        {
            if (EndpointVerificationService.EndpointExists(platform, id)
                && await _authorizationService.HasRoleAsync(AccessRole.Reader, id))
            {
                endpointIds.Add(id);
            }
        }

        var counts = await DownloadCountsWithSubscriptionStatusAsync(endpointIds);
        return new OkObjectResult(counts);
    }

    private async Task<List<EndpointStatusCount>> DownloadCountsWithSubscriptionStatusAsync(List<string> endpointIds)
    {
        if (endpointIds.Count == 0)
        {
            return [];
        }

        // State counts (UnresolvedEvents) and subscription status (EndpointMetadata + Service Bus
        // probe) are independent I/O paths: run both concurrently so wall-clock latency is max()
        // rather than sum(), and preserve input order via a pre-sized array.
        var counts = new EndpointStatusCount[endpointIds.Count];
        var countsTask = Parallel.ForEachAsync(
            Enumerable.Range(0, endpointIds.Count),
            IoBoundParallelOptions,
            async (i, _) =>
            {
                counts[i] = await DownloadStatusOrStubAsync(endpointIds[i]);
            });
        var subscriptionStatusTask = ResolveCachedSubscriptionStatusesAsync(endpointIds);

        await Task.WhenAll(countsTask, subscriptionStatusTask);
        ApplyResolvedSubscriptionStatuses(counts, await subscriptionStatusTask);
        return [.. counts];
    }

    // Cached below the per-user role filtering, which happens at the call sites above.
    private Task<EndpointStatusCount> DownloadStatusOrStubAsync(string endpointId)
        => EndpointStatusProjection.ReadOrStubAsync(_storeResultCache, messageStore, _logger, endpointId);

    public async Task<ActionResult<IEnumerable<Event>>> GetEndpointStatusIdAsync(string endpointName)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointName);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointName))
            return new ForbidResult();

        try
        {
            var endpointState = await messageStore.DownloadEndpointStatePaging(endpointName, InitialEvents, "");
            if (endpointState == null)
            {
                return new NotFoundObjectResult("Endpoint not found");
            }

            var eventIds = endpointState.FailedEvents
                .Concat(endpointState.DeferredEvents)
                .Concat(endpointState.PendingEvents)
                .Distinct()
                .ToList();

            var events = await messageStore.GetEventsByIds(endpointName, eventIds);
            var res = events.ToDictionary(e => e.EventId, Mapper.EventFromMessageStoreEvent);

            if (!await _authorizationService.CanReadPiiAsync())
                await _payloadRedaction.RedactAsync(res.Values, messageStore);

            return new OkObjectResult(res);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }
        catch (EndpointNotFoundException)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }
    }

    public async Task<ActionResult<IEnumerable<string>>> GetEndpointsAllAsync()
    {
        var endpointIds = await GetVisibleEndpointIdsAsync();

        return new OkObjectResult(endpointIds);
    }

    public async Task<ActionResult<EndpointStatusCount>> GetEndpointStatusCountIdAsync(string endpointName)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointName);
        if (endpointIdValid)
        {
            if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointName))
            {
                await _auditLogService.LogAuditAsync(MessageAuditType.GetEndpointDetails, _context,
                    accessDenied: true, endpointId: endpointName);
                return new ForbidResult();
            }

            await _auditLogService.LogAuditAsync(MessageAuditType.GetEndpointDetails, _context,
                endpointId: endpointName);

            try
            {
                var state = await messageStore.DownloadEndpointStateCount(endpointName);
                var result = Mapper.EndpointStatusCountFromEndpointStateCount(state);
                await StampSubscriptionStatusAsync([result]);

                return new OkObjectResult(result);
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return new NotFoundObjectResult($"Endpoint container '{endpointName}' not found in database");
            }
            catch (EndpointNotFoundException)
            {
                return new NotFoundObjectResult($"Endpoint container '{endpointName}' not found in database");
            }
        }
        return new NotFoundObjectResult("Endpoint not found");
    }

    public async Task<ActionResult<EndpointStatus>> PostEndpointStatusIdTokenAsync(ContinuationToken body,
        string endpointName)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointName);
        if (endpointIdValid)
        {
            if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointName))
                return new ForbidResult();

            var endpoint = await messageStore.DownloadEndpointStatePaging(endpointName, PagingEvents, body.Token);
            var status = Mapper.EndpointStatusFromEndpointState(endpoint!);
            if (!await _authorizationService.CanReadPiiAsync())
                await _payloadRedaction.RedactAsync(status.EnrichedUnresolvedEvents.ToList(), messageStore);
            return new OkObjectResult(status);
        }
        return new NotFoundObjectResult("Endpoint not found");
    }

    public async Task<ActionResult<SessionStatus>> GetEndpointSessionIdAsync(string endpointId, string sessionId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (endpointIdValid)
        {
            if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
                return new ForbidResult();

            try
            {
                var sessionState = await messageStore.DownloadEndpointSessionStateCount(endpointId, sessionId);
                return new OkObjectResult(Mapper.SessionStatusFromSessionState(sessionState));
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
            }
            catch (EndpointNotFoundException)
            {
                return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
            }
        }
        return new NotFoundObjectResult("Endpoint not found");
    }

    public async Task<ActionResult<IEnumerable<SessionStatus>>> PostEndpointSessionsBatchAsync(IEnumerable<string> body, string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();

        try
        {
            var sessionStates = await messageStore.DownloadEndpointSessionStateCountBatch(endpointId, body);
            var result = sessionStates.Select(Mapper.SessionStatusFromSessionState).ToList();
            return new OkObjectResult(result);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
        }
        catch (EndpointNotFoundException)
        {
            return new NotFoundObjectResult($"Endpoint container '{endpointId}' not found in database");
        }
    }

    public async Task<IActionResult> PostEndpointPurgeAsync(string endpointName)
    {
        // Purge requires endpoint Owner everywhere; outside explicit development
        // environments ("dev" and "development"), only a SITE Owner may purge.
        if (!await _authorizationService.HasRoleAsync(AccessRole.Owner, endpointName))
        {
            await _auditLogService.LogAuditAsync(MessageAuditType.PurgeMessages, _context,
                accessDenied: true, endpointId: endpointName);
            return new ForbidResult();
        }

        // Fail closed on any environment outside the development allowlist, including
        // missing or blank configuration, so production-like names are always protected.
        var env = configuration["Environment"]?.Trim();
        var isSiteOwner = await _authorizationService.HasRoleAsync(AccessRole.Owner);
        var isDevelopment =
            string.Equals(env, "dev", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(env, "development", StringComparison.OrdinalIgnoreCase);
        if (!isSiteOwner && !isDevelopment)
        {
            await _auditLogService.LogAuditAsync(MessageAuditType.PurgeMessages, _context,
                accessDenied: true, endpointId: endpointName,
                data: $"Environment={(string.IsNullOrEmpty(env) ? "(missing)" : env)}");
            return new NotFoundObjectResult("Purging this endpoint requires a site Owner in this environment.");
        }

        // Validate endpoint
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointName);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        // Purge endpoint
        var isPurged = await messageStore.PurgeMessages(endpointName);

        // Discard the subscription's backlog by recreating it from the same declaration
        // `nb topology apply` provisions, so the purge cannot drift from provisioning.
        // The rebuilder is resolved here rather than injected so the constructor, which
        // Akaule.NimBus.WebApp publishes, keeps its signature.
        var topologyRebuilder = _context.RequestServices.GetRequiredService<ITopologyRebuilder>();
        await serviceBusManagement.DeleteSubscription(endpointName, endpointName);
        await topologyRebuilder.EnsureSubscriptionAsync(
            endpointName, TopologyDescriptor.EndpointSubscription(endpointName));
        _storeResultCache.Remove(EndpointStateCountCache.CacheKey(endpointName));
        _storeResultCache.Remove(EndpointSubscriptionStatusCache.CacheKey(endpointName));

        await _auditLogService.LogAuditAsync(MessageAuditType.PurgeMessages, _context,
            endpointId: endpointName);

        if (isPurged)
            return new OkObjectResult($"{endpointName} is purged");

        return new NotFoundObjectResult($"{endpointName} couldn't be found");
    }

    public async Task<ActionResult<EndpointSubscriptionCreated>> PostEndpointSubscribeAsync(EndpointSubscription body, string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await _authorizationService.HasRoleAsync(AccessRole.Owner, endpointId))
        {
            await _auditLogService.LogAuditAsync(
                MessageAuditType.AlertSubscriptionCreated,
                _context,
                accessDenied: true,
                data: EndpointAlertSubscriptionRules.AuditData(new AlertSubscriptionAudit(
                    endpointId, null, body?.Type, body?.Frequency ?? 0, body?.EventTypes, body?.Url, EndpointAlertSubscriptionRules.UiChannel)),
                endpointId: endpointId);
            return new ForbidResult();
        }

        // Validated here so every storage provider answers 400 to the same input. The rules for
        // a webhook are the ones the Resolver applies when it delivers.
        if (body is null)
        {
            return new BadRequestObjectResult("type must be mail, webhook, or both separated by a semicolon.");
        }

        var invalid = _subscriptionRules.Validate(body.Type, body.Mail, body.Frequency, body.Url, out var types);
        if (invalid is not null)
        {
            return new BadRequestObjectResult(invalid);
        }

        var isWebhook = types.Contains(EndpointSubscriptionTypes.Webhook);

        // Owner identity uses the SAME null-safe resolution the delete path
        // checks against (GetCurrentUserName). An oid/groups-only principal has
        // no name claim — creating an ownerless subscription would make it
        // undeletable for that same non-admin manager, so reject instead.
        var author = GetCurrentUsersMail() ?? _authorizationService.GetCurrentUserName();
        if (string.IsNullOrEmpty(author))
        {
            return new BadRequestObjectResult(
                "The authenticated identity carries no name claim to record as the subscription owner.");
        }

        // Audited before the write, and not made when it cannot be audited. The store assigns the
        // id, so the row has none.
        try
        {
            await _auditLogService.LogRequiredAuditAsync(
                MessageAuditType.AlertSubscriptionCreated,
                _context,
                data: EndpointAlertSubscriptionRules.AuditData(new AlertSubscriptionAudit(
                    endpointId, null, string.Join(';', types), body.Frequency, body.EventTypes, body.Url, EndpointAlertSubscriptionRules.UiChannel)),
                endpointId: endpointId);
        }
        catch (AuditUnavailableException)
        {
            return new ObjectResult("The change could not be audited, so it was not made.") { StatusCode = StatusCodes.Status503ServiceUnavailable };
        }

        var subscription = await _subscriptionStore.SubscribeToEndpointNotification(endpointId, body.Mail,
            string.Join(';', types), author, body.Url, body.EventTypes, body.Payload, body.Frequency);
        if (subscription is null)
        {
            return new ObjectResult("The subscription could not be stored.") { StatusCode = StatusCodes.Status500InternalServerError };
        }

        return new OkObjectResult(new EndpointSubscriptionCreated
        {
            Id = subscription.Id,
            Type = subscription.Type,
            Mail = subscription.Mail,
            Url = subscription.Url,
            AuthorId = subscription.AuthorId,
            EventTypes = subscription.EventTypes,
            Frequency = subscription.Frequency,
            // The secret is derived, never stored: this response is the only place it is shown.
            SigningSecret = isWebhook ? EndpointAlertWebhook.DeriveSigningSecret(_subscriptionRules.Options.SigningKey!, subscription.Id) : null,
        });
    }

    public async Task<IActionResult> DeleteEndpointSubscribeAsync(SubscriptionAuthor body, string endpointId)
    {
        // Validate endpoint
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await _authorizationService.HasRoleAsync(AccessRole.Owner, endpointId))
        {
            await _auditLogService.LogAuditAsync(
                MessageAuditType.AlertSubscriptionDeleted,
                _context,
                accessDenied: true,
                data: EndpointAlertSubscriptionRules.AuditData(new AlertSubscriptionAudit(
                    endpointId, body?.Id, null, 0, null, null, EndpointAlertSubscriptionRules.UiChannel)),
                endpointId: endpointId);
            return new ForbidResult();
        }

        if (string.IsNullOrEmpty(body?.Id))
        {
            return new BadRequestObjectResult("Subscription id is required.");
        }

        // The store deletes by global subscription id, so first pin the id to
        // THIS endpoint — a manager of endpoint A must not be able to delete
        // endpoint B's subscriptions by guessing ids.
        var subscriptions = await _subscriptionStore.GetSubscriptionsOnEndpoint(endpointId);
        var subscription = subscriptions.FirstOrDefault(s => string.Equals(s.Id, body.Id, StringComparison.Ordinal));
        if (subscription == null)
        {
            return new NotFoundObjectResult("Subscription not found on this endpoint");
        }

        // Ownership comes from authenticated claims, never from the request
        // body: only the subscription's author (or a platform administrator)
        // may remove it. Admin access is evaluated first so a principal whose
        // claims carry no display name (groups/oid only) can still delete —
        // the claim lookups are null-safe. Both name resolutions are accepted
        // because creation records GetCurrentUsersMail() ?? GetCurrentUserName()
        // and the two can surface different claims for the same principal.
        if (!await _authorizationService.HasRoleAsync(AccessRole.Owner))
        {
            var candidates = new[] { _authorizationService.GetCurrentUserName(), GetCurrentUsersMail() };
            var isOwner = candidates.Any(c => !string.IsNullOrEmpty(c)
                && string.Equals(subscription.AuthorId, c, StringComparison.OrdinalIgnoreCase));
            if (!isOwner)
            {
                await _auditLogService.LogAuditAsync(
                    MessageAuditType.AlertSubscriptionDeleted,
                    _context,
                    accessDenied: true,
                    data: SubscriptionAuditData(endpointId, subscription),
                    endpointId: endpointId);
                return new ForbidResult();
            }
        }

        // Audited before the delete, and not made when it cannot be audited.
        try
        {
            await _auditLogService.LogRequiredAuditAsync(
                MessageAuditType.AlertSubscriptionDeleted,
                _context,
                data: SubscriptionAuditData(endpointId, subscription),
                endpointId: endpointId);
        }
        catch (AuditUnavailableException)
        {
            return new ObjectResult("The change could not be audited, so it was not made.") { StatusCode = StatusCodes.Status503ServiceUnavailable };
        }

        var success = await _subscriptionStore.DeleteSubscription(subscription.Id);

        if (success)
            return new OkResult();

        return new BadRequestResult();
    }

    /// <summary>The audit data of a stored subscription: its URL's scheme and host only, never its mail address.</summary>
    private static string SubscriptionAuditData(string endpointId, NimBus.MessageStore.States.EndpointSubscription subscription)
        => EndpointAlertSubscriptionRules.AuditData(new AlertSubscriptionAudit(
            endpointId, subscription.Id, subscription.Type, subscription.Frequency, subscription.EventTypes,
            subscription.Url, EndpointAlertSubscriptionRules.UiChannel));

    async Task<ActionResult<IEnumerable<EndpointSubscription>>> IEndpointApiController.GetEndpointSubscribeAsync(
        string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        // Subscriptions expose recipient mail addresses / webhook urls — gate the
        // listing on owning the endpoint like the other subscription-admin ops.
        if (!await _authorizationService.HasRoleAsync(AccessRole.Owner, endpointId))
        {
            return new ForbidResult();
        }

        var subscriptions = await _subscriptionStore.GetSubscriptionsOnEndpoint(endpointId);
        var mapped = Mapper.SubscriptionsFromEndpointsubscriptions(subscriptions);

        // Subscription payload filters are payload fragments — visible only to
        // PiiReaders.
        if (!await _authorizationService.CanReadPiiAsync())
            mapped.ForEach(s => PayloadRedaction.RedactSubscription(s));

        return new OkObjectResult(mapped);
    }

    private string? GetCurrentUsersMail()
    {
        var name = _context.User.Identities.FirstOrDefault()?.Name;

        // Null-safe: a groups/oid-only principal has no Name claim — that must
        // not turn into a 500.
        if (string.IsNullOrEmpty(name))
            name = _context.User.FindFirst(ClaimTypes.Name)?.Value;

        return name;
    }

    public async Task<ActionResult<string>> GetEndpointRoleAssignmentScriptAsync(string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();

        var builder = new StringBuilder();

        var subscriptionId = configuration.GetSection("ServiceBusManagement:SubscriptionId").Value;
        var environment = configuration.GetSection("Environment").Value;
        var resourceGroupName = configuration.GetSection("ServiceBusManagement:ResourceGroupName").Value;
        var serviceBusNamespace = configuration.GetSection("ServiceBusNamespace").Value;
        var endpoint = platform.Endpoints.FirstOrDefault(ep => ep.Id.Equals(endpointId, StringComparison.OrdinalIgnoreCase));

        if (endpoint == null)
        {
            return new NotFoundObjectResult($"Endpoint '{endpointId}' not found");
        }

        var principals = endpoint.RoleAssignments
            .Where(x => x.Environment.Equals(environment, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.PrincipalId).ToList();
        if (principals.Count > 0)
        {
            await using Stream? stream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("NimBus.WebApp.Resources.EndpointRoleAssignment.ps1");
            if (stream != null)
            {
                using var reader = new StreamReader(stream);
                builder.AppendLine(CultureInfo.InvariantCulture, $"$subscription =\"{subscriptionId}\" \n");
                builder.AppendLine(CultureInfo.InvariantCulture, $"$resourceGroupName = \"{resourceGroupName}\" \n");
                builder.Append(await reader.ReadToEndAsync());
                builder.AppendLine();
                foreach (var principal in principals)
                {
                    builder.AppendLine(CultureInfo.InvariantCulture,
                        $"Assign-ServiceBusSubscription -assigneeId \"{principal}\" -serviceBusNamespace \"{serviceBusNamespace}\" -topic \"{endpoint.Id}\" -subscription \"{endpoint.Id}\" \n");
                }
            }
        }

        return new OkObjectResult(builder.ToString());
    }

    public async Task<IActionResult> PostEndpointSubscriptionstatusAsync(string body, string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        // Resolve the audit-type up front; both branches need it for the
        // access-denied path and the success path.
        MessageAuditType? auditType = body switch
        {
            "enable" => MessageAuditType.EnableEndpoint,
            "disable" => MessageAuditType.DisableEndpoint,
            _ => null,
        };

        if (auditType.HasValue && !await _authorizationService.HasRoleAsync(AccessRole.Owner, endpointId))
        {
            await _auditLogService.LogAuditAsync(auditType.Value, _context,
                accessDenied: true, endpointId: endpointId);
            return new ForbidResult();
        }

        var endpointManagement = new EndpointManagement(serviceBusManagement);
        switch (body)
        {
            case "enable":
                {
                    await endpointManagement.EnableEndpoint(endpointId);
                    var saved = await EndpointMetadataWriter.TrySetSubscriptionStatusAsync(_metadataStore, endpointId, true);
                    if (!saved)
                    {
                        throw new InvalidOperationException($"Could not save subscription status for endpoint '{endpointId}' due to concurrent metadata writes.");
                    }

                    _storeResultCache.Remove(EndpointSubscriptionStatusCache.CacheKey(endpointId));
                    await _auditLogService.LogAuditAsync(MessageAuditType.EnableEndpoint, _context,
                        endpointId: endpointId);
                    if (await endpointManagement.IsEndpointActive(endpointId))
                        return new OkObjectResult($"{endpointId} is active");
                    break;
                }
            case "disable":
                {
                    await endpointManagement.DisableEndpoint(endpointId);
                    var saved = await EndpointMetadataWriter.TrySetSubscriptionStatusAsync(_metadataStore, endpointId, false);
                    if (!saved)
                    {
                        throw new InvalidOperationException($"Could not save subscription status for endpoint '{endpointId}' due to concurrent metadata writes.");
                    }

                    _storeResultCache.Remove(EndpointSubscriptionStatusCache.CacheKey(endpointId));
                    await _auditLogService.LogAuditAsync(MessageAuditType.DisableEndpoint, _context,
                        endpointId: endpointId);
                    if (!await endpointManagement.IsEndpointActive(endpointId))
                        return new OkObjectResult($"{endpointId} is disable");
                    break;
                }
        }

        return new NotFoundObjectResult($"{endpointId} status not set");
    }

    public async Task<ActionResult<string>> GetEndpointSubscriptionstatusAsync(string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();

        var endpointManagement = new EndpointManagement(serviceBusManagement);
        var subscriptionState = await endpointManagement.GetEndpointSubscriptionState(endpointId);
        if (subscriptionState == SubscriptionState.Active)
        {
            return new OkObjectResult($"active");
        }

        if (subscriptionState == SubscriptionState.NotFound)
        {
            return new OkObjectResult("not-found");
        }

        return new OkObjectResult("disabled");
    }

    public async Task<IActionResult> PostEndpointSendstatusAsync(string body, string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        MessageAuditType? auditType = body switch
        {
            "enable" => MessageAuditType.EnableEndpointSend,
            "disable" => MessageAuditType.DisableEndpointSend,
            _ => null,
        };

        if (auditType.HasValue && !await _authorizationService.HasRoleAsync(AccessRole.Owner, endpointId))
        {
            await _auditLogService.LogAuditAsync(auditType.Value, _context,
                accessDenied: true, endpointId: endpointId);
            return new ForbidResult();
        }

        var endpointManagement = new EndpointManagement(serviceBusManagement);
        switch (body)
        {
            case "enable":
                {
                    await endpointManagement.EnableEndpointSend(endpointId);
                    await _auditLogService.LogAuditAsync(MessageAuditType.EnableEndpointSend, _context,
                        endpointId: endpointId);
                    if (await endpointManagement.GetEndpointSendState(endpointId) == TopicSendState.Enabled)
                        return new OkObjectResult($"{endpointId} send is active");
                    break;
                }
            case "disable":
                {
                    await endpointManagement.DisableEndpointSend(endpointId);
                    await _auditLogService.LogAuditAsync(MessageAuditType.DisableEndpointSend, _context,
                        endpointId: endpointId);
                    if (await endpointManagement.GetEndpointSendState(endpointId) == TopicSendState.SendDisabled)
                        return new OkObjectResult($"{endpointId} send is disabled");
                    break;
                }
        }

        return new NotFoundObjectResult($"{endpointId} send status not set");
    }

    public async Task<ActionResult<string>> GetEndpointSendstatusAsync(string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();

        var endpointManagement = new EndpointManagement(serviceBusManagement);
        var sendState = await endpointManagement.GetEndpointSendState(endpointId);
        if (sendState == TopicSendState.Enabled)
        {
            return new OkObjectResult($"active");
        }

        if (sendState == TopicSendState.NotFound)
        {
            return new OkObjectResult("not-found");
        }

        return new OkObjectResult("disabled");
    }

    public async Task<ActionResult<Metadata>> GetMetadataEndpointAsync(string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        if (!await _authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
            return new ForbidResult();

        var metadata = await _metadataStore.GetEndpointMetadata(endpointId);
        if (metadata == null)
            return new NotFoundObjectResult($"Metadata for {endpointId} not found");
        if (metadata.SubscriptionStatus == null)
        {
            await SetSubscriptionStatusMetadata(metadata);
        }

        return new OkObjectResult(Mapper.MetadataFromEndpointMetadata(metadata));
    }




    public async Task<ActionResult<IEnumerable<MetadataShort>>> PostApiMetadatashortAsync(IEnumerable<string> body)
    {
        // Per-endpoint Reader filter (like the status-count batch) so an
        // endpoint-scoped Reader still gets metadata for their endpoints.
        var endpointIds = new List<string>();
        foreach (var id in body)
        {
            if (await _authorizationService.HasRoleAsync(AccessRole.Reader, id))
                endpointIds.Add(id);
        }

        foreach (var id in endpointIds)
        {
            if (!EndpointVerificationService.EndpointExists(platform, id))
            {
                return new NotFoundObjectResult(string.Create(CultureInfo.InvariantCulture, $"Endpoint with id {id} not found"));
            }
        }

        var metadataList = await ResolveMetadataWithSubscriptionStatusAsync(endpointIds);

        return new OkObjectResult(Mapper.MetadataShortFromList(metadataList));
    }

    /// <summary>
    /// Endpoint metadata for the given ids, with every unknown SubscriptionStatus
    /// probed and persisted. Endpoints with no stored metadata get a blank record
    /// so the caller always gets one entry per requested id.
    /// </summary>
    private async Task<List<EndpointMetadata>> ResolveMetadataWithSubscriptionStatusAsync(List<string> endpointIds)
    {
        var metadataList = await _metadataStore.GetMetadatas(endpointIds)
            ?? endpointIds.Select(x => new EndpointMetadata { EndpointId = x }).ToList();

        foreach (var s in endpointIds.Where(s => !metadataList.Exists(m => m.EndpointId.Equals(s, StringComparison.OrdinalIgnoreCase))))
        {
            metadataList.Add(new EndpointMetadata { EndpointId = s });
        }

        // Each probe is an independent Service Bus admin REST call (~100-500ms);
        // run them concurrently (bounded) rather than serially so a 40-endpoint
        // list doesn't block for many seconds. Each call mutates its own metadata
        // object, so there's no shared state to guard.
        var pendingStatus = metadataList.Where(m => m.SubscriptionStatus == null);
        await Parallel.ForEachAsync(pendingStatus, IoBoundParallelOptions, async (endpointMetadata, _) =>
        {
            await SetSubscriptionStatusMetadata(endpointMetadata);
        });

        return metadataList;
    }

    private sealed record CachedSubscriptionStatus(bool? IsEnabled);

    /// <summary>
    /// Resolves receive-enabled flags for <paramref name="endpointIds"/> through the short-TTL
    /// per-endpoint cache. On cache hits this avoids both the metadata store (and SQL heartbeat
    /// join) and repeated Service Bus admin probes; on misses a single lazy batch query loads
    /// stored metadata for the request and only unknown endpoints probe Service Bus concurrently.
    /// </summary>
    private async Task<Dictionary<string, bool?>> ResolveCachedSubscriptionStatusesAsync(List<string> endpointIds)
    {
        var lazyBatchMetadata = new Lazy<Task<Dictionary<string, EndpointMetadata>>>(async () =>
        {
            var metadataList = await _metadataStore.GetMetadatas(endpointIds)
                ?? endpointIds.Select(x => new EndpointMetadata { EndpointId = x }).ToList();
            var map = new Dictionary<string, EndpointMetadata>(StringComparer.OrdinalIgnoreCase);
            foreach (var metadata in metadataList)
            {
                if (!string.IsNullOrEmpty(metadata.EndpointId))
                {
                    map[metadata.EndpointId] = metadata;
                }
            }
            return map;
        });

        var resolved = new ConcurrentDictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(endpointIds, IoBoundParallelOptions, async (endpointId, _) =>
        {
            var cached = await _storeResultCache.GetOrCreateAsync(
                EndpointSubscriptionStatusCache.CacheKey(endpointId),
                EndpointSubscriptionStatusCache.Ttl,
                async () =>
                {
                    var batch = await lazyBatchMetadata.Value;
                    var metadata = batch.TryGetValue(endpointId, out var stored)
                        ? stored
                        : new EndpointMetadata { EndpointId = endpointId };

                    if (metadata.SubscriptionStatus == null)
                    {
                        await SetSubscriptionStatusMetadata(metadata);
                    }

                    return new CachedSubscriptionStatus(metadata.SubscriptionStatus);
                });

            resolved[endpointId] = cached.IsEnabled;
        });

        return new Dictionary<string, bool?>(resolved, StringComparer.OrdinalIgnoreCase);
    }

    private static void ApplyResolvedSubscriptionStatuses(
        IEnumerable<EndpointStatusCount> counts,
        IReadOnlyDictionary<string, bool?> statuses)
    {
        foreach (var count in counts)
        {
            if (count.EndpointId is { Length: > 0 } endpointId
                && statuses.TryGetValue(endpointId, out var isEnabled)
                && isEnabled is { } known)
            {
                count.SubscriptionStatus = known ? "active" : "disabled";
            }
        }
    }

    /// <summary>
    /// Stamps EndpointStatusCount.SubscriptionStatus onto freshly built counts.
    /// The receive-enabled flag lives on endpoint metadata, not on the state-count
    /// aggregate, so every count path has to join it in — without this the field
    /// is always null on the wire and the endpoints list can never show an
    /// endpoint as Disabled or its subscription as missing.
    /// </summary>
    private async Task StampSubscriptionStatusAsync(IReadOnlyCollection<EndpointStatusCount> counts)
    {
        var endpointIds = counts
            .Select(c => c.EndpointId)
            .Where(id => !string.IsNullOrEmpty(id))
            .ToList();

        if (endpointIds.Count == 0)
        {
            return;
        }

        // Only a status the metadata actually knows is reported. A null flag means "unknown", not
        // "missing": the emulator has no reachable admin REST port and real Azure has outages,
        // and claiming "not-found" would label a healthy endpoint as Subscription Missing.
        var statuses = await ResolveCachedSubscriptionStatusesAsync(endpointIds);
        ApplyResolvedSubscriptionStatuses(counts, statuses);
    }


    public async Task<IActionResult> PostMetadataEndpointAsync(Metadata body, string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        // Metadata writes were previously ungated — editing ownership
        // and contact records is an endpoint-Owner operation.
        if (!await _authorizationService.HasRoleAsync(AccessRole.Owner, endpointId))
        {
            return new ForbidResult();
        }

        if (body is null)
        {
            return new BadRequestObjectResult("A metadata body is required.");
        }

        if (!string.IsNullOrEmpty(body.Id) && !string.Equals(body.Id, endpointId, StringComparison.OrdinalIgnoreCase))
        {
            return new BadRequestObjectResult("The metadata id must match the endpoint in the route.");
        }

        // Read-modify-write: the request replaces every ownership field, so the heartbeat and
        // subscription state the store keeps on the same record (and Cosmos keeps in the same
        // document) stays.
        var existing = await _metadataStore.GetEndpointMetadata(endpointId);
        var patch = FullReplacement(body);
        var merged = EndpointOwnershipEditor.Merge(endpointId, existing, patch).Merged;

        var write = _ownershipEditor.Prepare(merged, existing);
        if (write.Error is not null)
        {
            return new BadRequestObjectResult(write.Error);
        }

        var metadata = write.Normalized!;
        var before = EndpointOwnershipEditor.Projection(existing);

        try
        {
            await _auditLogService.LogRequiredAuditAsync(
                MessageAuditType.UpdateEndpointMetadata,
                _context,
                data: System.Text.Json.JsonSerializer.Serialize(new { before, after = EndpointOwnershipEditor.Projection(metadata) }),
                endpointId: endpointId);
        }
        catch (AuditUnavailableException)
        {
            return new ObjectResult("The change could not be audited, so it was not made.") { StatusCode = StatusCodes.Status503ServiceUnavailable };
        }

        var saved = await EndpointMetadataWriter.TrySaveOwnershipAsync(
            _metadataStore,
            _ownershipEditor,
            endpointId,
            existing,
            metadata,
            patch);
        if (!saved)
        {
            return new ConflictObjectResult("The endpoint's ownership was changed while saving. Reload and try again.");
        }

        return new OkObjectResult(true);
    }

    /// <summary>The REST body as a patch that sets every ownership field: a missing field is cleared.</summary>
    private static EndpointOwnershipPatch FullReplacement(Metadata body) => new()
    {
        Owner = PatchValue.Set<string?>(body.EndpointOwner),
        Team = PatchValue.Set<string?>(body.EndpointOwnerTeam),
        Email = PatchValue.Set<string?>(body.EndpointOwnerEmail),
        TechnicalContacts = PatchValue.Set<IReadOnlyList<TechnicalContact>?>(body.TechnicalContacts?
            .Select(c => c is null ? null! : new TechnicalContact { Name = c.Name, Email = c.Email })
            .ToList()),
        SourceSystem = PatchValue.Set<string?>(body.SourceSystem),
        RepositoryUrl = PatchValue.Set<string?>(body.RepositoryUrl),
        TicketLinkTemplate = PatchValue.Set<string?>(body.TicketLinkTemplate),
        AdapterMcpUrl = PatchValue.Set<string?>(body.AdapterMcpUrl),
        RecordBindings = PatchValue.Set<IReadOnlyList<RecordBinding>?>(body.RecordBindings?
            .Select(b => b is null ? null! : new RecordBinding { EventTypeId = b.EventTypeId, PayloadPath = b.PayloadPath, Entity = b.Entity })
            .ToList()),
        CorrectionSettings = PatchValue.Set<IReadOnlyList<CorrectionSetting>?>(body.CorrectionSettings?
            .Select(s => s is null ? null! : new CorrectionSetting
            {
                EventTypeId = s.EventTypeId,
                PayloadPath = s.PayloadPath,
                EvidenceRecordPath = s.EvidenceRecordPath,
                EvidenceField = s.EvidenceField,
            })
            .ToList()),
        ApprovalExpiryHours = PatchValue.Set<int?>(body.ApprovalExpiryHours),
    };

    private async Task SetSubscriptionStatusMetadata(EndpointMetadata metadata)
    {
        // Querying the Service Bus admin REST endpoint can fail in two known
        // scenarios: (1) running against the emulator, whose admin REST port
        // (5300) isn't reachable through the standard connection string the
        // SDK uses, and (2) transient real-Azure outages during page loads.
        // Either way, a single subscription-status probe failing should not
        // 500 the entire endpoints list — leave SubscriptionStatus null
        // ("unknown") and let the page still render.
        SubscriptionState? subscriptionState = null;
        try
        {
            var endpointManagement = new EndpointManagement(serviceBusManagement);
            subscriptionState = await endpointManagement.GetEndpointSubscriptionState(metadata.EndpointId);
        }
        catch (Exception ex)
        {
            // Swallow — SubscriptionStatus stays null, surfaced in UI as "unknown".
            LogSubscriptionStatusProbeFailed(_logger, ex, metadata.EndpointId);
        }

        metadata.SubscriptionStatus = subscriptionState switch
        {
            SubscriptionState.Active => true,
            SubscriptionState.Disabled => false,
            _ => null,
        };

        // Only spend RU persisting a *known* status. A failed/unknown probe leaves
        // SubscriptionStatus null for this render without a redundant "unknown"
        // upsert (the previous code wrote on every probe, including failures).
        if (metadata.SubscriptionStatus != null)
        {
            var saved = await EndpointMetadataWriter.TrySetSubscriptionStatusAsync(
                _metadataStore,
                metadata.EndpointId,
                metadata.SubscriptionStatus.Value);
            if (!saved)
            {
                LogSubscriptionStatusPersistConflict(_logger, metadata.EndpointId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Subscription status probe failed for endpoint {EndpointId}; treating status as unknown.")]
    private static partial void LogSubscriptionStatusProbeFailed(ILogger logger, Exception exception, string endpointId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not persist probed subscription status for endpoint {EndpointId} after concurrent metadata writes.")]
    private static partial void LogSubscriptionStatusPersistConflict(ILogger logger, string endpointId);
}
