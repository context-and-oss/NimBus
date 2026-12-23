#pragma warning disable CA1707, CA2007
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;
using NimBus.WebApp.Services;
using Endpoint = NimBus.Core.Endpoints.Endpoint;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using Api = NimBus.WebApp.ManagementApi;
using System.Reflection;
using System.Runtime.Serialization;
using Newtonsoft.Json;
using NimBus.MessageStore.Abstractions;
using EventFilter = NimBus.MessageStore.EventFilter;

namespace NimBus.WebApp.Tests;

[TestClass]
public class PayloadSearchPolicyTests
{
    [TestMethod]
    [DataRow(false, false, true, false, 403)]
    [DataRow(true, false, true, false, 403)]
    [DataRow(true, true, true, false, 200)]
    [DataRow(false, false, false, false, 403)]
    [DataRow(false, false, true, true, 403)]
    public async Task Api_enforces_payload_search_policy(bool sensitive, bool pii, bool reader, bool unknownFilter, int expectedStatus)
    {
        Endpoint endpoint = sensitive ? new Receiver<PrivateEvent>() : new Receiver<PublicEvent>();
        var platform = new SearchPlatform(endpoint);
        var store = new InMemoryMessageStore();
        var trackingStore = DispatchProxy.Create<IMessageTrackingStore, SearchStore>();
        var recordingStore = (SearchStore)trackingStore;
        recordingStore.Inner = store;
        var sut = new EventImplementation(null!, platform, null!, null!,
            NullLogger<EventImplementation>.Instance, trackingStore, new SearchAuthorization(pii, reader), null!, null!,
            new AuditLogService(NullLogger<AuditLogService>.Instance, store), null!,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new PayloadRedaction(new EventJsonMasker(platform)), new EventJsonMasker(platform));
        var result = await sut.PostApiEventEndpointIdGetByFilterAsync(new Api.SearchRequest
        {
            EventFilter = new Api.EventFilter { Payload = "contact", EventTypeId = unknownFilter ? ["OldUnknownType"] : [] },
            MaxSearchItemsCount = 100,
        }, endpoint.Id);

        if (expectedStatus == 403)
        {
            Assert.IsTrue(result.Result is ForbidResult || result.Result is ObjectResult { StatusCode: 403 });
            Assert.IsNull(recordingStore.Filter);
        }
        else
        {
            Assert.IsNotNull(result.Value);
            if (!pii)
                CollectionAssert.AreEqual(new[] { nameof(PublicEvent) }, recordingStore.Filter!.EventTypeId);
        }
    }

