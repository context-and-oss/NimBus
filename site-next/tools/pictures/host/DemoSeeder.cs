using CrmErpDemo.Contracts.Commands;
using CrmErpDemo.Contracts.Demo;
using CrmErpDemo.Contracts.Endpoints;
using CrmErpDemo.Contracts.Events;
using Newtonsoft.Json;
using NimBus.Core.Messages;
using NimBus.Core.Messages.Exceptions;
using NimBus.MessageStore.States;
using NimBus.Resolver.Services;
using NimBus.Testing;
using NimBus.Testing.Conformance;

namespace NimBus.PictureHost;

internal sealed record SeededDemoInfo(
    string PrimaryEventId, string PrimaryFailedMessageId, string PrimarySessionId, IReadOnlyList<Message> DeferredRequests);

internal static class DemoSeeder
{
    private static readonly JsonSerializerSettings UtcJson = new() { DateFormatString = "yyyy-MM-ddTHH:mm:ssZ", DateTimeZoneHandling = DateTimeZoneHandling.Utc };
    private static readonly (string Name, string Country)[] Companies =
    [
        ("Contoso Nordics", "DK"), ("Adventure Works GmbH", "DE"), ("Fabrikam Retail", "SE"), ("Wide World Importers", "NO"),
        ("Tailspin Toys AG", "CH"), ("Litware Industrial", "FI"), ("Proseware Solutions", "AT"), ("Alpine Ski House", "CH"),
    ];
    private static readonly string[] Skus = ["CHAIR-01", "DESK-04", "LAMP-12", "CABINET-07"];

    // Smooth 24-hour business-day rhythm (relative hour 0..23); ends at a normal evening rate with no last-hour spike.
    private static readonly int[] DayProfile = [16, 13, 11, 9, 8, 9, 12, 18, 26, 34, 40, 44, 42, 43, 45, 41, 36, 32, 29, 27, 26, 28, 29, 28];

