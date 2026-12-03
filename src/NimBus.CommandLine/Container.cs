using Azure.Messaging.ServiceBus;
using McMaster.Extensions.CommandLineUtils;
using Microsoft.Azure.Cosmos;
using Newtonsoft.Json.Linq;
using NimBus.Core.Messages;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using Spectre.Console;

namespace NimBus.CommandLine;

static class Container
{
    private const string DatabaseId = "MessageDatabase";
    private const string MessagesContainer = "messages";

    private static readonly MessageType[] PayloadCarryingRequestTypes =
    {
        MessageType.EventRequest,
        MessageType.ResubmissionRequest,
        MessageType.RetryRequest,
        MessageType.ContinuationRequest,
        MessageType.ProcessDeferredRequest,
    };

    public static async Task<int> DeleteDocuments(CosmosDbClient dbClient, CommandArgument nameArg, List<string> statuses)
    {
        var outcome = await RemoveMessagesFromCosmosDB(dbClient, nameArg.Value!, statuses);
        return outcome.ExitCode;
    }

    public static async Task<int> DeleteDocument(CosmosDbClient dbClient, CommandArgument nameArg, CommandArgument eventIdArg)
    {
        var outcome = await RemoveMessageFromCosmosDB(dbClient, nameArg.Value!, eventIdArg.Value!);
        return outcome.ExitCode;
    }

    public static async Task<int> ResubmitMessages(ServiceBusClient serviceBusClient, CosmosDbClient dbClient, CommandArgument nameArg)
    {
        await using var manager = new ManagerClient(serviceBusClient);
        var outcome = await UpdateMessagesAndResubmit(manager, dbClient, nameArg.Value!, ResolutionStatus.Failed);
        return outcome.ExitCode;
    }

    public static async Task<int> SkipMessages(ServiceBusClient serviceBusClient, CosmosDbClient dbClient, CommandArgument nameArg, List<string> statuses, DateTime? before)
    {
        await using var manager = new ManagerClient(serviceBusClient);
        var outcome = await SendSkipRequests(manager, dbClient, nameArg.Value!, statuses, before);
        return outcome.ExitCode;
    }

    public static async Task<int> DeleteMessages(CosmosClient cosmosClient, string to)
    {
        var container = cosmosClient.GetDatabase(DatabaseId).GetContainer(MessagesContainer);

        var conditions = new List<string> { "c.message.To = @to" };
        var query = new QueryDefinition("SELECT * FROM c WHERE " + string.Join(" AND ", conditions))
            .WithParameter("@to", to);

        var outcome = new BulkOutcome("deletions");

        await AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .StartAsync("Deleting messages...", async ctx =>
            {
                using var iterator = container.GetItemQueryIterator<JObject>(query);

                while (iterator.HasMoreResults)
                {
                    var batch = await iterator.ReadNextAsync();

                    foreach (var doc in batch)
                    {
                        var id = doc["id"]?.ToString();
                        var eventId = doc["eventId"]?.ToString();
                        if (id == null || eventId == null)
                            continue;

                        if (await outcome.RunAsync($"delete message {id}", () => container.DeleteItemAsync<JObject>(id, new PartitionKey(eventId))))
                        {
                            ctx.Status($"Deleting messages... ({outcome.Succeeded} deleted)");
                            AnsiConsole.MarkupLine($"[dim]Deleted message {id.EscapeMarkup()}[/]");
                        }
                    }
                }
            });

        AnsiConsole.MarkupLine($"[green]Deleted {outcome.Succeeded} message(s) with To={to.EscapeMarkup()}[/]");
        outcome.WriteSummary();
        return outcome.ExitCode;
    }

