using System.Collections.Concurrent;
using Azure.Core;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using CrmErpDemo.Contracts.LoadTest;
using CrmErpDemo.LoadTest.Targets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NimBus.Core.Extensions;
using NimBus.SDK;
using NimBus.SDK.EventHandlers;
using NimBus.SDK.Extensions;

namespace CrmErpDemo.LoadTest.Pipeline;

/// <summary>
/// The two ends of the <c>pipeline</c> path: a publisher on <see cref="LoadSourceEndpoint"/> and a
/// sink that handles what arrives on <see cref="LoadSinkEndpoint"/>. Tests substitute a stand-in.
/// </summary>
internal interface IPipelineTransport : IAsyncDisposable
{
    /// <summary>Starts the sink. <paramref name="handle"/> runs for every message it receives.</summary>
    Task StartAsync(PipelineOptions options, Func<LoadTestMessage, CancellationToken, Task> handle, CancellationToken cancellationToken);

    /// <summary>Publishes one message and returns when the broker has accepted it.</summary>
    Task PublishAsync(LoadTestMessage message, string messageId, CancellationToken cancellationToken);

    /// <summary>Warnings and errors the sink's host logged, most frequent first, for the report.</summary>
    IReadOnlyList<string> Problems { get; }
}

/// <summary>
/// The real transport: the SDK's publisher, and the SDK's subscriber and receiver in a host inside
/// the tool, registered the way an adapter registers them. Publisher and sink use separate
/// <see cref="ServiceBusClient"/>s, so they do not share an AMQP connection.
/// </summary>
internal sealed class ServiceBusPipelineTransport(TargetProfile profile, TokenCredential? credential = null) : IPipelineTransport
{
    /// <summary>The OAuth scope Azure Service Bus clients request from Entra ID.</summary>
    internal const string ServiceBusScope = "https://servicebus.azure.net/.default";

    private readonly ProblemLog _problems = new();
    private CachingTokenCredential? _credential;
    private ServiceBusClient? _publishClient;
    private ServiceBusClient? _sinkClient;
    private IPublisherClient? _publisher;
    private IHost? _sink;

    /// <inheritdoc />
    public IReadOnlyList<string> Problems => _problems.Summary();

    /// <inheritdoc />
    public async Task StartAsync(PipelineOptions options, Func<LoadTestMessage, CancellationToken, Task> handle, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        await WarmUpCredentialAsync(cancellationToken);
        _publishClient = CreateClient();
        _sinkClient = CreateClient();
        _publisher = await PublisherClient.CreateAsync(_publishClient, LoadSourceEndpoint.EndpointId, cancellationToken);

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddProvider(_problems);
        builder.Services.AddSingleton(_sinkClient);
        builder.Services.AddSingleton(new SinkCallback(handle));
        // No pipeline behaviours: the sink measures the SDK's own path, and a logging behaviour
        // would add a console write to every message.
        builder.Services.AddNimBus();
        builder.Services.AddNimBusSubscriber(LoadSinkEndpoint.EndpointId, subscriber => subscriber.AddHandler<LoadTestMessage, SinkHandler>());
        builder.Services.AddNimBusReceiver(receiver =>
        {
            receiver.TopicName = LoadSinkEndpoint.EndpointId;
            receiver.SubscriptionName = LoadSinkEndpoint.EndpointId;
            receiver.MaxConcurrentSessions = options.SinkSessions;
            receiver.PrefetchCount = options.SinkPrefetch;
            receiver.SessionIdleTimeout = options.SinkIdle;
        });
        _sink = builder.Build();
        await _sink.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task PublishAsync(LoadTestMessage message, string messageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var publisher = _publisher ?? throw new InvalidOperationException("The transport has not been started.");
        return publisher.Publish(message, message.SessionKey, messageId, messageId, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_sink is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await _sink.StopAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                // The receiver did not stop in time; disposing the clients below closes its links.
            }

            _sink.Dispose();
        }

        if (_publishClient is not null) await _publishClient.DisposeAsync();
        if (_sinkClient is not null) await _sinkClient.DisposeAsync();
        _credential?.Dispose();
        _problems.Dispose();
    }