    public static async Task<SeededDemoInfo> SeedAsync(InMemoryMessageStore store, SettableTimeProvider clock)
    {
        var rng = new Random(5151);
        var resolver = new ResolverService(store, metadataStore: store, serviceHealthStore: store);
        var now = clock.GetUtcNow().UtcDateTime;

        // Seed 3 full days (72 hours) so Monitor's Last 3 Days chart shows three natural daily waves.
        for (var h = 0; h < 72; h++)
        {
            var hourStart = now.AddHours(-(72 - h));
            var baseCycles = DayProfile[h % 24];
            if (h < 48)
            {
                // Older two days are slightly thinner so seeding stays fast while showing full 3-day rhythm.
                var cycles = Math.Max(4, (int)Math.Round(baseCycles * (h < 24 ? 0.55 : 0.65)));
                var offsets = Enumerable.Range(0, cycles).Select(_ => rng.Next(5, 3585)).OrderBy(x => x).ToArray();
                foreach (var sec in offsets)
                    await SeedOrganicEventGroupAsync(resolver, store, rng, hourStart.AddSeconds(sec));
            }
            else if (h < 71)
            {
                var jitter = rng.Next(-2, 3);
                var cycles = Math.Max(6, baseCycles + jitter);
                var offsets = Enumerable.Range(0, cycles).Select(_ => rng.Next(5, 3585)).OrderBy(x => x).ToArray();
                foreach (var sec in offsets)
                    await SeedOrganicEventGroupAsync(resolver, store, rng, hourStart.AddSeconds(sec));
            }
            else
            {
                // Current hour (last 60 min): irregular seeded gaps so the per-minute chart looks organic, never a zigzag.
                for (var m = 0; m < 60; m++)
                {
                    var roll = rng.NextDouble();
                    var count = m >= 57 ? (roll < 0.65 ? 1 : 2)
                        : roll < 0.62 ? 0
                        : roll < 0.92 ? 1 : 2;
                    for (var k = 0; k < count; k++)
                    {
                        var sec = m == 59 ? rng.Next(2, 35) : rng.Next(2, 56);
                        var t = now.AddMinutes(-(60 - m)).AddSeconds(sec);
                        if (t < now.AddSeconds(-8))
                            await SeedOrganicEventGroupAsync(resolver, store, rng, t);
                    }
                }
            }
        }

        // Failure 1 (~5h15m ago): JP account with no regional hub on UnroutedHubEndpoint (DeadLettered).
        var jpAt = now.AddHours(-5).AddMinutes(-15);
        var jpAccountId = NextGuid(rng);
        var jpPayload = new CrmAccountCreated { AccountId = jpAccountId, LegalName = "Fabrikam Japan K.K.", TaxId = "JP98765432", CountryCode = "JP", CreatedAt = new DateTimeOffset(jpAt, TimeSpan.Zero) };
        await DeliverSuccessAsync(resolver, store, rng, "CrmEndpoint", "ErpEndpoint", nameof(CrmAccountCreated), jpAccountId.ToString(), jpPayload, jpAt, 45, 118, "JP");
        var jpReq = BuildEventRequest(rng, "CrmEndpoint", "UnroutedHubEndpoint", jpAccountId.ToString(), nameof(CrmAccountCreated), jpPayload, "JP");
        var jpCtx = new TimedMessageContext(jpReq, jpAt, "UnroutedHubEndpoint", 36, 14);
        await resolver.Handle(jpCtx);
        await StampUpdatedAtAsync(store, "UnroutedHubEndpoint", jpReq.EventId, jpAt);
        var jpEx = new RoutingKeyRejectedException("No endpoint consumes CrmAccountCreated with routing key 'JP'.");
        await SendViaResponseServiceAsync(resolver, "UnroutedHubEndpoint", NextGuid(rng).ToString(), jpAt.AddMilliseconds(50), rs => rs.SendDeadLetterResponse(jpCtx, "RoutingKeyRejected", jpEx));
        await StampUpdatedAtAsync(store, "UnroutedHubEndpoint", jpReq.EventId, jpAt.AddMilliseconds(50));

        // Failures 2 & 3 (~3h10m & ~1h25m ago): genuine OrderProcess workflow failures.
        var orderFailTimes = new[] { now.AddHours(-3).AddMinutes(-10), now.AddHours(-1).AddMinutes(-25) };
        for (var i = 0; i < orderFailTimes.Length; i++)
        {
            var t = orderFailTimes[i];
            var orderId = NextGuid(rng);
            var reserved = new ErpStockReserved { OrderId = orderId, Sku = Skus[i], Quantity = i == 0 ? 4 : 2, ReservedAt = new DateTimeOffset(t, TimeSpan.Zero) };
            var req = BuildEventRequest(rng, "ErpEndpoint", "OrderProcessEndpoint", orderId.ToString(), nameof(ErpStockReserved), reserved);
            var ctx = new TimedMessageContext(req, t, "OrderProcessEndpoint", 52 + i * 11, 84 + i * 19);
            await resolver.Handle(ctx);
            await StampUpdatedAtAsync(store, "OrderProcessEndpoint", req.EventId, t);
            var failedAt = t.AddMilliseconds(ctx.QueueTimeMs!.Value + ctx.ProcessingTimeMs!.Value);
            var ex = new InvalidOperationException($"Order {orderId:D} has no workflow; {nameof(ErpStockReserved)} arrived for an order this process manager never saw placed.");
            await SendViaResponseServiceAsync(resolver, "OrderProcessEndpoint", NextGuid(rng).ToString(), failedAt, rs => rs.SendErrorResponse(ctx, ex));
            await StampUpdatedAtAsync(store, "OrderProcessEndpoint", req.EventId, failedAt);
        }

        // Failure 4 (~24m ago): Northwind Traders ERP timeout + 2 waiting deferred updates.
        var primaryAt = now.AddMinutes(-24);
        var primaryAccountId = Guid.Parse("6f1c0a5e-4b2d-4e8a-9c3f-1a2b3c4d5e01");
        var primarySessionId = primaryAccountId.ToString();
        var northwind = new CrmAccountCreated { AccountId = primaryAccountId, LegalName = "Northwind Traders", TaxId = "DK12345678", CountryCode = "DK", CreatedAt = new DateTimeOffset(primaryAt, TimeSpan.Zero) };
        await DeliverSuccessAsync(resolver, store, rng, "CrmEndpoint", "NordicHubEndpoint", nameof(CrmAccountCreated), primarySessionId, northwind, primaryAt, 41, 62, "DK");
        var primaryReq = BuildEventRequest(rng, "CrmEndpoint", "ErpEndpoint", primarySessionId, nameof(CrmAccountCreated), northwind, "DK");
        var primaryCtx = new TimedMessageContext(primaryReq, primaryAt, "ErpEndpoint", 142, 30_184);
        await resolver.Handle(primaryCtx);
        await StampUpdatedAtAsync(store, "ErpEndpoint", primaryReq.EventId, primaryAt);

        var primaryFailedAt = primaryAt.AddMilliseconds(142 + 30_184);
        var primaryFailedMsgId = NextGuid(rng).ToString();
        var timeoutEx = ErpFailureReasons.CreateException("transient_dependency", nameof(CrmAccountCreated));
        await SendViaResponseServiceAsync(resolver, "ErpEndpoint", primaryFailedMsgId, primaryFailedAt, rs => rs.SendErrorResponse(primaryCtx, timeoutEx));
        await StampUpdatedAtAsync(store, "ErpEndpoint", primaryReq.EventId, primaryFailedAt);

        var deferredRequests = new List<Message>();
        foreach (var (minsAgo, qMs, pMs) in new[] { (18, 95L, 18L), (11, 88L, 14L) })
        {
            var t = now.AddMinutes(-minsAgo);
            var upd = new CrmAccountUpdated { AccountId = primaryAccountId, LegalName = "Northwind Traders", TaxId = "DK12345678", CountryCode = "DK", UpdatedAt = new DateTimeOffset(t, TimeSpan.Zero) };
            await DeliverSuccessAsync(resolver, store, rng, "CrmEndpoint", "NordicHubEndpoint", nameof(CrmAccountUpdated), primarySessionId, upd, t, 39, 54, "DK");
            var req = BuildEventRequest(rng, "CrmEndpoint", "ErpEndpoint", primarySessionId, nameof(CrmAccountUpdated), upd, "DK");
            deferredRequests.Add(req);
            var ctx = new TimedMessageContext(req, t, "ErpEndpoint", qMs, pMs);
            await resolver.Handle(ctx);
            await StampUpdatedAtAsync(store, "ErpEndpoint", req.EventId, t);
            var defAt = t.AddMilliseconds(qMs + pMs);
            var blockedEx = new SessionBlockedException($"Session '{primarySessionId}' is blocked by event '{primaryReq.EventId}'.", primaryReq.EventId);
            await SendViaResponseServiceAsync(resolver, "ErpEndpoint", NextGuid(rng).ToString(), defAt, rs => rs.SendDeferralResponse(ctx, blockedEx));
            await StampUpdatedAtAsync(store, "ErpEndpoint", req.EventId, defAt);
        }

        await SeedOperationalRecordsAsync(store, now, primaryFailedAt, orderFailTimes[1]);
        return new SeededDemoInfo(primaryReq.EventId, primaryFailedMsgId, primarySessionId, deferredRequests);
    }