    public static async Task<int> CopyEndpointData(CosmosClient sourceClient, CosmosClient targetClient, CommandArgument endpointNameArg, DateTime? from, DateTime? to, List<string> statuses, int? batchSize = null)
    {
        var endpointName = endpointNameArg.Value!;
        CosmosContainerDefaults.EnsureNotReservedEndpointId(endpointName);

        var sourceDb = sourceClient.GetDatabase(DatabaseId);
        var targetDb = targetClient.GetDatabase(DatabaseId);

        var sourceEndpointContainer = sourceDb.GetContainer(endpointName);
        // Endpoint containers must be created with TTL enabled or the item-level ttl values
        // written by CosmosDbClient.UploadMessage are inert in the target — and
        // CreateContainerIfNotExistsAsync never reconciles a container it did not create.
        var targetEndpointContainer =
            (await targetDb.CreateContainerIfNotExistsAsync(CosmosContainerDefaults.EndpointContainer(endpointName))).Container;

        var outcome = new BulkOutcome("document copies");
        var copiedEventIds = new HashSet<string>();
        var eventCount = await CopyDocuments(
            sourceEndpointContainer,
            targetEndpointContainer,
            BuildEventQuery(from, to, statuses),
            "event",
            doc => doc["id"]?.ToString() ?? "unknown",
            outcome,
            batchSize,
            onCopied: doc =>
            {
                // Only an event that copied brings its messages along.
                var eventId = doc["event"]?["EventId"]?.ToString();
                if (eventId != null)
                    copiedEventIds.Add(eventId);
            });

        var sourceMessagesContainer = sourceDb.GetContainer(MessagesContainer);
        var targetMessagesContainer = (await targetDb.CreateContainerIfNotExistsAsync(MessagesContainer, "/eventId")).Container;

        var messageCount = await CopyDocuments(
            sourceMessagesContainer,
            targetMessagesContainer,
            BuildMessageQuery(endpointName, from, to),
            "message",
            doc => doc["id"]?.ToString() ?? "unknown",
            outcome,
            batchSize,
            eventIdFilter: copiedEventIds);

        AnsiConsole.MarkupLine($"[green]Copy complete: {eventCount} events + {messageCount} messages[/]");
        outcome.WriteSummary();
        return outcome.ExitCode;
    }

    // Deleting the event a session is blocked on (a failure, or a pending hand-off) would leave the
    // session blocked by an event no one can see, with nothing left to skip (#288).
    static bool KeepsBlockingEvent(UnresolvedEvent @event)
    {
        if (!BlockedEventRules.BlocksItsSession(@event))
            return false;

        AnsiConsole.MarkupLine($"[yellow]Keeping {@event.EventId.EscapeMarkup()}: it blocks its session. Skip it first (nb container skip), then delete it as Skipped.[/]");
        return true;
    }

    internal static async Task<BulkOutcome> RemoveMessagesFromCosmosDB(IMessageTrackingStore dbClient, string endpoint, List<string> statuses)
    {
        var outcome = new BulkOutcome("deletions");
        AnsiConsole.MarkupLine("[blue]Removing messages in CosmosDB...[/]");

        string? continuationToken = string.Empty;
        int maxSearchItemsCount = 20;
        SearchResponse searchResponse;

        do
        {
            AnsiConsole.MarkupLine("[blue]Retrieving messages[/]");
            searchResponse = await dbClient.GetEventsByFilter(new EventFilter() { EndPointId = endpoint, ResolutionStatus = statuses }, continuationToken, maxSearchItemsCount);
            continuationToken = searchResponse.ContinuationToken;
            AnsiConsole.MarkupLine($"[blue]Retrieved {searchResponse.Events.Count()} messages[/]");

            foreach (var @event in searchResponse.Events)
            {
                if (KeepsBlockingEvent(@event))
                {
                    outcome.Keep();
                    continue;
                }

                AnsiConsole.MarkupLine($"[dim]Removing message with EventId {@event.EventId.EscapeMarkup()} from DB[/]");
                if (await outcome.RunAsync($"remove event {@event.EventId}", () => dbClient.RemoveMessage(@event.EventId, @event.SessionId!, endpoint)))
                {
                    AnsiConsole.MarkupLine("[green]Removed message from DB[/]");
                }
            }
        }
        while (continuationToken != null);

        outcome.WriteSummary();
        return outcome;
    }

