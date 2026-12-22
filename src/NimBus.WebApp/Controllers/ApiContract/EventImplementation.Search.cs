using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Cosmos;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NimBus.WebApp.Mcp.Operations;
using System.Net;

namespace NimBus.WebApp.Controllers.ApiContract;

public partial class EventImplementation
{
    public async Task<ActionResult<SearchResponse>> PostApiEventEndpointIdGetByFilterAsync(SearchRequest body, string endpointId)
    {
        var endpointIdValid = EndpointVerificationService.EndpointExists(platform, endpointId);
        if (!endpointIdValid)
        {
            return new NotFoundObjectResult("Endpoint not found");
        }

        // Canonical casing keeps the audit rows and the exact-match
        // enrichment lookups (resubmit counts, report flags) consistent
        // regardless of the casing the request arrived with.
        endpointId = CanonicalEndpointId(endpointId);

        // Pass the search filter (serialized) as Data so
        // operators answering "what searches has user X run?" see the
        // query parameters, not just the bare action. The payload term itself is
        // replaced by its hash: endpoint Readers can read this row through the
        // scoped audit search, and the term can be a sensitive value.
        var searchDataJson = SearchAuditData(body);

        if (!await authorizationService.HasRoleAsync(AccessRole.Reader, endpointId))
        {
            await auditLogService.LogAuditAsync(MessageAuditType.SearchEvents, httpContextAccessor.HttpContext!,
                accessDenied: true, data: searchDataJson, endpointId: endpointId);
            return new ForbidResult();
        }

        var canReadPii = await authorizationService.CanReadPiiAsync();

        // A raw predicate can reveal sensitive values through hit/miss results.
        // Ordinary Readers may search only verified non-sensitive receiving contracts.
        string[]? nonSensitiveTypes = null;
        if (!canReadPii && !string.IsNullOrWhiteSpace(body.EventFilter?.Payload))
        {
            nonSensitiveTypes = PayloadSearchPolicy.GetNonSensitiveReceivedTypes(
                platform.Endpoints.Single(e => e.Id == endpointId));
        }
        if (!canReadPii && !string.IsNullOrWhiteSpace(body.EventFilter?.Payload)
            && (nonSensitiveTypes == null || (body.EventFilter.EventTypeId?.Any(
                id => !nonSensitiveTypes.Contains(id, StringComparer.Ordinal)) ?? false)))
        {
            await auditLogService.LogAuditAsync(MessageAuditType.SearchEvents, httpContextAccessor.HttpContext!,
                accessDenied: true, data: searchDataJson, endpointId: endpointId);
            return new ObjectResult(
                "Payload search requires PiiReader when receiving event contracts contain sensitive fields or cannot be classified. A site Owner can grant it on the Access Control page.")
            {
                StatusCode = StatusCodes.Status403Forbidden,
            };
        }

        try
        {
            var filter = Mapper.MapFilter(body.EventFilter);
            filter.EndPointId = endpointId;  // Use validated URL parameter instead of body value
            // Exclude historical/unregistered types rather than letting a catalog check
            // authorize an unrestricted query against every document in the container.
            if (nonSensitiveTypes != null && (filter.EventTypeId == null || filter.EventTypeId.Count == 0))
                filter.EventTypeId = nonSensitiveTypes.ToList();
            var reponse = await messageStore.GetEventsByFilter(filter, body.ContinuationToken, body.MaxSearchItemsCount);
            await auditLogService.LogAuditAsync(MessageAuditType.SearchEvents, httpContextAccessor.HttpContext!,
                data: searchDataJson, endpointId: endpointId);
            var events = reponse.Events
                .Select(Mapper.EventFromMessageStoreEvent)
                .ToList();
            await EventRowEnrichment.AttachAsync(messageStore, logger, endpointId, events);

            if (!canReadPii)
                await payloadRedaction.RedactAsync(events, messageStore);

            return new SearchResponse
            {
                Events = events,
                ContinuationToken = reponse.ContinuationToken
            };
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

    /// <summary>
    /// The SearchEvents audit Data: the serialized request with the payload search term
    /// replaced by <c>payloadHash</c>, its SHA-256 (absent for a blank term). Serializes a
    /// copy, so the request used for the search is left untouched.
    /// </summary>
    internal static string SearchAuditData(SearchRequest body)
    {
        var data = JObject.FromObject(body);
        if (data["eventFilter"] is JObject eventFilter)
        {
            eventFilter.Remove("payload");
            var payload = body.EventFilter?.Payload;
            if (!string.IsNullOrWhiteSpace(payload))
                eventFilter["payloadHash"] = OperatorPayloadEdit.Hash(payload);
        }

        return data.ToString(Formatting.None);
    }
}
