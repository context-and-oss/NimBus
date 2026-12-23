#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages.PII;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Insights;
using Api = NimBus.WebApp.ManagementApi;
using Msg = NimBus.Core.Messages;

namespace NimBus.WebApp.Tests;

/// <summary>A hand-off reason follows the rule for error text on every route that returns one.</summary>
[TestClass]
public class HandoffReasonRedactionTests
{
    private const string Secret = "Jane Roe";
    private const string Endpoint = "ClinicEndpoint";
    private const string Session = "s1";
    private const string Reason = $"Waiting for the import of {Secret}";
    private const string Scrubbed = "Waiting for the import of ***";
    private const string PendingId = "evt-pending";
    private const string FailedId = "evt-failed";
    private const string DeadId = "evt-dead";
    private const string DeadResolvedId = "evt-dead-resolved";
    private const string UnsupportedId = "evt-unsupported";

    public class PatientImported : NimBus.Core.Events.Event
    {
        [Sensitive]
        public string Name { get; set; } = string.Empty;
    }

    public class ImportScheduled : NimBus.Core.Events.Event
    {
        public string Name { get; set; } = string.Empty;
    }

    /// <summary>Holds no sensitive field, but a dictionary without text keys can't be classified.</summary>
    public class WardsCounted : NimBus.Core.Events.Event
    {
        public Dictionary<int, string> Wards { get; set; } = [];
    }

    private sealed class ClinicEndpoint : NimBus.Core.Endpoints.Endpoint
    {
        public ClinicEndpoint() { Consumes<PatientImported>(); Consumes<ImportScheduled>(); Consumes<WardsCounted>(); }
    }

    private sealed class ClinicPlatform : NimBus.Core.Platform
    {
        public ClinicPlatform() { AddEndpoint(new ClinicEndpoint()); }
    }

    /// <summary>Every REST read that returns a hand-off reason, and the reasons it returned.</summary>
    private static readonly Dictionary<string, Func<Harness, Task<IEnumerable<string?>>>> Routes = new()
    {
        ["event"] = async h => Of((await h.Events.GetEventIdAsync(PendingId, Endpoint)).Value!),
        ["unresolved failed event"] = async h => Of((await h.Events.GetUnresolvedFailedEventIdAsync(Endpoint, FailedId, Session)).Value!),
        ["dead-lettered event"] = async h => Of((await h.Events.GetEventDeadletterEndpointIdEventIdAsync(Endpoint, DeadId, Session)).Value!),
        ["unsupported event"] = async h => Of((await h.Events.GetEventUnsupportedEndpointIdEventIdAsync(Endpoint, UnsupportedId, Session)).Value!),
        ["pending events"] = async h => Of((await h.Events.GetEventPendingIdAsync(Endpoint)).Value!),
        ["event search"] = async h => Of((await h.Events.PostApiEventEndpointIdGetByFilterAsync(
            new Api.SearchRequest { EventFilter = new Api.EventFilter(), MaxSearchItemsCount = 50 }, Endpoint)).Value!.Events),
        ["failed search"] = async h => Of((await h.Failed.PostFailedSearchAsync(
            new Api.FailedSearchRequest { Filter = new Api.FailedSearchFilter() })).Value!.Events),
        ["endpoint status events"] = async h => Of(Ok<Dictionary<string, Api.Event>>((await h.Endpoints.EndpointstatusAsync(Endpoint)).Result).Values),
        ["endpoint status events by id"] = async h => Of(Ok<Dictionary<string, Api.Event>>((await h.Endpoints.GetEndpointStatusIdAsync(Endpoint)).Result).Values),
        ["endpoint status"] = async h => Of(Ok<Api.EndpointStatus>(
            (await h.Endpoints.GetApiEndpointstatusStatusEndpointNameAsync(Endpoint)).Result).EnrichedUnresolvedEvents),
        ["endpoint status by token"] = async h => Of(Ok<Api.EndpointStatus>(
            (await h.Endpoints.PostApiEndpointStatusEndpointNameTokenAsync(new Api.ContinuationToken { Token = "" }, Endpoint)).Result).EnrichedUnresolvedEvents),
        ["endpoint status page"] = async h => Of(Ok<Api.EndpointStatus>(
            (await h.Endpoints.PostEndpointStatusIdTokenAsync(new Api.ContinuationToken { Token = "" }, Endpoint)).Result).EnrichedUnresolvedEvents),
        ["message"] = async h => Of((await h.Events.GetEventIdsAsync(PendingId, $"{PendingId}-response")).Value!),
        ["event details"] = async h => Of((await h.Events.GetEventDetailsIdAsync(FailedId, Endpoint)).Value!),
        ["dead-letter details"] = async h => Of((await h.Events.GetEventDetailsIdAsync(DeadId, Endpoint)).Value!),
        ["dead-letter details of a resolved event"] = async h => Of((await h.Events.GetEventDetailsIdAsync(DeadResolvedId, Endpoint)).Value!),
        ["event history"] = async h => Of((await h.Events.GetEventDetailsHistoryIdAsync(PendingId, Endpoint)).Value!),
        ["message search"] = async h => Of((await new MessageImplementation(h.Store, h.Authorization, h.Redaction)
            .PostMessagesSearchAsync(new Api.MessageSearchRequest())).Value!.Messages),
    };

