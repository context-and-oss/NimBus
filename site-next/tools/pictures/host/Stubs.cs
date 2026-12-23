using System.Security.Claims;
using System.Text.Encodings.Web;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using NimBus.Core.Messages;
using NimBus.Manager;
using NimBus.Management.ServiceBus;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Resolver.Services;
using NimBus.Testing.Conformance;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.ApplicationInsights;
using NimBus.WebApp.Services.Heartbeat;
using NimBus.WebApp.Services.IntegrationIntelligence;

namespace NimBus.PictureHost;

internal sealed class SettableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
{
    private DateTimeOffset _now = initialUtc;
    public void SetUtcNow(DateTimeOffset utcNow) => _now = utcNow;
    public override DateTimeOffset GetUtcNow() => _now;
}

internal sealed class PictureUserAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "alex-wilber"),
            new Claim(ClaimTypes.Name, "Alex Wilber"),
            new Claim(ClaimTypes.Email, "alex.wilber@example.com"),
            new Claim("groups", EndpointAuthorizationService.AdminMarkerClaimValue),
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }
}

internal sealed class ForwardingManagerClient(
    InMemoryMessageStore store, SettableTimeProvider clock, SeededDemoInfo seeded)
    : IManagerClient, IManagerCommandClient
{
    private readonly ResolverService _resolver = new(store, metadataStore: store, serviceHealthStore: store);

    public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson)
        => Resubmit(errorResponse, endpoint, eventTypeId, eventJson, Guid.NewGuid().ToString());

    public async Task Resubmit(
        MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson, string commandMessageId)
    {
        clock.SetUtcNow(DateTimeOffset.UtcNow);
        var now = clock.GetUtcNow().UtcDateTime;
        var req = new NimBus.Core.Messages.Message
        {
            EventId = errorResponse.EventId,
            MessageId = commandMessageId,
            CorrelationId = errorResponse.MessageId,
            OriginatingMessageId = errorResponse.OriginatingMessageId ?? errorResponse.MessageId,
            ParentMessageId = errorResponse.MessageId,
            From = Constants.ManagerId,
            To = endpoint,
            OriginatingFrom = errorResponse.OriginatingFrom,
            SessionId = errorResponse.SessionId,
            EventTypeId = eventTypeId,
            MessageType = NimBus.Core.Messages.MessageType.ResubmissionRequest,
            MessageContent = new NimBus.Core.Messages.MessageContent
            {
                EventContent = new NimBus.Core.Messages.EventContent { EventTypeId = eventTypeId, EventJson = eventJson },
            },
        };
        var reqCtx = new TimedMessageContext(req, now, endpoint, queueTimeMs: 42, processingTimeMs: 218);
        await _resolver.Handle(reqCtx);
        await DemoSeeder.StampUpdatedAtAsync(store, endpoint, errorResponse.EventId, now);

        var doneAt = now.AddMilliseconds(260);
        await DemoSeeder.SendViaResponseServiceAsync(_resolver, endpoint, Guid.NewGuid().ToString(), doneAt, rs => rs.SendResolutionResponse(reqCtx));
        await DemoSeeder.StampUpdatedAtAsync(store, endpoint, errorResponse.EventId, doneAt);

        if (string.Equals(errorResponse.EventId, seeded.PrimaryEventId, StringComparison.OrdinalIgnoreCase))
        {
            var t = doneAt.AddSeconds(2);
            foreach (var deferred in seeded.DeferredRequests)
            {
                var replayCtx = new TimedMessageContext(deferred, t, endpoint, queueTimeMs: 38, processingTimeMs: 96);
                await DemoSeeder.SendViaResponseServiceAsync(_resolver, endpoint, Guid.NewGuid().ToString(), t.AddMilliseconds(134), rs => rs.SendResolutionResponse(replayCtx));
                await DemoSeeder.StampUpdatedAtAsync(store, endpoint, deferred.EventId, t.AddMilliseconds(134));
                t = t.AddSeconds(1);
            }
        }
    }

    public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId) => Task.CompletedTask;
    public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId, string commandMessageId) => Task.CompletedTask;
}

internal sealed class InMemoryStorageProviderRegistration : IStorageProviderRegistration
{
    public string ProviderName => "InMemory";
}

internal sealed class InMemoryStorageProviderCapabilities : IStorageProviderCapabilities
{
    public bool SupportsCrossAccountCopy => false;
}