    internal static async Task<BulkOutcome> UpdateMessagesAndResubmit(IManagerClient manager, IMessageTrackingStore dbClient, string endpoint, ResolutionStatus resolutionStatus)
    {
        var outcome = new BulkOutcome("resubmissions");

        AnsiConsole.MarkupLine("[blue]Finding messages to resubmit...[/]");

        // Collect every matching row before mutating any: archiving shifts offset-paged stores.
        var events = new List<UnresolvedEvent>();
        string? continuationToken = string.Empty;
        int maxSearchItemsCount = 20;

        do
        {
            AnsiConsole.MarkupLine("[blue]Retrieving messages[/]");
            var searchResponse = await dbClient.GetEventsByFilter(
                new EventFilter { EndPointId = endpoint, ResolutionStatus = new List<string> { resolutionStatus.ToString() } },
                continuationToken, maxSearchItemsCount);
            continuationToken = searchResponse.ContinuationToken;
            var page = searchResponse.Events.ToList();
            AnsiConsole.MarkupLine($"[blue]Retrieved {page.Count} messages[/]");
            events.AddRange(page);
        }
        while (!string.IsNullOrEmpty(continuationToken));

        var cutoff = DateTime.UtcNow.AddMinutes(-10);

        foreach (var @event in events)
        {
            if (@event.UpdatedAt >= cutoff)
            {
                outcome.Keep();
                AnsiConsole.MarkupLine($"[yellow]Message {@event.EventId.EscapeMarkup()} is not old enough[/]");
                continue;
            }

            var sent = await outcome.RunAsync($"resubmit event {@event.EventId}", async () =>
            {
                var failedMessage = await dbClient.GetFailedMessage(@event.EventId, endpoint)
                    ?? throw new InvalidOperationException("failed message not found");

                var history = (await dbClient.GetEventHistory(@event.EventId)).ToList();
                var latestRequest = history
                    .Where(m => PayloadCarryingRequestTypes.Contains(m.MessageType)
                        && !string.IsNullOrEmpty(m.MessageContent?.EventContent?.EventJson))
                    .OrderByDescending(m => m.EnqueuedTimeUtc)
                    .FirstOrDefault();
                var parkedPayload = history
                    .Where(m => m.MessageType == MessageType.PendingHandoffResponse
                        && !string.IsNullOrEmpty(m.MessageContent?.EventContent?.EventJson))
                    .OrderByDescending(m => m.EnqueuedTimeUtc)
                    .FirstOrDefault();
                var payloadSource = latestRequest ?? parkedPayload ?? failedMessage;
                var eventJson = payloadSource.MessageContent?.EventContent?.EventJson;
                if (string.IsNullOrEmpty(eventJson))
                    throw new InvalidOperationException("no event content");

                var eventTypeId = failedMessage.EventTypeId;
                if (string.IsNullOrEmpty(eventTypeId))
                {
                    var typeSource = latestRequest ?? parkedPayload ?? failedMessage;
                    eventTypeId = !string.IsNullOrWhiteSpace(typeSource.EventTypeId)
                        ? typeSource.EventTypeId
                        : typeSource.MessageContent?.EventContent?.EventTypeId
                          ?? @event.EventTypeId
                          ?? string.Empty;
                }

                await manager.Resubmit(failedMessage, endpoint, eventTypeId, eventJson);
                await dbClient.ArchiveFailedEvent(@event.EventId, @event.SessionId!, endpoint);
            });

            if (sent)
                AnsiConsole.MarkupLine($"[green]Resubmitted event {@event.EventId.EscapeMarkup()}[/]");
        }

        outcome.WriteSummary();
        return outcome;
    }