    public static IEnumerable<object[]> EveryRoute => Routes.Keys.Select(name => new object[] { name });

    [TestMethod]
    [DynamicData(nameof(EveryRoute))]
    public async Task A_reader_gets_the_reason_with_the_sensitive_value_masked(string route)
        => await AssertReasonsAsync(route, await Harness.CreateAsync(pii: false), Scrubbed);

    [TestMethod]
    [DynamicData(nameof(EveryRoute))]
    public async Task A_pii_reader_gets_the_reason_as_stored(string route)
        => await AssertReasonsAsync(route, await Harness.CreateAsync(pii: true), Reason);

    [TestMethod]
    [DynamicData(nameof(EveryRoute))]
    public async Task A_type_without_sensitive_fields_keeps_the_reason_and_reads_no_history(string route)
    {
        var h = await Harness.CreateAsync(pii: false, nameof(ImportScheduled));

        await AssertReasonsAsync(route, h, Reason);

        // The history route reads the history itself, to list it.
        Assert.AreEqual(route == "event history" ? 1 : 0, h.Store.HistoryReads.Count);
    }

    [TestMethod]
    public async Task A_credential_in_the_reason_is_redacted_for_a_type_without_sensitive_fields()
    {
        var h = await Harness.CreateAsync(pii: false);
        var message = new Api.Message
        {
            EndpointId = Endpoint, EventId = PendingId, EventTypeId = nameof(ImportScheduled), HandoffReason = "Waiting for the import, password=hunter2",
        };

        await h.Redaction.RedactAsync([message], h.Store);

        Assert.AreEqual("Waiting for the import, password=[redacted]", message.HandoffReason);
        Assert.AreEqual(0, h.Store.HistoryReads.Count);
    }

    [TestMethod]
    public async Task A_type_that_cannot_be_classified_is_read_and_keeps_the_reason_up_to_the_read_limit()
    {
        var h = await Harness.CreateAsync(pii: false);
        var messages = Enumerable.Range(0, ErrorTextScrubber.MaxEventReads + 1).Select(i => new Api.Message
        {
            EndpointId = Endpoint, EventId = $"evt-{i:0000}", EventTypeId = nameof(WardsCounted), HandoffReason = Reason,
        }).ToList();
        foreach (var m in messages)
            await h.Store.StoreMessage(Harness.Message(m.EventId, "request", Msg.MessageType.EventRequest, DateTime.UtcNow, nameof(WardsCounted)));

        await h.Redaction.RedactAsync(messages, h.Store);

        Assert.IsTrue(messages.SkipLast(1).All(m => m.HandoffReason == Reason));
        Assert.AreEqual(ErrorTextScrubber.UnverifiedMarker, messages[^1].HandoffReason);
        Assert.AreEqual(ErrorTextScrubber.MaxEventReads, h.Store.HistoryReads.Count);
    }

    [TestMethod]
    [DataRow(FailedId, $"{FailedId}-response", "")]
    [DataRow(DeadId, $"{DeadId}-response", "Deadlettered Event")]
    [DataRow(DeadResolvedId, $"{DeadResolvedId}-request", "")]
    public async Task Each_details_route_reads_its_own_message(string eventId, string messageId, string errorText)
    {
        var h = await Harness.CreateAsync(pii: true);

        var message = (await h.Events.GetEventDetailsIdAsync(eventId, Endpoint)).Value!.FailedMessage;

        Assert.AreEqual(messageId, message.MessageId);
        Assert.AreEqual(errorText, message.ErrorContent?.ErrorText ?? string.Empty);
    }