    /// <summary>
    /// Acquires the first Entra ID token before sending starts, so <see cref="DefaultAzureCredential"/>
    /// finishes probing credential sources outside the run's latency clock and both clients share the token.
    /// </summary>
    internal async Task WarmUpCredentialAsync(CancellationToken cancellationToken)
    {
        if (profile.ServiceBusConnectionString is { Length: > 0 }) return;
        _credential = new CachingTokenCredential(credential ?? new DefaultAzureCredential());
        await _credential.GetTokenAsync(new TokenRequestContext([ServiceBusScope]), cancellationToken);
    }

    private ServiceBusClient CreateClient() =>
        profile.ServiceBusConnectionString is { Length: > 0 } connectionString
            ? new ServiceBusClient(connectionString, profile.ClientOptions())
            : new ServiceBusClient(profile.ServiceBusNamespace, (TokenCredential?)_credential ?? credential ?? new DefaultAzureCredential(), profile.ClientOptions());

    /// <summary>The run's handler, handed to <see cref="SinkHandler"/> through the sink's container.</summary>
    internal sealed record SinkCallback(Func<LoadTestMessage, CancellationToken, Task> Handle);

    /// <summary>The sink's handler: an SDK event handler that passes each message to the run.</summary>
    internal sealed class SinkHandler(SinkCallback callback) : IEventHandler<LoadTestMessage>
    {
        /// <inheritdoc />
        public Task Handle(LoadTestMessage message, IEventHandlerContext context, CancellationToken cancellationToken = default) =>
            callback.Handle(message, cancellationToken);
    }
}

/// <summary>
/// Caches an Entra ID token until shortly before it expires so a warmed credential serves both
/// Service Bus clients immediately while still refreshing transparently during long soak runs.
/// </summary>
internal sealed class CachingTokenCredential(
    TokenCredential inner,
    Func<DateTimeOffset>? utcNow = null,
    TimeSpan? refreshWindow = null) : TokenCredential, IDisposable
{
    private static readonly TimeSpan DefaultRefreshWindow = TimeSpan.FromMinutes(5);
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    private readonly TimeSpan _refreshWindow = refreshWindow ?? DefaultRefreshWindow;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CachedToken? _cached;

    /// <inheritdoc />
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        if (TryGetCached(out var token)) return token;
        _gate.Wait(cancellationToken);
        try
        {
            if (TryGetCached(out token)) return token;
            token = inner.GetToken(requestContext, cancellationToken);
            Volatile.Write(ref _cached, new CachedToken(token));
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        if (TryGetCached(out var token)) return token;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetCached(out token)) return token;
            token = await inner.GetTokenAsync(requestContext, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _cached, new CachedToken(token));
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    private bool TryGetCached(out AccessToken token)
    {
        if (Volatile.Read(ref _cached) is { } cached && cached.Value.ExpiresOn - _utcNow() > _refreshWindow)
        {
            token = cached.Value;
            return true;
        }

        token = default;
        return false;
    }

    private sealed record CachedToken(AccessToken Value);
}

/// <summary>
/// Counts what the sink's host logs at Warning or above, by category, message template and
/// exception, so a run whose receiver struggled says so in its report instead of scrolling the console.
/// </summary>
internal sealed class ProblemLog : ILoggerProvider
{
    private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new Counter(this, categoryName);

    /// <summary>The five most frequent problems, each with how often it was logged.</summary>
    public List<string> Summary() => _counts
        .OrderByDescending(pair => pair.Value)
        .Take(5)
        .Select(pair => $"{pair.Key} ({pair.Value}×)")
        .ToList();

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private sealed class Counter(ProblemLog owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            // Counted by the message's template, not its text: the text carries message ids, and
            // a hundred failures of one kind must read as one line with a count of a hundred.
            var text = state is IEnumerable<KeyValuePair<string, object?>> values &&
                values.FirstOrDefault(pair => pair.Key == "{OriginalFormat}").Value is string template
                ? template
                : formatter(state, exception);
            if (text.Length > 160) text = text[..160] + "…";
            var cause = exception is null ? "" : $" [{exception.GetType().Name}: {FirstLine(exception.Message)}]";
            var name = category[(category.LastIndexOf('.') + 1)..];
            owner._counts.AddOrUpdate($"{logLevel} from {name}: {text}{cause}", 1, (_, count) => count + 1);
        }

        private static string FirstLine(string message)
        {
            var end = message.AsSpan().IndexOfAny('\r', '\n');
            var line = end < 0 ? message : message[..end];
            return line.Length > 200 ? line[..200] + "…" : line;
        }
    }
}