    private static async Task SeedOrganicEventGroupAsync(ResolverService resolver, InMemoryMessageStore store, Random rng, DateTime t)
    {
        var company = Companies[rng.Next(Companies.Length)];
        var accountId = NextGuid(rng);
        var kind = rng.NextDouble();

        if (kind < 0.45)
        {
            var hub = RegionalHubs.ForCountry(company.Country).EndpointId;
            var accCreated = new CrmAccountCreated { AccountId = accountId, LegalName = company.Name, TaxId = $"{company.Country}{10000000 + rng.Next(89999999)}", CountryCode = company.Country, CreatedAt = new DateTimeOffset(t, TimeSpan.Zero) };
            await DeliverSuccessAsync(resolver, store, rng, "CrmEndpoint", "ErpEndpoint", nameof(CrmAccountCreated), accountId.ToString(), accCreated, t, rng.Next(24, 88), rng.Next(65, 220), company.Country);
            await DeliverSuccessAsync(resolver, store, rng, "CrmEndpoint", hub, nameof(CrmAccountCreated), accountId.ToString(), accCreated, t.AddMilliseconds(40), rng.Next(18, 60), rng.Next(32, 95), company.Country);
            var erpCustomer = new ErpCustomerCreated { Origin = CustomerOrigin.Crm, AccountId = accountId, ErpCustomerId = NextGuid(rng), CustomerNumber = $"C-{100000 + rng.Next(99999)}", LegalName = company.Name, TaxId = accCreated.TaxId, CountryCode = company.Country };
            await DeliverSuccessAsync(resolver, store, rng, "ErpEndpoint", "CrmEndpoint", nameof(ErpCustomerCreated), accountId.ToString(), erpCustomer, t.AddSeconds(1), rng.Next(22, 74), rng.Next(45, 140));
            await DeliverSuccessAsync(resolver, store, rng, "ErpEndpoint", "DataPlatformEndpoint", nameof(ErpCustomerCreated), accountId.ToString(), erpCustomer, t.AddSeconds(1), rng.Next(20, 68), rng.Next(38, 110));
        }
        else if (kind < 0.80)
        {
            var orderId = NextGuid(rng);
            var sku = Skus[rng.Next(Skus.Length)];
            var qty = 1 + rng.Next(5);
            var erpCustId = NextGuid(rng);
            await DeliverSuccessAsync(resolver, store, rng, "CrmEndpoint", "OrderProcessEndpoint", nameof(CrmOrderPlaced), orderId.ToString(), new CrmOrderPlaced { OrderId = orderId, AccountId = accountId, ErpCustomerId = erpCustId, Sku = sku, Quantity = qty, UnitPrice = 495m, PlacedAt = new DateTimeOffset(t, TimeSpan.Zero) }, t, rng.Next(20, 70), rng.Next(50, 150));
            await DeliverSuccessAsync(resolver, store, rng, "OrderProcessEndpoint", "ErpEndpoint", nameof(ReserveOrderStock), orderId.ToString(), new ReserveOrderStock { OrderId = orderId, Sku = sku, Quantity = qty }, t.AddSeconds(1), rng.Next(25, 80), rng.Next(70, 190));
            await DeliverSuccessAsync(resolver, store, rng, "ErpEndpoint", "OrderProcessEndpoint", nameof(ErpStockReserved), orderId.ToString(), new ErpStockReserved { OrderId = orderId, Sku = sku, Quantity = qty, ReservedAt = new DateTimeOffset(t.AddSeconds(2), TimeSpan.Zero) }, t.AddSeconds(2), rng.Next(22, 75), rng.Next(55, 160));
            await DeliverSuccessAsync(resolver, store, rng, "OrderProcessEndpoint", "ErpEndpoint", nameof(IssueOrderInvoice), orderId.ToString(), new IssueOrderInvoice { OrderId = orderId, AccountId = accountId, ErpCustomerId = erpCustId, Sku = sku, Quantity = qty, UnitPrice = 495m }, t.AddSeconds(3), rng.Next(26, 85), rng.Next(80, 230));
        }
        else
        {
            var contactId = NextGuid(rng);
            var contact = new CrmContactCreated { ContactId = contactId, AccountId = accountId, FirstName = "Alex", LastName = "Wilber", Email = "contact@example.com", Phone = "+45 31 12 34 56" };
            await DeliverSuccessAsync(resolver, store, rng, "CrmEndpoint", "AgentZoneEndpoint", nameof(CrmContactCreated), contactId.ToString(), contact, t, rng.Next(19, 55), rng.Next(40, 110));
        }
    }