    [TestMethod]
    [DynamicData(nameof(EveryRoute))]
    public async Task A_type_missing_from_the_catalog_shows_the_marker(string route)
        => await AssertReasonsAsync(route, await Harness.CreateAsync(pii: false, "NotInTheCatalog"), ErrorTextScrubber.UnverifiedMarker);

    [TestMethod]
    [DataRow("events", false)]
    [DataRow("events", true)]
    [DataRow("messages", false)]
    [DataRow("messages", true)]
    public async Task Past_the_read_limit_a_reason_shows_the_marker_and_an_error_text_never_waits_for_one(string rows, bool lastHasError)
    {
        var h = await Harness.CreateAsync(pii: false);
        const string error = $"{Secret} not found";
        var ids = Enumerable.Range(0, ErrorTextScrubber.MaxEventReads + 1).Select(i => i.ToString("evt-0000", CultureInfo.InvariantCulture)).ToList();
        foreach (var id in ids)
            await h.Store.StoreMessage(Harness.Message(id, "request", Msg.MessageType.EventRequest, DateTime.UtcNow, nameof(PatientImported)));
        string? Error(string id) => lastHasError && id == ids[^1] ? error : null;

        List<(string? Reason, string? Error)> read;
        if (rows == "events")
        {
            var events = ids.Select(id => new Api.Event
            {
                EndpointId = Endpoint, EventId = id, EventTypeId = nameof(PatientImported), HandoffReason = Reason,
                MessageContent = new Api.MessageContent { ErrorContent = new Api.ErrorContent { ErrorText = Error(id) } },
            }).ToList();
            await h.Redaction.RedactAsync(events, h.Store);
            read = events.Select(e => ((string?)e.HandoffReason, (string?)e.MessageContent.ErrorContent.ErrorText)).ToList();
        }
        else
        {
            var messages = ids.Select(id => new Api.Message
            {
                EndpointId = Endpoint, EventId = id, EventTypeId = nameof(PatientImported), HandoffReason = Reason,
                ErrorContent = new Api.MessageErrorContent { ErrorText = Error(id) },
            }).ToList();
            await h.Redaction.RedactAsync(messages, h.Store);
            read = messages.Select(m => ((string?)m.HandoffReason, (string?)m.ErrorContent.ErrorText)).ToList();
        }

        var withheld = lastHasError ? ErrorTextScrubber.MaxEventReads - 1 : ErrorTextScrubber.MaxEventReads;
        CollectionAssert.AreEqual(
            ids.Select((_, i) => i == withheld ? ErrorTextScrubber.UnverifiedMarker : Scrubbed).ToList(), read.Select(r => r.Reason).ToList());
        Assert.AreEqual(lastHasError ? "*** not found" : null, read[^1].Error);
        CollectionAssert.AreEqual(
            (lastHasError ? ids.TakeLast(1).Concat(ids.Take(withheld)) : ids.Take(withheld)).ToList(), h.Store.HistoryReads,
            "Events with error text are read first, the others in the order of the rows.");
    }

    private static async Task AssertReasonsAsync(string route, Harness h, string expected)
    {
        var reasons = (await Routes[route](h)).ToList();

        Assert.AreNotEqual(0, reasons.Count, $"{route} returned no row.");
        foreach (var reason in reasons)
            Assert.AreEqual(expected, reason);
    }

    private static T Ok<T>(ActionResult? result) => (T)((OkObjectResult)result!).Value!;
    private static IEnumerable<string?> Of(Api.Event e) => [e.HandoffReason];
    private static IEnumerable<string?> Of(IEnumerable<Api.Event> events) => events.Select(e => (string?)e.HandoffReason);
    private static IEnumerable<string?> Of(Api.Message m) => [m.HandoffReason];
    private static IEnumerable<string?> Of(IEnumerable<Api.Message> messages) => messages.Select(m => (string?)m.HandoffReason);
    private static IEnumerable<string?> Of(Api.EventDetails details)
        => Of(new[] { details.FailedMessage, details.OriginatingMessage }.Where(m => m is not null));

    private sealed class Harness
    {
        private readonly ClinicPlatform _platform = new();