    public class SearchStore : DispatchProxy
    {
        public InMemoryMessageStore Inner { get; set; } = null!;
        public EventFilter? Filter { get; private set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IMessageTrackingStore.GetEventsByFilter))
                Filter = (EventFilter)args![0]!;
            return targetMethod.Invoke(Inner, args);
        }
    }

    private sealed class SearchPlatform : NimBus.Core.Platform
    {
        public SearchPlatform(Endpoint endpoint) { AddEndpoint(endpoint); }
    }

    private sealed class SearchAuthorization(bool pii, bool reader) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(reader);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(pii);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());
        public string? GetCurrentUserName() => "reader";
    }

    [TestMethod]
    public void Non_sensitive_receiver_is_allowed()
    {
        CollectionAssert.AreEqual(new[] { nameof(PublicEvent) },
            PayloadSearchPolicy.GetNonSensitiveReceivedTypes(new Receiver<PublicEvent>()));
    }

    [TestMethod]
    public void Sensitive_nested_and_unknown_shapes_require_pii()
    {
        Assert.IsNull(PayloadSearchPolicy.GetNonSensitiveReceivedTypes(new Receiver<PrivateEvent>()));
        Assert.IsNull(PayloadSearchPolicy.GetNonSensitiveReceivedTypes(new Receiver<NestedEvent>()));
        Assert.IsNull(PayloadSearchPolicy.GetNonSensitiveReceivedTypes(new Receiver<DynamicEvent>()));
    }

    [TestMethod]
    public void Mixed_and_empty_receivers_require_pii()
    {
        Assert.IsNull(PayloadSearchPolicy.GetNonSensitiveReceivedTypes(new MixedReceiver()));
        Assert.IsNull(PayloadSearchPolicy.GetNonSensitiveReceivedTypes(new EmptyReceiver()));
    }

    [TestMethod]
    [DataRow(typeof(JsonIgnoredEvent))]
    [DataRow(typeof(IgnoreDataMemberEvent))]
    [DataRow(typeof(OptInEvent))]
    [DataRow(typeof(DataContractEvent))]
    [DataRow(typeof(NonSerializedEvent))]
    [DataRow(typeof(ShouldSerializeEvent))]
    [DataRow(typeof(NestedJsonIgnoredEvent))]
    public void Sensitive_member_that_is_no_longer_serialized_requires_pii(Type eventType)
    {
        var receiver = (Endpoint)Activator.CreateInstance(typeof(Receiver<>).MakeGenericType(eventType))!;

        Assert.IsNull(PayloadSearchPolicy.GetNonSensitiveReceivedTypes(receiver));
        Assert.IsFalse(PayloadSearchPolicy.IsNonSensitive(eventType), "Search and error text use one rule.");
    }

    [TestMethod]
    public void Member_that_is_no_longer_serialized_and_not_sensitive_is_allowed()
    {
        CollectionAssert.AreEqual(new[] { nameof(IgnoredPublicEvent) },
            PayloadSearchPolicy.GetNonSensitiveReceivedTypes(new Receiver<IgnoredPublicEvent>()));
        Assert.IsTrue(PayloadSearchPolicy.IsNonSensitive(typeof(IgnoredPublicEvent)));
    }

    [TestMethod]
    [DataRow(typeof(JsonIgnoredEvent))]
    [DataRow(typeof(IgnoreDataMemberEvent))]
    [DataRow(typeof(OptInEvent))]
    [DataRow(typeof(DataContractEvent))]
    [DataRow(typeof(ShouldSerializeEvent))]
    public void Stored_value_of_a_sensitive_member_that_is_no_longer_serialized_is_masked(Type eventType)
    {
        var receiver = (Endpoint)Activator.CreateInstance(typeof(Receiver<>).MakeGenericType(eventType))!;
        var masker = new EventJsonMasker(new SearchPlatform(receiver));

        var masked = masker.Mask(eventType.Name, """{"Email":"alex@example.com"}""");

        Assert.IsFalse(masked.Contains("alex@example.com", StringComparison.Ordinal), masked);
    }

    public class JsonIgnoredEvent : Event { [Sensitive, JsonIgnore] public string Email { get; set; } = ""; }
    public class IgnoreDataMemberEvent : Event { [Sensitive, IgnoreDataMember] public string Email { get; set; } = ""; }
    [JsonObject(MemberSerialization.OptIn)]
    public class OptInEvent : Event
    {
        [JsonProperty] public string ContactId { get; set; } = "";
        [Sensitive] public string Email { get; set; } = "";
    }
    [DataContract]
    public class DataContractEvent : Event
    {
        [DataMember] public string ContactId { get; set; } = "";
        [Sensitive] public string Email { get; set; } = "";
    }
#pragma warning disable CA1051 // [NonSerialized] applies to fields only.
    public class NonSerializedEvent : Event { [NonSerialized] public PrivateEvent? Contact; }
#pragma warning restore CA1051
    public class ShouldSerializeEvent : Event
    {
        [Sensitive] public string Email { get; set; } = "";
        public bool ShouldSerializeEmail() => false;
    }
    public class NestedJsonIgnoredEvent : Event { public JsonIgnoredEvent[] Contacts { get; set; } = []; }
    public class IgnoredPublicEvent : Event { [JsonIgnore] public string Note { get; set; } = ""; }
    public class PublicEvent : Event { public string ContactId { get; set; } = ""; }
    public class PrivateEvent : Event { [Sensitive] public string Email { get; set; } = ""; }
    public class NestedEvent : Event { public PrivateEvent[] Contacts { get; set; } = []; }
    public class DynamicEvent : Event { public object? Data { get; set; } }
    private sealed class Receiver<T> : Endpoint where T : IEvent, new()
    {
        public Receiver() { Consumes<T>(); }
    }
    private sealed class MixedReceiver : Endpoint
    {
        public MixedReceiver() { Consumes<PublicEvent>(); Consumes<PrivateEvent>(); }
    }
    private sealed class EmptyReceiver : Endpoint { }
}