    private static async Task DeliverSuccessAsync(
        ResolverService resolver, InMemoryMessageStore store, Random rng, string from, string to,
        string eventTypeId, string sessionId, object payload, DateTime enqueuedUtc, long queueMs, long procMs, string? routingKey = null)
    {
        var req = BuildEventRequest(rng, from, to, sessionId, eventTypeId, payload, routingKey);
        var ctx = new TimedMessageContext(req, enqueuedUtc, to, queueMs, procMs);
        await resolver.Handle(ctx);
        await StampUpdatedAtAsync(store, to, req.EventId, enqueuedUtc);
        var doneAt = enqueuedUtc.AddMilliseconds(queueMs + procMs);
        await SendViaResponseServiceAsync(resolver, to, NextGuid(rng).ToString(), doneAt, rs => rs.SendResolutionResponse(ctx));
        await StampUpdatedAtAsync(store, to, req.EventId, doneAt);
    }

    private static async Task SeedOperationalRecordsAsync(InMemoryMessageStore store, DateTime now, DateTime erpFailedAt, DateTime orderFailedAt)
    {
        await store.SetSiteAccessControl(new AccessControlList
        {
            Owners = ["alex.wilber@example.com", "megan.bowen@example.com"],
            Contributors = ["patti.fernandez@example.com", "agent:failure-triage"],
            Readers = ["nestor.wilke@example.com"],
            PiiReaders = ["adele.vance@example.com"],
        });
        await store.SetEndpointAccessControl("ErpEndpoint", new AccessControlList { Contributors = ["diego.siciliani@example.com"] });

        foreach (var ep in new[] { "CrmEndpoint", "ErpEndpoint", "DataPlatformEndpoint", "AgentZoneEndpoint", "NordicHubEndpoint", "DachHubEndpoint", "UnroutedHubEndpoint", "OrderProcessEndpoint" })
        {
            await store.SetEndpointMetadata(new EndpointMetadata { EndpointId = ep, IsHeartbeatEnabled = true, SubscriptionStatus = true, TechnicalContacts = [new TechnicalContact { Name = "Platform Operations", Email = "ops@example.com" }] });
            await store.SetHeartbeat(new Heartbeat { MessageId = Guid.NewGuid().ToString(), StartTime = now.AddSeconds(-42), ReceivedTime = now.AddSeconds(-41), EndTime = now.AddSeconds(-41), IntervalSeconds = 60, SdkVersion = "5.15.1", EndpointHeartbeatStatus = HeartbeatStatus.On }, ep);
        }

        await store.SetServiceHealth(new ServiceHealth { ServiceId = Constants.ResolverId, Status = HeartbeatStatus.On, Version = "5.15.1", LastSeenUtc = now.AddSeconds(-25), RoundTripMs = 34 });

        var rule = new AlertRule
        {
            RuleId = Guid.Parse("a1000000-0000-4000-8000-000000000001").ToString("N"),
            EndpointId = "ErpEndpoint",
            Name = "ERP failure backlog",
            Enabled = true,
            Condition = new AlertRuleCondition { Kind = AlertRuleConditionKinds.FailureBacklog, Threshold = 1 },
            CreatedBy = "alex.wilber@example.com",
            CreatedAtUtc = now.AddDays(-14),
            UpdatedAtUtc = now.AddDays(-14),
        };
        var saved = await store.TrySaveAlertRuleDefinition(rule, expectedVersion: null);
        if (saved is not null)
            await store.TrySaveAlertRuleState(saved.EndpointId, saved.RuleId, saved.Version, new AlertRuleState { Status = AlertRuleStatus.Firing, SinceUtc = erpFailedAt, LastValue = 1, UpdatedAtUtc = erpFailedAt, TransitionSeq = 1 });

        await store.SetEndpointAcknowledgement(new EndpointAcknowledgement
        {
            EndpointId = "OrderProcessEndpoint",
            AcknowledgementId = Guid.Parse("b2000000-0000-4000-8000-000000000001").ToString("N"),
            Reason = "Investigating out-of-order stock reservations",
            AcknowledgedBy = "megan.bowen@example.com",
            AcknowledgedAtUtc = orderFailedAt.AddMinutes(12),
            ExpiresAtUtc = now.AddHours(4),
            FailedCountAtAcknowledgement = 2,
        });
    }