    // Sends the endpoint a SkipRequest per matching event, as the WebApp's Skip does: only the
    // endpoint can clear a session's block, so writing Skipped to the store would leave the
    // session blocked (#287). The Resolver records Skipped from the endpoint's SkipResponse.
    internal static async Task<BulkOutcome> SendSkipRequests(IManagerClient manager, IMessageTrackingStore dbClient, string endpoint, List<string> resolutionStatus, DateTime? before)
    {
        if (before.HasValue)
            AnsiConsole.MarkupLine($"[blue]Finding messages updated before {before.Value:u} to skip...[/]");
        else
            AnsiConsole.MarkupLine("[blue]Finding messages to skip...[/]");

        // Read every match before sending any skip: the Resolver moves skipped rows out of the
        // filter while it is still being paged.
        var events = new List<UnresolvedEvent>();
        string? continuationToken = string.Empty;
        int maxSearchItemsCount = 20;

        do
        {
            var searchResponse = await dbClient.GetEventsByFilter(new EventFilter() { EndPointId = endpoint, ResolutionStatus = resolutionStatus }, continuationToken, maxSearchItemsCount);
            continuationToken = searchResponse.ContinuationToken;

            foreach (var @event in searchResponse.Events)
            {
                if (before.HasValue && @event.UpdatedAt >= before.Value)
                {
                    AnsiConsole.MarkupLine($"[yellow]Leaving message {@event.EventId.EscapeMarkup()} - updated at {@event.UpdatedAt:u}, not before cutoff[/]");
                    continue;
                }

                events.Add(@event);
            }
        }
        while (continuationToken != null);

        AnsiConsole.MarkupLine($"[blue]Sending skips for {events.Count} messages[/]");

        var outcome = new BulkOutcome("skips");
        foreach (var @event in events)
        {
            var sent = await outcome.RunAsync($"skip message {@event.EventId}", async () =>
            {
                // Parent the skip to the row's latest message, as the WebApp does.
                var message = (string.IsNullOrEmpty(@event.LastMessageId) ? null : await dbClient.GetMessage(@event.EventId, @event.LastMessageId))
                    ?? new MessageEntity
                    {
                        EventId = @event.EventId,
                        MessageId = @event.LastMessageId!,
                        SessionId = @event.SessionId!,
                        OriginatingMessageId = @event.OriginatingMessageId!,
                        EventTypeId = @event.EventTypeId!,
                    };
                var eventTypeId = string.IsNullOrEmpty(message.EventTypeId) ? @event.EventTypeId! : message.EventTypeId;

                await manager.Skip(message, endpoint, eventTypeId);
            });

            if (sent)
                AnsiConsole.MarkupLine($"[green]Sent skip for message {@event.EventId.EscapeMarkup()}[/]");
        }

        AnsiConsole.MarkupLine($"[blue]Sent {outcome.Succeeded} of {events.Count} skips. Each shows as Skipped once the endpoint has handled it.[/]");
        outcome.WriteSummary();
        return outcome;
    }

    internal static async Task<BulkOutcome> RemoveMessageFromCosmosDB(IMessageTrackingStore dbClient, string endpoint, string eventId)
    {
        var outcome = new BulkOutcome("deletions");
        AnsiConsole.MarkupLine("[blue]Removing messages in CosmosDB...[/]");

        string? continuationToken = string.Empty;
        int maxSearchItemsCount = 20;
        SearchResponse searchResponse;

        do
        {
            AnsiConsole.MarkupLine("[blue]Retrieving messages[/]");
            searchResponse = await dbClient.GetEventsByFilter(new EventFilter() { EndPointId = endpoint, EventId = eventId }, continuationToken, maxSearchItemsCount);
            continuationToken = searchResponse.ContinuationToken;
            AnsiConsole.MarkupLine($"[blue]Retrieved {searchResponse.Events.Count()} messages[/]");

            foreach (var @event in searchResponse.Events)
            {
                if (KeepsBlockingEvent(@event))
                {
                    outcome.Keep();
                    continue;
                }

                AnsiConsole.MarkupLine($"[dim]Removing message with EventId {@event.EventId.EscapeMarkup()} from DB[/]");
                if (await outcome.RunAsync($"remove event {@event.EventId}", () => dbClient.RemoveMessage(@event.EventId, @event.SessionId!, endpoint)))
                {
                    AnsiConsole.MarkupLine("[green]Removed message from DB[/]");
                }
            }
        }
        while (continuationToken != null);

        outcome.WriteSummary();
        return outcome;
    }