        private Harness(bool pii)
        {
            Authorization = new StubAuthorization(pii);
            var masker = new EventJsonMasker(_platform);
            Redaction = new PayloadRedaction(masker, _platform);
            var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
            var audit = new AuditLogService(NullLogger<AuditLogService>.Instance, Store);
            Events = new EventImplementation(null!, _platform, null!, null!, NullLogger<EventImplementation>.Instance, Store, Authorization,
                null!, null!, audit, null!, http, Redaction, masker);
            Failed = new FailedImplementation(_platform, Store, Authorization, audit, http, Redaction, NullLogger<FailedImplementation>.Instance,
                new FailedInsightsServiceTests.FakeEnrichment { IsEnabled = false }, FailedInsightsServiceTests.NewCache(), Options.Create(new FailedInsightsOptions()));
            Endpoints = new EndpointImplementation(http, _platform, new ConfigurationBuilder().Build(), Store, Store, Store, null!, Authorization,
                NullLogger<EndpointImplementation>.Instance, audit, FailedInsightsServiceTests.NewCache(), Redaction);
        }

        public CountingStore Store { get; } = new();
        public StubAuthorization Authorization { get; }
        public PayloadRedaction Redaction { get; }
        public EventImplementation Events { get; }
        public FailedImplementation Failed { get; }
        public EndpointImplementation Endpoints { get; }

        /// <summary>One event in each status, with a hand-off reason and no error text.</summary>
        public static async Task<Harness> CreateAsync(bool pii, string eventTypeId = nameof(PatientImported))
        {
            var h = new Harness(pii);
            await h.SeedAsync(PendingId, eventTypeId, Msg.MessageType.PendingHandoffResponse, h.Store.UploadPendingMessage);
            await h.SeedAsync(FailedId, eventTypeId, Msg.MessageType.ErrorResponse, h.Store.UploadFailedMessage);
            await h.SeedAsync(DeadId, eventTypeId, Msg.MessageType.ErrorResponse, h.Store.UploadDeadletteredMessage);
            await h.SeedAsync(DeadResolvedId, eventTypeId, Msg.MessageType.ResolutionResponse, h.Store.UploadDeadletteredMessage);
            await h.SeedAsync(UnsupportedId, eventTypeId, Msg.MessageType.UnsupportedResponse, h.Store.UploadUnsupportedMessage);
            h.Store.HistoryReads.Clear();
            return h;
        }

        public static MessageEntity Message(string eventId, string suffix, Msg.MessageType type, DateTime at, string eventTypeId) => new()
        {
            EventId = eventId,
            MessageId = $"{eventId}-{suffix}",
            OriginatingMessageId = $"{eventId}-request",
            SessionId = Session,
            EndpointId = Endpoint,
            To = Endpoint,
            EventTypeId = eventTypeId,
            MessageType = type,
            EnqueuedTimeUtc = at,
            HandoffReason = Reason,
            MessageContent = new Msg.MessageContent
            {
                EventContent = new Msg.EventContent { EventJson = $"{{\"Name\":\"{Secret}\"}}", EventTypeId = eventTypeId },
            },
        };

        private async Task SeedAsync(string eventId, string eventTypeId, Msg.MessageType type,
            Func<string, string, string, UnresolvedEvent, Task<bool>> upload)
        {
            var at = DateTime.UtcNow.AddMinutes(-30);
            await Store.StoreMessage(Message(eventId, "request", Msg.MessageType.EventRequest, at, eventTypeId));
            var response = Message(eventId, "response", type, at.AddMinutes(1), eventTypeId);
            // The details route finds a failed message by its error content, and looks for a dead-lettered one after that.
            if (eventId == FailedId) response.MessageContent!.ErrorContent = new Msg.ErrorContent();
            await Store.StoreMessage(response);
            await upload(eventId, Session, Endpoint, new UnresolvedEvent
            {
                EventId = eventId,
                SessionId = Session,
                EndpointId = Endpoint,
                EventTypeId = eventTypeId,
                LastMessageId = response.MessageId,
                HandoffReason = Reason,
                UpdatedAt = at.AddMinutes(1),
                EnqueuedTimeUtc = at,
                MessageContent = response.MessageContent!,
            });
        }
    }

    private sealed class CountingStore : InMemoryMessageStore, IMessageTrackingStore
    {
        private readonly object _lock = new();

        /// <summary>The events whose history was read, in the order the reads started.</summary>
        public List<string> HistoryReads { get; } = [];

        Task<IEnumerable<MessageEntity>> IMessageTrackingStore.GetEventHistory(string eventId)
        {
            lock (_lock) HistoryReads.Add(eventId);
            return GetEventHistory(eventId);
        }
    }

    private sealed class StubAuthorization(bool pii) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(required <= AccessRole.Reader);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(pii);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());
        public string? GetCurrentUserName() => "reader";
    }
}