    // Moves the clock, changes nothing else: InMemoryMessageStore.Upsert stamps UpdatedAt with UtcNow.
    public static async Task StampUpdatedAtAsync(InMemoryMessageStore store, string endpointId, string eventId, DateTime utcTime)
    {
        var row = await store.GetEvent(endpointId, eventId);
        if (row is not null) row.UpdatedAt = DateTime.SpecifyKind(utcTime, DateTimeKind.Utc);
    }

    private static Message BuildEventRequest(Random rng, string from, string to, string sessionId, string eventTypeId, object payload, string? routingKey = null)
    {
        var msgId = NextGuid(rng).ToString();
        return new Message
        {
            EventId = NextGuid(rng).ToString(), MessageId = msgId, CorrelationId = msgId,
            OriginatingMessageId = Constants.Self, ParentMessageId = Constants.Self,
            From = from, To = to, OriginatingFrom = from, SessionId = sessionId,
            EventTypeId = eventTypeId, MessageType = MessageType.EventRequest, RoutingKey = routingKey,
            MessageContent = new MessageContent { EventContent = new EventContent { EventTypeId = eventTypeId, EventJson = JsonConvert.SerializeObject(payload, UtcJson) } },
        };
    }

    public static async Task SendViaResponseServiceAsync(ResolverService resolver, string endpointId, string responseMessageId, DateTime enqueuedTimeUtc, Func<ResponseService, Task> send)
        => await send(new ResponseService(new ResolverForwardingSender(resolver, endpointId, responseMessageId, enqueuedTimeUtc)));

