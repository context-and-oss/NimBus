using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using McMaster.Extensions.CommandLineUtils;
using NimBus.CommandLine.Models;
using NimBus.Core;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.ServiceBus.Provisioning;
using Spectre.Console;

namespace NimBus.CommandLine;

static class Endpoint
{
    public static async Task<int> DeleteSession(ServiceBusClient serviceBusClient, CosmosDbClient dbClient, CommandArgument nameArg, CommandArgument sessionIdArg)
    {
        string sessionId = sessionIdArg.Value!;
        string endpoint = nameArg.Value!;

        Console.WriteLine($"Waiting to accept session {sessionId}");

        await using var receiver = await serviceBusClient.AcceptSessionAsync(endpoint, endpoint, sessionId);

        Console.WriteLine($"Get service bus session retriever");

        var outcome = new BulkOutcome("session items");
        await RemoveActiveMessagesFromServiceBus(receiver, outcome);
        await RemoveDeferredMessagesFromServiceBus(receiver, outcome);

        await RemoveMessagesFromStore(dbClient, sessionId, endpoint, outcome);

        Console.WriteLine($"Clear session state for session {sessionId}");
        await outcome.RunAsync($"clear session state of {sessionId}", () => receiver.SetSessionStateAsync(null));

        outcome.WriteSummary();
        return outcome.ExitCode;
    }

    public static async Task<int> RemoveDeprecated(ServiceBusAdministrationClient sbAdmin, CommandArgument nameArg, bool assumeYes)
    {
        string endpointName = nameArg.Value!.ToLowerInvariant();

        var topic = (await sbAdmin.GetTopicAsync(endpointName)).Value;

        var expectedTopic = GetExpectedTopic(endpointName);
        var expectedTree = TopicToTree(expectedTopic);
        AnsiConsole.Write("Expected topics/subscriptions/rules \n");
        AnsiConsole.Write(expectedTree);
        AnsiConsole.WriteLine();

        var actualTopic = await GetActualTopic(sbAdmin, endpointName);

        var isDeprecatedTopic = GetIsDeprecatedTopic(expectedTopic, actualTopic);
        var isDeprecatedTree = TopicToTree(isDeprecatedTopic);
        AnsiConsole.Write("Actual topics/subscriptions/rules (red will be deleted) \n");
        AnsiConsole.Write(isDeprecatedTree);
        AnsiConsole.WriteLine();

        if (!Confirmation.Confirm(RemoveDeprecatedCommandName, "Do you want to remove the marked topics and rules?", assumeYes))
        {
            AnsiConsole.MarkupLine("[yellow]Cancelled.[/]");
            return ExitCodes.Success;
        }

        var outcome = await DeleteDeprecated(sbAdmin, endpointName, isDeprecatedTopic);
        return outcome.ExitCode;
    }

    internal const string RemoveDeprecatedCommandName = "nb endpoint topics removeDeprecated";

    internal const string PurgeCommandName = "nb endpoint purge";

