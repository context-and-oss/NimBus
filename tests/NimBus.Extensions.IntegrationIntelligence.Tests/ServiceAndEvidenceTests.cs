#pragma warning disable CA1707, CA2007
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NimBus.Core.Diagnostics;
using NimBus.Core.Messages;
using NimBus.Core.Messages.PII;
using NimBus.Extensions.IntegrationIntelligence.Controllers;
using NimBus.Extensions.IntegrationIntelligence.Evidence;
using NimBus.Extensions.IntegrationIntelligence.Storage;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;

namespace NimBus.Extensions.IntegrationIntelligence.Tests;

[TestClass]
public sealed class ServiceAndEvidenceTests
{
    [TestMethod]
    public async Task Retention_Retries_After_Outage_And_Fences_Reservations_Without_Results()
    {
        var store = new InMemoryClassificationStore();
        var fixture = new ServiceFixture(store);
        var reservation = await store.ReserveAsync("failure", Guid.NewGuid().ToString("D"), false, DateTimeOffset.UtcNow,
            new ClassificationScope("failure", "event", "endpoint", null));
        fixture.Source.Throw = true;
        await ClassificationRetentionWorker.ReconcileAsync(store, fixture.Messages, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
        Assert.AreEqual("Active", (await store.GetLatestOperationAsync("failure"))!.Status);
        fixture.Source.Throw = false;
        fixture.Source.Deleted = true;
        await ClassificationRetentionWorker.ReconcileAsync(store, fixture.Messages, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
        await Assert.ThrowsExactlyAsync<ClassificationServiceException>(() => store.CompleteAsync(reservation.OperationId, DurableStoreConformanceTests.Result("failure", 1)));
        Assert.HasCount(0, await store.GetHistoryAsync("failure"));
    }

    [TestMethod]
    public async Task ClassificationRetentionWorker_Runs_Inside_ClassificationRetention_Background_Job_Scope()
    {
        string? observedJob = null;
        var inner = new InMemoryClassificationStore();
        var store = new ScopeObservingClassificationStore(inner, () => observedJob = NimBusBackgroundJobTelemetry.CurrentJob);
        var fixture = new ServiceFixture(inner);
        var services = new ServiceCollection();
        services.AddScoped<IFailureClassificationStore>(_ => store);
        services.AddScoped<IMessageTrackingStore>(_ => fixture.Messages);
        await using var sp = services.BuildServiceProvider();

        var worker = new ClassificationRetentionWorker(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ClassificationRetentionWorker>.Instance);

        await worker.RunOnceAsync(CancellationToken.None);

        Assert.AreEqual(NimBusBackgroundJobs.ClassificationRetention, observedJob);
        Assert.IsNull(NimBusBackgroundJobTelemetry.CurrentJob);
    }

    private sealed class ScopeObservingClassificationStore(InMemoryClassificationStore inner, Action onQuery)
        : IFailureClassificationStore, IClassificationRetentionStore
    {
        public Task<FailureClassification?> GetLatestAsync(string failureMessageId, CancellationToken cancellationToken = default) => inner.GetLatestAsync(failureMessageId, cancellationToken);
        public Task<IReadOnlyList<FailureClassification>> GetHistoryAsync(string failureMessageId, CancellationToken cancellationToken = default) => inner.GetHistoryAsync(failureMessageId, cancellationToken);
        public Task<ClassificationOperation?> GetLatestOperationAsync(string failureMessageId, CancellationToken cancellationToken = default) => inner.GetLatestOperationAsync(failureMessageId, cancellationToken);
        public Task<ClassificationReservation> ReserveAsync(string failureMessageId, string idempotencyKey, bool force, DateTimeOffset now, ClassificationScope? scope = null, CancellationToken cancellationToken = default) => inner.ReserveAsync(failureMessageId, idempotencyKey, force, now, scope, cancellationToken);
        public Task CompleteAsync(string operationId, FailureClassification result, CancellationToken cancellationToken = default) => inner.CompleteAsync(operationId, result, cancellationToken);
        public Task FailAsync(ClassificationReservation reservation, string errorCode, CancellationToken cancellationToken = default) => inner.FailAsync(reservation, errorCode, cancellationToken);
        public Task DeleteFailureAsync(string failureMessageId, CancellationToken cancellationToken = default) => inner.DeleteFailureAsync(failureMessageId, cancellationToken);

        public IAsyncEnumerable<ClassificationScope> GetRetentionCandidatesAsync(CancellationToken cancellationToken = default)
        {
            onQuery();
            return inner.GetRetentionCandidatesAsync(cancellationToken);
        }
    }

    [TestMethod]
    public async Task Evidence_Redacts_Before_Truncation_And_Withholds_Unverifiable_Text()
    {
        var fixture = new ServiceFixture();
        fixture.Options.MaximumErrorTextLength = 8;
        fixture.Source.Message.MessageContent.ErrorContent!.ErrorText = "sensitive-long-value";
        var input = await fixture.Evidence.BuildAsync("event", "failure");
        Assert.IsFalse(input!.Exception.Message!.Contains("sensitiv", StringComparison.Ordinal));
        fixture.Source.Message.MessageContent.EventContent = null!;
        input = await fixture.Evidence.BuildAsync("event", "failure");
        Assert.IsNull(input!.Exception.Message);
    }

    private const string StoredTrace =
        @"   at Crm.Adapter.CustomerMapper.MapAddress(CustomerDto dto) in C:\agent\_work\1\s\src\Crm.Adapter\CustomerMapper.cs:line 42" + "\n" +
        "   at Crm.Adapter.Handlers.Upsert(String id) in /home/runner/work/crm/src/Handlers.cs:line 7 with sensitive-long-value Password=hunter2";

    [TestMethod]
    public async Task Evidence_Carries_No_Stack_Trace_Unless_An_Owner_Allows_It()
    {
        var fixture = new ServiceFixture();
        fixture.Source.Message.MessageContent.ErrorContent!.ExceptionStackTrace = StoredTrace;

        var input = await fixture.Evidence.BuildAsync("event", "failure");

        Assert.IsNull(input!.StackTrace);
    }

    [TestMethod]
    public async Task An_Allowed_Stack_Trace_Keeps_Frames_And_File_Names_And_Drops_Paths_And_Secrets()
    {
        // Frames are what the agent needs; build paths, sensitive values and
        // credentials are not.
        var fixture = new ServiceFixture();
        fixture.Options.IncludeStackTrace = true;
        fixture.Source.Message.MessageContent.ErrorContent!.ExceptionStackTrace = StoredTrace;

        var trace = (await fixture.Evidence.BuildAsync("event", "failure"))!.StackTrace!;

        StringAssert.Contains(trace, "Crm.Adapter.CustomerMapper.MapAddress(CustomerDto dto) in CustomerMapper.cs:line 42", StringComparison.Ordinal);
        StringAssert.Contains(trace, "in Handlers.cs:line 7", StringComparison.Ordinal);
        Assert.IsFalse(trace.Contains("_work", StringComparison.Ordinal) || trace.Contains("/home/runner", StringComparison.Ordinal), trace);
        Assert.IsFalse(trace.Contains("sensitive-long-value", StringComparison.Ordinal), trace);
        Assert.IsFalse(trace.Contains("hunter2", StringComparison.Ordinal), trace);
    }

    [TestMethod]
    public async Task A_Stack_Trace_Whose_Sensitive_Values_Cannot_Be_Read_Is_Withheld()
    {
        var fixture = new ServiceFixture();
        fixture.Options.IncludeStackTrace = true;
        fixture.Source.Message.MessageContent.ErrorContent!.ExceptionStackTrace = StoredTrace;
        fixture.Source.Message.MessageContent.EventContent = null!;

        Assert.IsNull((await fixture.Evidence.BuildAsync("event", "failure"))!.StackTrace);
    }

    public sealed class OrderPlaced : Core.Events.Event
    {
        public Dictionary<string, Contact> Contacts { get; set; } = [];
    }

    public sealed class Contact
    {
        [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)]
        public string Name { get; set; } = "";

        public string Role { get; set; } = "";
    }

    private sealed class ShopEndpoint : Core.Endpoints.Endpoint
    {
        public ShopEndpoint() => Consumes<OrderPlaced>();
    }

    private sealed class ShopPlatform : Core.Platform
    {
        public ShopPlatform() => AddEndpoint(new ShopEndpoint());
    }

    [TestMethod]
    public async Task Evidence_Replaces_The_Sensitive_Values_In_A_Dictionary()
    {
        var fixture = new ServiceFixture(masker: new Core.Messages.PII.EventJsonMasker(new ShopPlatform()));
        fixture.Options.IncludeStackTrace = true;
        fixture.Options.IncludeEventPayload = true;
        fixture.Options.Data.IncludeRecentFailureHistory = true;
        var target = Failure(fixture.Source.Message, DateTime.UtcNow, "Jane Roe");
        fixture.Source.History.Add(Failure(new MessageEntity { MessageId = "earlier", EventId = "event", EndpointId = "endpoint", MessageType = MessageType.ErrorResponse }, DateTime.UtcNow.AddMinutes(-5), "Bo Berg"));

        var input = (await fixture.Evidence.BuildAsync("event", "failure"))!;
        var rationale = fixture.Evidence.ScrubAgentText(target, "Jane Roe, the buyer, has no address", 200);

        Assert.AreEqual("*** has no address, 5 * 3", input.Exception.Message);
        Assert.AreEqual("*** has no address, 5 * 3", input.RecentHistory.Single().ErrorMessage);
        StringAssert.Contains(input.StackTrace, "Save(***)", StringComparison.Ordinal);
        Assert.AreEqual("***, the buyer, has no address", rationale);
        StringAssert.Contains(input.EventPayloadJson, """{"buyer":{"Name":"***","Role":"buyer"}""", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("Ann Lee Jones left", "*** left", DisplayName = "Two values that overlap")]
    [DataRow("Pin **** used", "Pin *** used", DisplayName = "A value of asterisks")]
    [DataRow("Pin *** used", "Pin *** used", DisplayName = "A mask already in the text")]
    public void Each_place_a_sensitive_value_takes_in_a_text_becomes_one_mask(string text, string expected)
    {
        var fixture = new ServiceFixture(masker: new Core.Messages.PII.EventJsonMasker(new ShopPlatform()));
        var row = Failure(fixture.Source.Message, DateTime.UtcNow, "Ann Lee");
        row.MessageContent!.EventContent!.EventJson = """{"Contacts":{"a":{"Name":"Ann Lee"},"b":{"Name":"Lee Jones"},"c":{"Name":"****"}}}""";

        Assert.AreEqual(expected, fixture.Evidence.ScrubAgentText(row, text, 200));
    }

    // The name twice.
    private static MessageEntity Failure(MessageEntity row, DateTime at, string name)
    {
        row.EventTypeId = nameof(OrderPlaced);
        row.EnqueuedTimeUtc = at;
        row.MessageContent = new()
        {
            EventContent = new() { EventJson = """{"Contacts":{"buyer":{"Name":"NAME","Role":"buyer"},"owner":{"Name":"NAME","Role":"owner"}}}""".Replace("NAME", name, StringComparison.Ordinal) },
            ErrorContent = new() { ErrorType = "SaveException", ErrorText = $"{name} has no address, 5 * 3", ExceptionStackTrace = $"   at Crm.Handler.Save({name}) in Handler.cs:line 42" },
        };
        return row;
    }

    [TestMethod]
    public async Task Disabled_History_Is_Not_Read_And_Required_State_Has_Hard_Limit()
    {
        var fixture = new ServiceFixture();
        fixture.Options.Data.IncludeRecentFailureHistory = false;
        await fixture.Evidence.BuildAsync("event", "failure");
        Assert.AreEqual(0, fixture.Source.HistoryReads);
        fixture.Options.MaximumStateCharacters = 1000;
        fixture.Source.Message.EventTypeId = new string('x', 2000);
        var error = await Assert.ThrowsExactlyAsync<ClassificationServiceException>(() => fixture.Evidence.BuildAsync("event", "failure"));
        Assert.AreEqual("EvidenceTooLarge", error.Code);
    }

    [TestMethod]
    public async Task Reader_Can_Read_Saved_Result_After_Recovery()
    {
        var store = new InMemoryClassificationStore();
        var fixture = new ServiceFixture(store);
        var reservation = await store.ReserveAsync("failure", Guid.NewGuid().ToString("D"), false, DateTimeOffset.UtcNow,
            new ClassificationScope("failure", "event", "endpoint", null));
        var saved = DurableStoreConformanceTests.Result("failure", reservation.Revision);
        await store.CompleteAsync(reservation.OperationId, saved);
        fixture.Host.Contributor = false;
        fixture.Source.Current.ResolutionStatus = ResolutionStatus.Completed;

        Assert.AreEqual(saved.Id, (await fixture.Reader.GetLatestAsync("event", "failure", default))!.Id);
    }

    [TestMethod]
    public async Task Reader_Is_Required_For_Status_And_Store_Errors_Are_Sanitized_503()
    {
        var fixture = new ServiceFixture();
        fixture.Host.Reader = false;
        var status = new IntegrationIntelligenceStatusService(fixture.Options, new(true, []), fixture.Host);
        var error = await Assert.ThrowsExactlyAsync<ClassificationServiceException>(() => status.GetAsync("endpoint", default));
        Assert.AreEqual(403, error.StatusCode);
        fixture.Host.Reader = true;
        fixture.Source.Throw = true;
        var response = await new IntegrationIntelligenceReadController(fixture.Reader).GetClassification("event", "failure", default);
        Assert.AreEqual(503, ((ObjectResult)response).StatusCode);
        Assert.DoesNotContain("credential", System.Text.Json.JsonSerializer.Serialize(((ObjectResult)response).Value));
    }

    [TestMethod]
    public void Extension_Does_Not_Reference_Workflow_Mutation_Assemblies_Or_Contracts()
    {
        var assembly = typeof(FailureClassificationReader).Assembly;
        foreach (var reference in assembly.GetReferencedAssemblies())
            Assert.IsFalse(reference.Name!.StartsWith("NimBus.Resolver", StringComparison.Ordinal)
                || reference.Name.StartsWith("NimBus.Manager", StringComparison.Ordinal)
                || reference.Name.StartsWith("NimBus.WebApp", StringComparison.Ordinal)
                || reference.Name.StartsWith("NimBus.ServiceBus", StringComparison.Ordinal));
        var forbidden = new HashSet<string>(StringComparer.Ordinal) { "ISender", "IManagerClient", "IResolver", "IAdminService", "IEndpointStateStore", "ISubscriptionStore" };
        foreach (var type in assembly.GetTypes())
            foreach (var constructor in type.GetConstructors())
                foreach (var parameter in constructor.GetParameters())
                    Assert.IsFalse(forbidden.Contains(parameter.ParameterType.Name), $"{type.Name} takes {parameter.ParameterType.Name}");
    }
}

internal sealed class ServiceFixture
{
    public FailureClassificationOptions Options { get; } = new();
    public TestIntelligenceHost Host { get; } = new();
    public IMessageTrackingStore Messages { get; }
    public MessageSource Source => (MessageSource)(object)Messages;
    public FailureEvidenceBuilder Evidence { get; }
    public FailureClassificationReader Reader { get; }
    public ServiceFixture(IFailureClassificationStore? store = null, EventJsonMasker? masker = null)
    {
        store ??= new InMemoryClassificationStore();
        Messages = DispatchProxy.Create<IMessageTrackingStore, MessageSource>();
        Evidence = new(Messages, masker ?? (IEventJsonMasker)new TestMasker(), masker, new IntelligenceDataRedactor(), Options);
        Reader = new(Host, store, Messages);
    }
}

public class MessageSource : DispatchProxy
{
    public MessageEntity Message { get; } = new()
    {
        MessageId = "failure", EventId = "event", EndpointId = "endpoint", EventTypeId = "type", MessageType = MessageType.ErrorResponse,
        MessageContent = new() { EventContent = new() { EventJson = "{}" }, ErrorContent = new() { ErrorType = "BusinessException", ErrorText = "A business failure" } },
    };
    public UnresolvedEvent Current { get; } = new() { ResolutionStatus = ResolutionStatus.Failed, EndpointId = "endpoint", EventId = "event" };
    public bool Throw { get; set; }
    public bool Deleted { get; set; }
    public int HistoryReads { get; private set; }
    public List<MessageEntity> History { get; } = [];
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (Throw) throw new InvalidOperationException("credential must never leak");
        if (targetMethod!.Name == "GetMessage") return Task.FromResult(Message);
        if (targetMethod.Name == "GetEvent") return Task.FromResult(Deleted ? null! : Current);
        if (targetMethod.Name == "GetEventHistory") { HistoryReads++; return Task.FromResult<IEnumerable<MessageEntity>>(History.ToList()); }
        throw new NotSupportedException(targetMethod.Name);
    }
}

internal sealed class TestMasker : IEventJsonMasker
{
    public string Mask(string eventTypeId, string eventJson) => eventJson;
    public bool ContainsRedactPlaceholder(string eventTypeId, string eventJson) => false;
    public string StripMaskedMarker(string eventJson) => eventJson;
    public bool TryCollectSensitiveValues(string eventTypeId, string eventJson, out IReadOnlyCollection<string> values) { values = ["sensitive-long-value"]; return true; }
}

internal sealed class TestIntelligenceHost : IIntegrationIntelligenceHost
{
    public bool Reader { get; set; } = true;
    public bool Contributor { get; set; } = true;
    public string? CurrentActor => "operator";
    public List<string> Audits { get; } = [];
    public bool AuditThrows { get; set; }
    public Task<bool> EndpointExistsAsync(string endpointId, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> HasReaderAsync(string endpointId, CancellationToken cancellationToken = default) => Task.FromResult(Reader);
    public Task<bool> HasContributorAsync(string endpointId, CancellationToken cancellationToken = default) => Task.FromResult(Contributor);
    public Task AuditAsync(MessageAuditType type, string? eventId, string? endpointId, string data, bool accessDenied, CancellationToken cancellationToken = default)
    {
        if (AuditThrows) throw new InvalidOperationException("audit unavailable");
        Audits.Add(data);
        return Task.CompletedTask;
    }
}