    private static Guid NextGuid(Random rng)
    {
        Span<byte> b = stackalloc byte[16];
        rng.NextBytes(b);
        b[7] = (byte)((b[7] & 0x0F) | 0x40);
        b[8] = (byte)((b[8] & 0x3F) | 0x80);
        return new Guid(b);
    }

    private sealed class ResolverForwardingSender(ResolverService resolver, string endpointId, string messageId, DateTime enqueuedTimeUtc) : ISender
    {
        public async Task Send(IMessage message, int messageEnqueueDelay = 0, CancellationToken cancellationToken = default)
        {
            if (message is Message mutable) { mutable.From ??= endpointId; mutable.MessageId ??= messageId; }
            await resolver.Handle(new TimedMessageContext(message, enqueuedTimeUtc, endpointId, message.QueueTimeMs, message.ProcessingTimeMs), cancellationToken);
        }
        public async Task Send(IEnumerable<IMessage> messages, int messageEnqueueDelay = 0, CancellationToken cancellationToken = default)
        {
            foreach (var m in messages) await Send(m, messageEnqueueDelay, cancellationToken);
        }
        public Task<long> ScheduleMessage(IMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task CancelScheduledMessage(long sequenceNumber, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

internal sealed class TimedMessageContext : InMemoryMessageContext, IReceivedMessage
{
    private readonly IMessage _inner;
    private readonly DateTime _enqueuedTimeUtc;
    private readonly string? _nimBusSource;

    public TimedMessageContext(IMessage message, DateTime enqueuedTimeUtc, string? nimBusSource = null, long? queueTimeMs = null, long? processingTimeMs = null)
        : base(message, new InMemorySessionState())
    {
        _inner = message;
        _enqueuedTimeUtc = DateTime.SpecifyKind(enqueuedTimeUtc, DateTimeKind.Utc);
        _nimBusSource = nimBusSource;
        QueueTimeMs = queueTimeMs;
        ProcessingTimeMs = processingTimeMs;
    }

    public new DateTime EnqueuedTimeUtc => _enqueuedTimeUtc;
    public string? NimBusSource => _nimBusSource;
    public new string? DeadLetterReason => _inner.DeadLetterReason ?? base.DeadLetterReason;
    public new string? DeadLetterErrorDescription => _inner.DeadLetterErrorDescription ?? base.DeadLetterErrorDescription;
    DateTime IReceivedMessage.EnqueuedTimeUtc => _enqueuedTimeUtc;
    string? IReceivedMessage.NimBusSource => _nimBusSource;
    string? IReceivedMessage.DeadLetterReason => DeadLetterReason;
    string? IReceivedMessage.DeadLetterErrorDescription => DeadLetterErrorDescription;
}