    public static async Task<int> PurgeSubscription(ServiceBusClient client, string topicName, string subscriptionName, List<string> stateFilters, DateTime? before, bool assumeYes)
    {
        bool purgeActive = stateFilters.Count == 0 || stateFilters.Contains("active");
        bool purgeDeferred = stateFilters.Count == 0 || stateFilters.Contains("deferred");

        var filterParts = new List<string>();
        if (stateFilters.Count > 0) filterParts.Add($"state: {string.Join(", ", stateFilters)}");
        if (before.HasValue) filterParts.Add($"enqueued before {before.Value:u}");
        var filterDesc = filterParts.Count > 0 ? string.Join("; ", filterParts) : "[red]no filter (ALL messages)[/]";

        AnsiConsole.MarkupLine($"[blue]Topic:[/] {topicName.EscapeMarkup()}");
        AnsiConsole.MarkupLine($"[blue]Subscription:[/] {subscriptionName.EscapeMarkup()}");
        AnsiConsole.MarkupLine($"[blue]Filter:[/] {filterDesc}");

        AnsiConsole.MarkupLine("[blue]Scanning messages...[/]");

        await using var peekReceiver = client.CreateReceiver(topicName, subscriptionName);
        var sessionMessages = new Dictionary<string, List<(long SequenceNumber, ServiceBusMessageState State)>>();
        long fromSequenceNumber = 0;
        int totalScanned = 0;

        while (true)
        {
            var peeked = await peekReceiver.PeekMessagesAsync(100, fromSequenceNumber);
            if (peeked.Count == 0) break;

            foreach (var msg in peeked)
            {
                totalScanned++;
                bool stateMatch = (purgeActive && msg.State == ServiceBusMessageState.Active)
                               || (purgeDeferred && msg.State == ServiceBusMessageState.Deferred);

                if (stateMatch && (!before.HasValue || msg.EnqueuedTime.UtcDateTime < before.Value))
                {
                    var sid = msg.SessionId ?? "";
                    if (!sessionMessages.ContainsKey(sid))
                        sessionMessages[sid] = new();
                    sessionMessages[sid].Add((msg.SequenceNumber, msg.State));
                }
            }

            fromSequenceNumber = peeked[peeked.Count - 1].SequenceNumber + 1;
        }

        int totalMatching = sessionMessages.Values.Sum(v => v.Count);
        AnsiConsole.MarkupLine($"[blue]Scanned {totalScanned} messages, {totalMatching} match the filter across {sessionMessages.Count} sessions[/]");

        if (totalMatching == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No messages match the filter[/]");
            return ExitCodes.Success;
        }

        if (!Confirmation.Confirm(PurgeCommandName, $"Purge {totalMatching} messages?", assumeYes))
        {
            AnsiConsole.MarkupLine("[yellow]Cancelled.[/]");
            return ExitCodes.Success;
        }

        var outcome = new BulkOutcome("message removals");

        foreach (var (sid, messages) in sessionMessages)
        {
            ServiceBusSessionReceiver sessionReceiver;
            try
            {
                sessionReceiver = await client.AcceptSessionAsync(topicName, subscriptionName, sid);
            }
#pragma warning disable CA1031 // A session that can't be accepted fails its messages; the other sessions still run.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                outcome.Fail($"accept session '{sid}' ({messages.Count} messages)", ex.Message, messages.Count);
                continue;
            }

            try
            {
                AnsiConsole.MarkupLine($"\n[blue]Session '{sid.EscapeMarkup()}'[/]");
                int sessionCompleted = 0;

                var deferredSeqNums = messages
                    .Where(m => m.State == ServiceBusMessageState.Deferred)
                    .Select(m => m.SequenceNumber)
                    .ToList();

                foreach (var seqNum in deferredSeqNums)
                {
                    await outcome.RunAsync($"complete deferred message (seq: {seqNum}) in session '{sid}'", async () =>
                    {
                        ServiceBusReceivedMessage? msg;
                        try
                        {
                            msg = await sessionReceiver.ReceiveDeferredMessageAsync(seqNum);
                        }
                        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessageNotFound)
                        {
                            // Already completed or expired: it is gone, which is what the purge wants.
                            return true;
                        }

                        if (msg != null)
                        {
                            await sessionReceiver.CompleteMessageAsync(msg);
                            sessionCompleted++;
                            AnsiConsole.MarkupLine($"  [dim]Completed deferred message (seq: {seqNum})[/]");
                        }

                        return true;
                    });
                }

                if (messages.Any(m => m.State == ServiceBusMessageState.Active))
                {
                    while (true)
                    {
                        IReadOnlyList<ServiceBusReceivedMessage> received;
                        try
                        {
                            received = await sessionReceiver.ReceiveMessagesAsync(100, TimeSpan.FromSeconds(5));
                        }
#pragma warning disable CA1031 // A receive failure ends this session's purge; the other sessions still run.
                        catch (Exception ex)
#pragma warning restore CA1031
                        {
                            outcome.Fail($"receive active messages in session '{sid}'", ex.Message);
                            break;
                        }

                        if (received.Count == 0) break;

                        bool anyMatched = false;
                        foreach (var msg in received)
                        {
                            if (!before.HasValue || msg.EnqueuedTime.UtcDateTime < before.Value)
                            {
                                anyMatched = true;
                                if (await outcome.RunAsync($"complete active message (id: {msg.MessageId}) in session '{sid}'", () => sessionReceiver.CompleteMessageAsync(msg)))
                                {
                                    sessionCompleted++;
                                    AnsiConsole.MarkupLine($"  [dim]Completed active message (id: {msg.MessageId.EscapeMarkup()})[/]");
                                }
                            }
                            else
                            {
                                try
                                {
                                    await sessionReceiver.AbandonMessageAsync(msg);
                                }
#pragma warning disable CA1031 // The message is outside the filter; its lock simply expires.
                                catch (Exception ex)
#pragma warning restore CA1031
                                {
                                    AnsiConsole.MarkupLine($"  [yellow]Could not release message {msg.MessageId.EscapeMarkup()} outside the filter: {ex.Message.EscapeMarkup()}[/]");
                                }
                            }
                        }

                        // A batch of only newer messages means the rest of the session is newer too.
                        if (!anyMatched) break;
                    }
                }

                if (sessionCompleted > 0)
                    AnsiConsole.MarkupLine($"  [green]Completed {sessionCompleted} messages[/]");
                else
                    AnsiConsole.MarkupLine($"  [dim]No messages completed[/]");
            }
            finally
            {
                await sessionReceiver.DisposeAsync();
            }
        }

        AnsiConsole.MarkupLine($"\n[green]Purge complete. Total messages removed: {outcome.Succeeded}[/]");
        outcome.WriteSummary();
        return outcome.ExitCode;
    }

    internal static TopicDto GetIsDeprecatedTopic(TopicDto expectedTopic, TopicDto actualTopic)
    {
        var expectedRules = expectedTopic.Subscriptions.SelectMany(x => x.Rules);

        foreach (var subscription in actualTopic.Subscriptions)
        {
            subscription.IsDeprecated = !expectedTopic.Subscriptions.Contains(subscription, comparer: new SubscriptionDto.SubscriptionDtoComparer());

            foreach (var rule in subscription.Rules)
            {
                rule.IsDeprecated = !expectedRules.Contains(rule, comparer: new RuleDto.RuleDtoComparer());
            }
        }
        return actualTopic;
    }

    internal static async Task<BulkOutcome> DeleteDeprecated(ServiceBusAdministrationClient sbAdmin, string topicName, TopicDto topic)
    {
        var deprecatedRules = topic.Subscriptions.SelectMany(x => x.Rules).Where(x => x.IsDeprecated).ToList();
        var deprecatedSubscriptions = topic.Subscriptions.Where(x => x.IsDeprecated).ToList();
        var outcome = new BulkOutcome("deletions");

        AnsiConsole.MarkupLine($"[blue]Deleting {deprecatedRules.Count} rule(s) and {deprecatedSubscriptions.Count} subscription(s)[/]");

        foreach (var rule in deprecatedRules)
        {
            if (await outcome.RunAsync($"delete rule {rule.SubscriptionName}/{rule.Name}", () => sbAdmin.DeleteRuleAsync(topicName, rule.SubscriptionName, rule.Name)))
                AnsiConsole.MarkupLine($"[dim]Deleted rule {rule.SubscriptionName.EscapeMarkup()}/{rule.Name.EscapeMarkup()}[/]");
        }

        foreach (var sub in deprecatedSubscriptions)
        {
            if (await outcome.RunAsync($"delete subscription {sub.Name}", () => sbAdmin.DeleteSubscriptionAsync(topicName, sub.Name)))
                AnsiConsole.MarkupLine($"[dim]Deleted subscription {sub.Name.EscapeMarkup()}[/]");
        }

        outcome.WriteSummary();
        return outcome;
    }

    static Tree TopicToTree(TopicDto topic)
    {
        var root = new Tree(topic.Name);

        var subscriptionNodes = topic.Subscriptions.Select(x =>
        {
            var subscriptionText = x.IsDeprecated ? $"[red]{x.Name}[/]" : x.Name;
            var subscriptionNode = new TreeNode(new Markup(subscriptionText));

            var ruleNodes = x.Rules.Select(y =>
            {
                var ruleText = y.IsDeprecated ? $"[red]{y.Name}[/]" : y.Name;
                return new TreeNode(new Markup(ruleText));
            });

            subscriptionNode.AddNodes(ruleNodes);
            return subscriptionNode;
        });
        root.AddNodes(subscriptionNodes);

        return root;
    }

    static TopicDto GetExpectedTopic(string endpointName) =>
        GetExpectedTopic(endpointName, new PlatformConfiguration());

    internal static TopicDto GetExpectedTopic(string endpointName, IPlatform platform)
    {
        // The expected shape comes from TopologyDescriptor — the same declaration the
        // provisioner lays down and the WebApp rebuilds from. Deriving it a second time
        // here is how the "{endpoint}-reply" subscription came to be reported deprecated:
        // the provisioner creates it for request/reply, this list never mentioned it, and
        // `topology remove-deprecated` deleted it.
        //
        // GetActualTopic lowercases everything it reads back from the broker, so the
        // descriptor's names are lowercased to match.
        var endpoint = platform.Endpoints.First(x => string.Equals(x.Name, endpointName, StringComparison.OrdinalIgnoreCase));
        var topicName = endpointName.ToLowerInvariant();

        return new TopicDto
        {
            Name = topicName,
            Subscriptions = TopologyDescriptor.ForEndpointTopic(endpoint, platform)
                .Select(subscription =>
                {
                    var subscriptionName = subscription.Name.ToLowerInvariant();
                    return new SubscriptionDto
                    {
                        Name = subscriptionName,
                        TopicName = topicName,
                        Rules = subscription.Rules
                            .Select(rule => new RuleDto
                            {
                                Name = rule.Name.ToLowerInvariant(),
                                SubscriptionName = subscriptionName,
                            })
                            .ToList(),
                    };
                })
                .ToList(),
        };
    }

    static async Task<TopicDto> GetActualTopic(ServiceBusAdministrationClient sbAdmin, string endpointName)
    {
        var subscriptionsAsync = sbAdmin.GetSubscriptionsAsync(endpointName);
        var topic = new TopicDto { Name = endpointName, Subscriptions = new List<SubscriptionDto>() };

        await foreach (var page in subscriptionsAsync.AsPages())
        {
            var subscriptions = page.Values
                .Select(x => new SubscriptionDto
                {
                    Name = x.SubscriptionName.ToLowerInvariant(),
                    TopicName = x.TopicName.ToLowerInvariant(),
                    Rules = new List<RuleDto>()
                })
                .ToList();
            topic.Subscriptions.AddRange(subscriptions);
        }

        foreach (var subscription in topic.Subscriptions)
        {
            var rulesAsync = sbAdmin.GetRulesAsync(endpointName, subscription.Name);

            await foreach (var page in rulesAsync.AsPages())
            {
                var rules = page.Values
                    .Select(x => new RuleDto { Name = x.Name.ToLowerInvariant(), SubscriptionName = subscription.Name.ToLowerInvariant() })
                    .ToArray();
                subscription.Rules.AddRange(rules);
            }
        }
        return topic;
    }

    static async Task RemoveDeferredMessagesFromServiceBus(ServiceBusSessionReceiver receiver, BulkOutcome outcome)
    {
        Console.WriteLine($"Removing deferred messages...");

        int numberOfMessages;
        do
        {
            var peekMessages = await receiver.PeekMessagesAsync(100);
            numberOfMessages = peekMessages.Count;
            foreach (var message in peekMessages)
            {
                if (message.State == ServiceBusMessageState.Deferred)
                {
                    await outcome.RunAsync($"remove deferred message {message.MessageId} (seq: {message.SequenceNumber})", async () =>
                    {
                        Console.WriteLine($"Receiving deferred message {message.MessageId} with sequence number {message.SequenceNumber}");
                        var deferredMessage = await receiver.ReceiveDeferredMessageAsync(message.SequenceNumber);
                        if (deferredMessage != null)
                        {
                            var sbMessage = new NimBus.ServiceBus.ServiceBusMessage(deferredMessage);
                            string? eventId = sbMessage.GetUserProperty(UserPropertyName.EventId);

                            Console.WriteLine($"Received deferred message {deferredMessage.MessageId} EventId: {eventId}");
                            await receiver.CompleteMessageAsync(deferredMessage);
                            Console.WriteLine($"Completed message {deferredMessage.MessageId}");
                        }
                    });
                }
            }
        } while (numberOfMessages > 0);
    }

    static async Task RemoveActiveMessagesFromServiceBus(ServiceBusSessionReceiver receiver, BulkOutcome outcome)
    {
        Console.WriteLine($"Removing active messages...");

        int numberOfMessages;
        do
        {
            // A message whose completion fails stays locked to this session receiver, so it is
            // not received again and the loop still ends.
            var messages = await receiver.ReceiveMessagesAsync(100);
            numberOfMessages = messages.Count;

            foreach (var message in messages)
            {
                await outcome.RunAsync($"remove active message {message.MessageId}", async () =>
                {
                    var sbMessage = new NimBus.ServiceBus.ServiceBusMessage(message);
                    string? eventId = sbMessage.GetUserProperty(UserPropertyName.EventId);

                    Console.WriteLine($"MessageId: {message.MessageId} EventId: {eventId}");
                    await receiver.CompleteMessageAsync(message);
                    Console.WriteLine($"Completed message {message.MessageId}");
                });
            }
        } while (numberOfMessages > 0);
    }

    internal static async Task RemoveMessagesFromStore(IMessageTrackingStore dbClient, string sessionId, string endpoint, BulkOutcome outcome)
    {
        Console.WriteLine($"Removing messages in CosmosDB...");

        string? continuationToken = string.Empty;
        int maxSearchItemsCount = 20;
        SearchResponse searchResponse;

        do
        {
            searchResponse = await dbClient.GetEventsByFilter(new EventFilter() { EndPointId = endpoint, SessionId = sessionId }, continuationToken, maxSearchItemsCount);
            continuationToken = searchResponse.ContinuationToken;

            foreach (var @event in searchResponse.Events)
            {
                Console.WriteLine($"Removing message with EventId {@event.EventId} from DB");
                if (await outcome.RunAsync($"remove event {@event.EventId}", () => dbClient.RemoveMessage(@event.EventId, sessionId, endpoint)))
                {
                    Console.WriteLine($"Removed message from DB");
                }
            }
        }
        while (continuationToken != null);
    }
}