    static QueryDefinition BuildEventQuery(DateTime? from, DateTime? to, List<string> statuses)
    {
        var conditions = new List<string> { "(NOT IS_DEFINED(c.deleted) OR c.deleted != true)" };

        if (from.HasValue)
            conditions.Add("c.event.EnqueuedTimeUtc >= @from");
        if (to.HasValue)
            conditions.Add("c.event.EnqueuedTimeUtc <= @to");
        if (statuses.Count > 0)
            conditions.Add("ARRAY_CONTAINS(@statuses, c.status)");

        var query = new QueryDefinition("SELECT * FROM c WHERE " + string.Join(" AND ", conditions));

        if (from.HasValue)
            query = query.WithParameter("@from", from.Value.ToString("O"));
        if (to.HasValue)
            query = query.WithParameter("@to", to.Value.ToString("O"));
        if (statuses.Count > 0)
            query = query.WithParameter("@statuses", statuses);

        return query;
    }

    static QueryDefinition BuildMessageQuery(string endpointId, DateTime? from, DateTime? to)
    {
        var conditions = new List<string> { "c.endpointId = @endpointId" };

        if (from.HasValue)
            conditions.Add("c.message.EnqueuedTimeUtc >= @from");
        if (to.HasValue)
            conditions.Add("c.message.EnqueuedTimeUtc <= @to");

        var query = new QueryDefinition("SELECT * FROM c WHERE " + string.Join(" AND ", conditions))
            .WithParameter("@endpointId", endpointId);

        if (from.HasValue)
            query = query.WithParameter("@from", from.Value.ToString("O"));
        if (to.HasValue)
            query = query.WithParameter("@to", to.Value.ToString("O"));

        return query;
    }

    static async Task<int> CopyDocuments(
        Microsoft.Azure.Cosmos.Container source,
        Microsoft.Azure.Cosmos.Container target,
        QueryDefinition query,
        string label,
        Func<JObject, string> getDocId,
        BulkOutcome outcome,
        int? batchSize = null,
        HashSet<string>? eventIdFilter = null,
        Action<JObject>? onCopied = null)
    {
        int count = 0;

        await AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .StartAsync($"Copying {label}s...", async ctx =>
            {
                using var iterator = source.GetItemQueryIterator<JObject>(query);

                while (iterator.HasMoreResults)
                {
                    var batch = await iterator.ReadNextAsync();

                    foreach (var doc in batch)
                    {
                        if (eventIdFilter != null)
                        {
                            var evtId = doc["eventId"]?.ToString();
                            if (evtId == null || !eventIdFilter.Contains(evtId))
                                continue;
                        }

                        doc.Remove("ttl");

                        var id = getDocId(doc);
                        if (!await outcome.RunAsync($"copy {label} {id}", () => target.UpsertItemAsync(doc)))
                            continue;

                        count++;
                        onCopied?.Invoke(doc);

                        ctx.Status($"Copying {label}s... ({count} copied)");
                        AnsiConsole.MarkupLine($"[dim]Copied {label} {id.EscapeMarkup()}[/]");

                        if (batchSize.HasValue && count >= batchSize.Value)
                            break;
                    }

                    if (batchSize.HasValue && count >= batchSize.Value)
                        break;
                }
            });

        AnsiConsole.MarkupLine($"[blue]Copied {count} {label}(s)[/]");
        return count;
    }
}