internal sealed class NoopApplicationInsightsService : IApplicationInsightsService
{
    public Task<IEnumerable<LogEntry>> GetLogs(string messageId, SeverityLevel minimumLevel = SeverityLevel.Information) => Task.FromResult<IEnumerable<LogEntry>>([]);
    public Task<IEnumerable<LogEntry>> GetLogs(Filter filter) => Task.FromResult<IEnumerable<LogEntry>>([]);
    public Task<IEnumerable<LatencyMetric>> GetLatencyMetrics(TimeSpan period) => Task.FromResult<IEnumerable<LatencyMetric>>([]);
}

internal sealed class NoopHeartbeatMessageSender : IHeartbeatMessageSender
{
    public Task SendAsync(string topicName, NimBus.Core.Messages.Message message, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal sealed class NoopResolverDeadLetterClient : IResolverDeadLetterClient
{
    public Task<DeadLetterOverview> GetOverviewAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default)
        => Task.FromResult(new DeadLetterOverview { TotalMessageCount = 0, SnapshotLimit = 500, Reasons = [] });
    public Task<BulkOperationResult> ResubmitAsync(string topicName, string subscriptionName, bool all, string? reason, CancellationToken cancellationToken = default)
        => Task.FromResult(new BulkOperationResult());
}

internal sealed class NoopIntelligenceSettingsStore : IIntelligenceSettingsStore
{
    public Task<IntelligenceSettingsDocument?> ReadAsync(CancellationToken cancellationToken) => Task.FromResult<IntelligenceSettingsDocument?>(null);
    public Task<bool> TrySaveAsync(IntelligenceSettingsDocument document, string expectedRevision, CancellationToken cancellationToken) => Task.FromResult(false);
}

internal sealed class NoopServiceBusManagement : IServiceBusManagement
{
    public Task CreateCustomRule(string topicName, string subscriptionName, string ruleName, string filter, string? action) => Task.CompletedTask;
    public Task CreateSubscription(string topicName, string subscriptionName) => Task.CompletedTask;
    public Task DeleteRule(string topicName, string subscriptionName, string ruleName) => Task.CompletedTask;
    public Task DeleteSubscription(string topicName, string subscriptionName) => Task.CompletedTask;
    public Task DeleteTopic(string topicName) => Task.CompletedTask;
    public Task DisableSubscription(string topicName, string subscriptionName) => Task.CompletedTask;
    public Task EnableSubscription(string topicName, string subscriptionName) => Task.CompletedTask;
    public Task<bool> IsSubscriptionActive(string topicName, string subscriptionName) => Task.FromResult(true);
    public Task<SubscriptionState> GetSubscriptionState(string topicName, string subscriptionName) => Task.FromResult(SubscriptionState.Active);
    public Task DisableTopicSend(string topicName) => Task.CompletedTask;
    public Task EnableTopicSend(string topicName) => Task.CompletedTask;
    public Task<TopicSendState> GetTopicSendState(string topicName) => Task.FromResult(TopicSendState.Enabled);
    public Task UpdateForwardTo(string topicName, string subscriptionName, string forwardTo) => Task.CompletedTask;
    public Task UpdateSubscription(string topicName, string subscriptionName, EntityStatus status, string? forwardTo, bool changeForwardTo) => Task.CompletedTask;
    public Task UpdateSubscription(string topicName, string subscriptionName, EntityStatus status, string? forwardTo, bool changeForwardTo, string? userMetadata) => Task.CompletedTask;
    public Task<SubscriptionProperties?> GetSubscription(string topicName, string subscriptionName) => Task.FromResult<SubscriptionProperties?>(null);
    public IAsyncEnumerable<TopicProperties> ListTopicsAsync() => AsyncEnumerable.Empty<TopicProperties>();
    public IAsyncEnumerable<SubscriptionProperties> ListSubscriptionsAsync(string topicName) => AsyncEnumerable.Empty<SubscriptionProperties>();
    public IAsyncEnumerable<RuleProperties> ListRulesAsync(string topicName, string subscriptionName) => AsyncEnumerable.Empty<RuleProperties>();
    public IAsyncEnumerable<TopicRuntimeProperties> ListTopicRuntimePropertiesAsync() => AsyncEnumerable.Empty<TopicRuntimeProperties>();
    public IAsyncEnumerable<SubscriptionRuntimeProperties> ListSubscriptionRuntimePropertiesAsync(string topicName) => AsyncEnumerable.Empty<SubscriptionRuntimeProperties>();
}
