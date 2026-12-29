using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NimBus.Core.Diagnostics;
using NimBus.Core.CircuitBreaker;
using NimBus.Core.Events;
using NimBus.Core.Extensions;
using NimBus.Core.Messages;
using NimBus.Core.Outbox;
using NimBus.OpenTelemetry;
using NimBus.SDK.EventHandlers;
using NimBus.SDK.Hosting;
using NimBus.ServiceBus;
using Microsoft.Extensions.Hosting;
using System;
using System.Linq;

namespace NimBus.SDK.Extensions;

/// <summary>
/// Extension methods for registering NimBus publisher and subscriber with Microsoft.Extensions.DependencyInjection.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers a NimBus publisher with the DI container.
    /// Requires a <see cref="ServiceBusClient"/> to be registered in the container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="endpoint">The endpoint (topic name) to publish messages to.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddNimBusPublisher(this IServiceCollection services, string endpoint)
    {
        return services.AddNimBusPublisher(options => options.Endpoint = endpoint);
    }

    /// <summary>
    /// Registers a NimBus publisher and configures AsyncAPI enrichment for the events it publishes.
    /// The send wiring is identical to <see cref="AddNimBusPublisher(IServiceCollection, string)"/>;
    /// <paramref name="configure"/> only records documentation metadata (via a shared
    /// <see cref="AsyncApiEnrichmentRegistry"/> singleton) that the exporter surfaces.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="endpoint">The endpoint (topic name) to publish messages to.</param>
    /// <param name="configure">Configures per-event AsyncAPI enrichment.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddNimBusPublisher(
        this IServiceCollection services, string endpoint, Action<NimBusPublisherBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        // Unchanged send wiring — the fluent path is metadata-only.
        services.AddNimBusPublisher(options => options.Endpoint = endpoint);

        var registry = GetOrCreateEnrichmentRegistry(services);
        configure(new NimBusPublisherBuilder(registry));
        return services;
    }

    // Get-or-create the single shared AsyncApiEnrichmentRegistry in this container, mirroring the
    // SubscriberEndpointMarker scan pattern below, so multiple publisher registrations (and the
    // AddNimBusAsyncApiDocument bridge) all accumulate onto one instance.
    internal static AsyncApiEnrichmentRegistry GetOrCreateEnrichmentRegistry(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(AsyncApiEnrichmentRegistry)
                && descriptor.ImplementationInstance is AsyncApiEnrichmentRegistry existing)
            {
                return existing;
            }
        }

        var registry = new AsyncApiEnrichmentRegistry();
        services.AddSingleton(registry);
        return registry;
    }

    /// <summary>
    /// Registers a NimBus publisher with the DI container.
    /// Requires a <see cref="ServiceBusClient"/> to be registered in the container.
    /// </summary>
    public static IServiceCollection AddNimBusPublisher(this IServiceCollection services, Action<NimBusPublisherOptions> configure)
    {
        var options = new NimBusPublisherOptions();
        configure(options);

        if (string.IsNullOrEmpty(options.Endpoint))
            throw new ArgumentException("Endpoint must be specified.", nameof(configure));

        services.AddNimBusInstrumentation();

        // Build the publisher's sender via a private factory so a pre-existing
        // ISender registration cannot shadow it. The TryAddSingleton<ISender>
        // below preserves the public ISender resolution path for callers that
        // want it, but IPublisherClient is bound to OUR sender — not to
        // whatever ambient ISender the container happens to resolve.
        ISender BuildPublisherSender(IServiceProvider sp)
        {
            var client = sp.GetRequiredService<ServiceBusClient>();
            var outbox = sp.GetService<IOutbox>();

            var serviceBusSender = client.CreateSender(options.Endpoint);
            ISender inner = outbox is not null
                ? new OutboxSender(outbox)            // transactional outbox — write the row, dispatcher publishes later
                : new Sender(serviceBusSender);       // direct publish

            // Decorator order outermost → inner: instrumenting → outbox → transport.
            return NimBusOpenTelemetryDecorators.InstrumentSender(inner, MessagingSystem.ServiceBus);
        }

        services.TryAddSingleton<ISender>(BuildPublisherSender);
        services.TryAddSingleton<IPublisherClient>(sp => new PublisherClient(BuildPublisherSender(sp), options.Endpoint, options.CloudEvents)
        {
            // Request/reply needs the raw client to accept the reply session.
            // Set here (not a ctor param) so the ctor surface stays unchanged.
            ReplyServiceBusClient = sp.GetRequiredService<ServiceBusClient>(),
        });

        return services;
    }

    /// <summary>
    /// Registers a NimBus subscriber with the DI container.
    /// Requires a <see cref="ServiceBusClient"/> to be registered in the container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="endpoint">The endpoint (topic name) for sending responses.</param>
    /// <param name="configureBuilder">Action to configure handlers and retry policies.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddNimBusSubscriber(this IServiceCollection services, string endpoint, Action<NimBusSubscriberBuilder> configureBuilder)
    {
        return services.AddNimBusSubscriber(options => options.Endpoint = endpoint, configureBuilder);
    }

    /// <summary>
    /// Registers a NimBus subscriber with the DI container.
    /// Requires a <see cref="ServiceBusClient"/> to be registered in the container.
    /// <para>One subscriber endpoint per process — calling this twice with
    /// different endpoints throws, because <see cref="ISubscriberClient"/> is
    /// a non-keyed singleton and the second registration would silently lose
    /// its handler set. Host one endpoint per process (which matches the
    /// Aspire / Functions topology in samples/CrmErpDemo); if multi-endpoint
    /// hosting is needed, file an issue to discuss keyed-ISubscriberClient
    /// support.</para>
    /// </summary>
    public static IServiceCollection AddNimBusSubscriber(this IServiceCollection services, Action<NimBusSubscriberOptions> configure, Action<NimBusSubscriberBuilder> configureBuilder)
    {
        var options = new NimBusSubscriberOptions();
        configure(options);

        if (string.IsNullOrEmpty(options.Endpoint))
            throw new ArgumentException("Endpoint must be specified.", nameof(configure));

        // One-endpoint-per-process guard. A second call against the *same*
        // endpoint is benign (TryAdd would keep the first registration anyway);
        // a second call against a *different* endpoint silently bound the
        // second endpoint's handlers to a no-op, which is the bug.
        var isFirstSubscriberRegistration = true;
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(SubscriberEndpointMarker)
                && descriptor.ImplementationInstance is SubscriberEndpointMarker existing)
            {
                if (!string.Equals(existing.Endpoint, options.Endpoint, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"AddNimBusSubscriber was already called for endpoint '{existing.Endpoint}'. " +
                        $"Registering a second subscriber endpoint ('{options.Endpoint}') in the same container " +
                        "is not supported — ISubscriberClient is a non-keyed singleton. Host one endpoint per " +
                        "process (matches the Aspire / Functions topology in samples/CrmErpDemo) or file an issue " +
                        "to discuss keyed-ISubscriberClient support.");
                }

                isFirstSubscriberRegistration = false;
            }
        }
        var builder = new NimBusSubscriberBuilder(services);
        configureBuilder(builder);

        // UseInbox can only take effect through the ISubscriberClient factory
        // registered below, and that factory is registered with TryAddSingleton —
        // a pre-existing custom ISubscriberClient registration wins, so the inbox
        // decorator would never run on the effective client while the purge host
        // and lifecycle notifier still installed. Fail fast, before mutating the
        // collection, instead of silently skipping the deduplication the caller
        // opted into.
        if (isFirstSubscriberRegistration && builder.InboxConfiguration != null)
        {
            foreach (var descriptor in services)
            {
                if (descriptor.ServiceType == typeof(ISubscriberClient))
                {
                    throw new InvalidOperationException(
                        $"UseInbox cannot take effect because an {nameof(ISubscriberClient)} is already registered " +
                        "in this service collection: AddNimBusSubscriber registers its subscriber factory with " +
                        "TryAddSingleton, so the pre-existing registration wins and the inbox decorator would " +
                        $"never run on the effective client. Remove the custom {nameof(ISubscriberClient)} " +
                        "registration, or drop UseInbox and apply inbox deduplication inside the custom " +
                        "subscriber composition.");
                }
            }
        }

        if (isFirstSubscriberRegistration && builder.CircuitBreakerConfiguration != null)
        {
            foreach (var descriptor in services)
            {
                if (descriptor.ServiceType == typeof(ISubscriberClient))
                {
                    throw new InvalidOperationException(
                        $"WithCircuitBreaker cannot take effect because an {nameof(ISubscriberClient)} is already " +
                        "registered: the NimBus subscriber factory uses TryAddSingleton, so the custom registration " +
                        "wins and handler outcomes would never reach the circuit recorder. Remove the custom " +
                        $"{nameof(ISubscriberClient)} registration, or drop WithCircuitBreaker and integrate " +
                        "IEndpointCircuitBreaker into the custom subscriber composition.");
                }
            }
        }

        // Same-endpoint re-registration is benign for handlers (TryAdd keeps
        // the first composition), but a breaker configured only on a later
        // call would be validated and then silently discarded — the operator
        // would believe protection is active while nothing ever pauses.
        if (!isFirstSubscriberRegistration && builder.CircuitBreakerConfiguration != null)
        {
            throw new InvalidOperationException(
                "WithCircuitBreaker must be configured on the first AddNimBusSubscriber call for endpoint " +
                $"'{options.Endpoint}': a later same-endpoint registration reuses the already-composed " +
                "subscriber, so this call's circuit-breaker configuration would be silently discarded. " +
                "Move WithCircuitBreaker to the first registration.");
        }

        if (isFirstSubscriberRegistration)
            services.AddSingleton(new SubscriberEndpointMarker(options.Endpoint, options));

        // Match the publisher path — consumer-side spans + meters depend on
        // the same OTel ActivitySource/Meter registrations.
        services.AddNimBusInstrumentation();

        // Request handlers reply through this dispatcher, via this endpoint's own topic
        // (each reply names the endpoint that took the request; this is the fallback). TryAdd
        // so tests and custom hosts can substitute an in-memory implementation.
        services.TryAddSingleton<IReplyDispatcher>(sp =>
            new ReplyDispatcher(sp.GetRequiredService<ServiceBusClient>(), options.Endpoint));

        if (isFirstSubscriberRegistration)
        {
            InboxRegistration.AddServices(services, options.Endpoint, builder.InboxConfiguration);
            RegisterCircuitBreaker(services, options.Endpoint, builder.CircuitBreakerConfiguration);

            // The registration-time guard above only sees a custom ISubscriberClient added
            // BEFORE this call. One added afterwards wins DI's last-registration rule and
            // would silently bypass the inbox decorator, so startup validates that the
            // effective client is the instance the NimBus factory composed.
            if (builder.InboxConfiguration != null)
            {
                services.AddSingleton<InboxSubscriberComposition>();
                services.AddSingleton<IHostedService>(sp =>
                    new InboxSubscriberStartupValidator(
                        sp,
                        sp.GetRequiredService<InboxSubscriberComposition>()));
            }
        }

        // The deferred replay path is part of the subscriber contract: any session-enabled
        // endpoint may park messages on the Deferred subscription and needs this processor
        // to drain them. Register a default so adapters don't have to repeat the wiring.
        // TryAddSingleton preserves the ability to override (e.g., a custom subscription name).
        // The trigger-side BackgroundService is *not* auto-registered — see
        // AddNimBusDeferredProcessorHostedService for the explicit opt-in.
        // The logger carries the Error written when a drain gives up on a session another
        // receiver kept locked; it reaches both the Worker host and Functions triggers.
        services.TryAddSingleton<IDeferredMessageProcessor>(sp =>
            new DeferredMessageProcessor(
                sp.GetRequiredService<ServiceBusClient>(),
                deferredSubscriptionName: null,
                sp.GetService<ILoggerFactory>()?.CreateLogger<DeferredMessageProcessor>()));

        services.TryAddSingleton<ISubscriberClient>(sp =>
        {
            var client = sp.GetRequiredService<ServiceBusClient>();

            // Handler Reply/Send calls flow through ResponseService → this
            // sender. Decorate with InstrumentSender so those outbound
            // messages emit the same publish span as IPublisherClient sends.
            // (Outbox decoration is intentionally NOT applied here —
            // handler-side replies are correlated, not transactional with
            // a local DB write; reach for IPublisherClient when transactional
            // semantics are needed.)
            // A transient broker failure while sending a response abandons the delivery for
            // redelivery instead of dead-lettering it (the handler may already have committed).
            var serviceBusSender = client.CreateSender(options.Endpoint);
            ISender sender = ServiceBusTransientFailures.ClassifyTransientFailures(
                NimBusOpenTelemetryDecorators.InstrumentSender(
                    new Sender(serviceBusSender), MessagingSystem.ServiceBus));
            var responseService = new ResponseService(sender,
                new ResponseServiceOptions { IncludeStackTrace = options.IncludeStackTraceInErrorResponses });
            var eventHandlerProvider = new EventHandlerProvider(
                sp.GetRequiredService<IServiceScopeFactory>());

            // Register all handlers via DI
            foreach (var registration in builder.HandlerRegistrations)
            {
                registration.Register(sp, eventHandlerProvider);
            }

            // Opt-in CloudEvents consume: build the transport read options and, when
            // enabled, wrap the handler provider in the validating decorator so an
            // invalid or unknown-type CloudEvent dead-letters with a clear reason.
            var cloudEventReadOptions = options.CloudEvents?.ToReadOptions();
            // The routing-key check sits next to the handlers, inside the
            // CloudEvents and inbox decorators, so only a message that would run is checked.
            var routedHandler = RoutingKeyGuardContextHandler.Decorate(eventHandlerProvider, builder, sp, options.Endpoint);
            Core.Messages.IEventContextHandler contextHandler = cloudEventReadOptions != null
                ? new CloudEventValidatingContextHandler(routedHandler)
                : routedHandler;
            contextHandler = InboxRegistration.Decorate(
                sp,
                contextHandler,
                builder.InboxConfiguration,
                options.Endpoint);

            // Build retry policy provider
            IRetryPolicyProvider? retryPolicyProvider = null;
            if (builder.RetryPolicyConfigurator != null)
            {
                var provider = new DefaultRetryPolicyProvider();
                builder.RetryPolicyConfigurator(provider);
                retryPolicyProvider = provider;
            }
            else
            {
                retryPolicyProvider = sp.GetService<IRetryPolicyProvider>();
            }

            // Resolve pipeline, lifecycle notifier, and failure classifier.
            var pipeline = sp.GetService<MessagePipeline>();
            var lifecycleNotifier = sp.GetService<MessageLifecycleNotifier>();
            var failureDispositionClassifier = sp.GetService<IFailureDispositionClassifier>();

            var logger = sp.GetService<ILogger<StrictMessageHandler>>()
                ?? (Microsoft.Extensions.Logging.ILogger)NullLogger.Instance;

            // Build StrictMessageHandler with every resolved dependency. All of
            // retryPolicyProvider, pipeline, lifecycleNotifier and the classifier are
            // optional, so a single unconditional construction never drops a registered
            // classifier when no pipeline/lifecycle notifier exists.
            IMessageHandler strictMessageHandler = new StrictMessageHandler(
                contextHandler, responseService, logger,
                retryPolicyProvider, pipeline, lifecycleNotifier,
                failureDispositionClassifier,
                InboxRegistration.CreateDuplicateDetector(sp, builder.InboxConfiguration, options.Endpoint));

            var serviceBusAdapter = new ServiceBusAdapter(strictMessageHandler, client, options.EntityPath, cloudEventReadOptions);
            var subscriberClient = new SubscriberClient(serviceBusAdapter, eventHandlerProvider);
            if (builder.InboxConfiguration != null)
            {
                // Startup validation compares the effective ISubscriberClient against this
                // exact instance to prove the inbox-decorated composition is the one in use.
                sp.GetRequiredService<InboxSubscriberComposition>().ComposedClient = subscriberClient;
            }
            if (builder.CircuitBreakerConfiguration != null)
            {
                sp.GetRequiredService<CircuitBreakerSubscriberComposition>().ComposedClient = subscriberClient;
            }

            return subscriberClient;
        });

        // Handler code in the subscriber process commonly settles its own
        // pending handoffs (e.g. polling a status endpoint inside a hosted
        // service that runs alongside the handler). Auto-registering the
        // handoff client here means adapter authors get IHandoffClient for
        // free with no extra DI line.
        RegisterHandoffClient(services, options.Endpoint);

        return services;
    }

    /// <summary>
    /// Registers a NimBus receiver as a hosted service that listens to a Service Bus topic/subscription
    /// using a <see cref="Azure.Messaging.ServiceBus.ServiceBusSessionProcessor"/>.
    /// Requires <see cref="AddNimBusSubscriber(IServiceCollection, string, Action{NimBusSubscriberBuilder})"/> to be called first to register the message handler pipeline.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Action to configure the receiver options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddNimBusReceiver(this IServiceCollection services, Action<NimBusReceiverOptions> configure)
    {
        var options = new NimBusReceiverOptions();
        configure(options);

        if (string.IsNullOrEmpty(options.TopicName))
            throw new ArgumentException("TopicName must be specified.", nameof(configure));
        if (string.IsNullOrEmpty(options.SubscriptionName))
            throw new ArgumentException("SubscriptionName must be specified.", nameof(configure));
        options.ExternalIngress?.Validate();

        // NOT AddHostedService: that registers via TryAddEnumerable keyed on the
        // implementation type, so a SECOND AddNimBusReceiver call (e.g. one endpoint
        // draining an extra ingress topic such as CrmErpDemo's PartnerInbound) would
        // be silently dropped. Each call must yield its own hosted receiver.
        services.AddSingleton<IHostedService>(sp =>
        {
            var client = sp.GetRequiredService<ServiceBusClient>();
            var subscriber = sp.GetRequiredService<ISubscriberClient>();
            var logger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<NimBusReceiverHostedService>>();
            var circuitBreaker = sp.GetService<IEndpointCircuitBreaker>();

            // The subscriber this receiver feeds: its CloudEvents options let the external-ingress
            // guard read a message as the pipeline will, and its endpoint tells the receiver
            // whether it reads the endpoint's own topic.
            var subscriberRegistration = sp.GetService<SubscriberEndpointMarker>();

            return new NimBusReceiverHostedService(
                client,
                subscriber,
                options,
                logger,
                circuitBreaker,
                subscriberRegistration?.Options.CloudEvents?.ToReadOptions(),
                subscriberRegistration?.Endpoint);
        });

        return services;
    }

    private static void RegisterCircuitBreaker(
        IServiceCollection services,
        string endpoint,
        CircuitBreakerOptions? options)
    {
        if (options is null)
            return;

        RegisterCircuitBreakerCore(services, endpoint, options);
        services.AddSingleton<CircuitBreakerSubscriberComposition>();
        services.AddSingleton<IHostedService>(serviceProvider =>
            new CircuitBreakerSubscriberStartupValidator(
                serviceProvider,
                serviceProvider.GetRequiredService<CircuitBreakerSubscriberComposition>()));
    }

    /// <summary>
    /// Shared circuit-breaker composition (options, breaker, recorder, pipeline
    /// infrastructure, lifecycle pump) used by both the Service Bus subscriber and
    /// the in-memory test transport — the latter must honor WithCircuitBreaker
    /// rather than silently discarding it, so tests exercise the same middleware
    /// composition as production. The ISubscriberClient startup validator stays
    /// SDK-only: the test transport composes IMessageHandler directly.
    /// </summary>
    internal static void RegisterCircuitBreakerCore(
        IServiceCollection services,
        string endpoint,
        CircuitBreakerOptions? options)
    {
        if (options is null)
            return;

        services.TryAddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IEndpointCircuitBreaker>(serviceProvider =>
            new EndpointCircuitBreaker(
                endpoint,
                serviceProvider.GetRequiredService<CircuitBreakerOptions>(),
                serviceProvider.GetRequiredService<TimeProvider>(),
                serviceProvider.GetService<ILogger<EndpointCircuitBreaker>>()));
        services.TryAddSingleton<CircuitBreakerRecorderBehavior>();

        // Circuit breaking is a subscriber opt-in and must not require a separate
        // AddNimBus call. Existing AddNimBus registrations win; otherwise install
        // the minimal empty registry/pipeline/notifier infrastructure.
        services.TryAddSingleton(new PipelineBehaviorRegistry([]));
        services.TryAddSingleton<MessagePipeline>();
        services.TryAddSingleton<MessageLifecycleNotifier>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, CircuitBreakerLifecycleHostedService>());
    }

    /// <summary>
    /// Registers the outbox background dispatcher as a hosted service.
    /// Call this after registering an IOutbox implementation.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="pollingInterval">How often to poll for pending messages. Default: 1 second.</param>
    /// <param name="batchSize">Maximum messages to dispatch per poll. Default: 100.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddNimBusOutboxDispatcher(this IServiceCollection services, TimeSpan? pollingInterval = null, int batchSize = 100)
    {
        services.AddHostedService(sp =>
        {
            var outbox = sp.GetRequiredService<IOutbox>();
            var client = sp.GetRequiredService<ServiceBusClient>();

            // The dispatcher needs a real sender (not OutboxSender) to actually send to Service Bus
            // We need to know the endpoint. For now, get it from the publisher options or require explicit config.
            // The endpoint is captured via the publisher registration.
            var sender = sp.GetService<OutboxDispatcherSender>();
            if (sender == null)
                throw new InvalidOperationException(
                    "OutboxDispatcherSender is not registered. AddNimBusPublisher does NOT register it — " +
                    "register it yourself as a singleton bound to your outbound endpoint before AddNimBusOutboxDispatcher, e.g. " +
                    "services.AddSingleton(sp => new OutboxDispatcherSender(sp.GetRequiredService<ServiceBusClient>().CreateSender(\"YourEndpoint\"))).");

            var dispatcherOptions = new OutboxDispatcherOptions();
            foreach (var configuration in sp.GetServices<OutboxDispatcherConfiguration>())
            {
                configuration.Configure(dispatcherOptions);
            }

            var dispatcherLogger = sp.GetService<ILogger<OutboxDispatcher>>();
            var hostedLogger = sp.GetService<ILogger<OutboxDispatcherHostedService>>();
            // The constructor validates the options.
            var dispatcher = new OutboxDispatcher(outbox, sender, dispatcherOptions, dispatcherLogger);
            return new OutboxDispatcherHostedService(dispatcher, pollingInterval ?? TimeSpan.FromSeconds(1), batchSize, hostedLogger);
        });

        return services;
    }

    /// <summary>
    /// Configures the retry, parking and claiming settings of the dispatcher that
    /// <see cref="AddNimBusOutboxDispatcher"/> registers. Calls accumulate in registration order
    /// and may come before or after <see cref="AddNimBusOutboxDispatcher"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Retry backoff, parking and leases apply when the outbox implements
    /// <see cref="IOutboxClaiming"/> (the SQL Server outbox does); then several replicas may run
    /// the dispatcher against one outbox. Other outboxes support a single dispatcher instance.
    /// The settings are validated when the dispatcher is created, at host start.
    /// </para>
    /// <para>
    /// This is a separate method rather than an <c>AddNimBusOutboxDispatcher</c> overload so the
    /// existing call <c>AddNimBusOutboxDispatcher(null)</c> keeps binding to the polling-interval
    /// overload.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the <see cref="OutboxDispatcherOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection ConfigureNimBusOutboxDispatcher(
        this IServiceCollection services,
        Action<OutboxDispatcherOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddSingleton(new OutboxDispatcherConfiguration(configure));
        return services;
    }

    private sealed record OutboxDispatcherConfiguration(Action<OutboxDispatcherOptions> Configure);

    /// <summary>
    /// Opt-in registration of <see cref="OutboxCleanupHostedService"/> to periodically purge
    /// dispatched rows from the default singleton outbox through <see cref="IOutboxCleanup"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Resolves <see cref="IOutboxCleanup"/> from the container, or falls back to
    /// <see cref="IOutbox"/> when it implements <see cref="IOutboxCleanup"/>. Registration order
    /// relative to the outbox does not matter; if no compatible outbox is registered, host
    /// startup fails with an <see cref="InvalidOperationException"/>.
    /// </para>
    /// <para>
    /// Idempotent: calling this default overload more than once registers a single hosted
    /// service. Hosts that run more than one outbox should use
    /// <see cref="AddNimBusOutboxCleanup(IServiceCollection, Func{IServiceProvider, IOutboxCleanup}, Action{OutboxCleanupOptions}?)"/>
    /// so each outbox gets its own cleanup hosted service.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional callback to configure <see cref="OutboxCleanupOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddNimBusOutboxCleanup(
        this IServiceCollection services,
        Action<OutboxCleanupOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new OutboxCleanupOptions();
        configure?.Invoke(options);
        options.Validate();
        var captured = options.Clone();

        if (services.Any(descriptor => descriptor.ServiceType == typeof(DefaultOutboxCleanupMarker)))
            return services;

        services.AddSingleton<DefaultOutboxCleanupMarker>();
        services.TryAddSingleton(TimeProvider.System);
        // NOT AddHostedService: TryAddEnumerable keys on implementation type and would drop
        // additional OutboxCleanupHostedService instances registered via the factory overload.
        services.AddSingleton<IHostedService>(sp =>
            new OutboxCleanupHostedService(
                ResolveDefaultOutboxCleanup(sp),
                captured,
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<ILogger<OutboxCleanupHostedService>>()));

        return services;
    }

    /// <summary>
    /// Opt-in registration of <see cref="OutboxCleanupHostedService"/> for a specific
    /// <see cref="IOutboxCleanup"/> instance resolved by <paramref name="cleanupFactory"/>.
    /// </summary>
    /// <remarks>
    /// Each call registers its own <see cref="OutboxCleanupHostedService"/> with its own captured
    /// <see cref="OutboxCleanupOptions"/>, so a host with multiple outboxes (for example keyed
    /// registrations or separate databases) can purge each one independently.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="cleanupFactory">Resolves the <see cref="IOutboxCleanup"/> instance for this cleanup loop.</param>
    /// <param name="configure">Optional callback to configure <see cref="OutboxCleanupOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddNimBusOutboxCleanup(
        this IServiceCollection services,
        Func<IServiceProvider, IOutboxCleanup> cleanupFactory,
        Action<OutboxCleanupOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(cleanupFactory);

        var options = new OutboxCleanupOptions();
        configure?.Invoke(options);
        options.Validate();
        var captured = options.Clone();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IHostedService>(sp =>
        {
            var cleanup = cleanupFactory(sp)
                ?? throw new InvalidOperationException(
                    "The cleanupFactory passed to AddNimBusOutboxCleanup returned null.");
            return new OutboxCleanupHostedService(
                cleanup,
                captured,
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<ILogger<OutboxCleanupHostedService>>());
        });

        return services;
    }

    private static IOutboxCleanup ResolveDefaultOutboxCleanup(IServiceProvider serviceProvider)
    {
        var cleanup = serviceProvider.GetService<IOutboxCleanup>();
        if (cleanup is not null)
            return cleanup;

        var outbox = serviceProvider.GetService<IOutbox>();
        if (outbox is IOutboxCleanup outboxCleanup)
            return outboxCleanup;

        if (outbox is not null)
        {
            throw new InvalidOperationException(
                $"The registered {nameof(IOutbox)} ('{outbox.GetType().FullName}') does not implement " +
                $"{nameof(IOutboxCleanup)}, and no {nameof(IOutboxCleanup)} is registered. Implement " +
                $"{nameof(IOutboxCleanup)}, register one explicitly, or remove AddNimBusOutboxCleanup().");
        }

        throw new InvalidOperationException(
            $"No {nameof(IOutboxCleanup)} (or {nameof(IOutbox)} implementing {nameof(IOutboxCleanup)}) is registered. " +
            "Register an outbox such as AddNimBusSqlServerOutbox(...) before host startup, or use the " +
            "cleanupFactory overload of AddNimBusOutboxCleanup().");
    }

    private sealed class DefaultOutboxCleanupMarker;

    /// <summary>
    /// Registers the Worker-side deferred-processor host as an
    /// <see cref="IHostedService"/>. The host listens on the non-session
    /// <paramref name="subscriptionName"/> subscription of
    /// <paramref name="endpoint"/>'s topic, and on each trigger message
    /// drives <see cref="IDeferredMessageProcessor"/> to drain the matching
    /// session on the <c>Deferred</c> parking subscription.
    ///
    /// <para>Call this from Worker / BackgroundService hosts that own the
    /// deferred-processor trigger themselves. Azure Functions hosts that
    /// own the trigger via a <c>[ServiceBusTrigger]</c> function class
    /// should NOT call this — their function class is the trigger; the
    /// shared body lives in
    /// <see cref="NimBus.SDK.Hosting.DeferredMessageDispatcher.ProcessAsync"/>.</para>
    ///
    /// <para>Requires <see cref="AddNimBusSubscriber(IServiceCollection, string, Action{NimBusSubscriberBuilder})"/>
    /// to have been called first so <see cref="IDeferredMessageProcessor"/>
    /// is registered. The two methods are order-independent — DI resolution
    /// happens at host start.</para>
    ///
    /// <para>Idempotent: registered via
    /// <c>TryAddEnumerable(ServiceDescriptor.Singleton&lt;IHostedService, DeferredMessageProcessorHostedService&gt;())</c>,
    /// so repeated calls don't stack duplicate BackgroundServices.</para>
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="endpoint">The endpoint (topic name) whose deferred parking subscription is drained when the trigger fires.</param>
    /// <param name="subscriptionName">Name of the non-session trigger subscription. Default <c>"deferredprocessor"</c>.</param>
    /// <param name="maxConcurrentCalls">
    /// Concurrent trigger deliveries the processor handles. Default 1.
    /// <b>WARNING:</b> the trigger subscription is non-session, so 1 is the
    /// only ordering mechanism — raise this only when deferred triggers may
    /// replay out of order for this endpoint.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddNimBusDeferredProcessorHostedService(
        this IServiceCollection services,
        string endpoint,
        string subscriptionName = "deferredprocessor",
        int maxConcurrentCalls = 1)
    {
        if (string.IsNullOrEmpty(endpoint))
            throw new ArgumentException("Endpoint must be specified.", nameof(endpoint));
        if (string.IsNullOrEmpty(subscriptionName))
            throw new ArgumentException("Subscription name must be specified.", nameof(subscriptionName));
        if (maxConcurrentCalls < 1)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentCalls), maxConcurrentCalls, "MaxConcurrentCalls must be at least 1.");

        services.TryAddSingleton(new DeferredMessageProcessorHostedServiceOptions(
            TopicName: endpoint,
            SubscriptionName: subscriptionName,
            MaxConcurrentCalls: maxConcurrentCalls));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DeferredMessageProcessorHostedService>());
        return services;
    }

    /// <summary>
    /// Registers an <see cref="IHandoffClient"/> bound to <paramref name="endpoint"/>
    /// for processes that settle pending handoffs without hosting a subscriber
    /// themselves (e.g. the CrmErpDemo's <c>Erp.Api</c> background worker).
    /// Requires a <see cref="ServiceBusClient"/> to already be registered.
    ///
    /// <para>Safe to call multiple times with different endpoints — each call
    /// adds a <em>keyed</em> registration accessible via
    /// <c>IServiceProvider.GetRequiredKeyedService&lt;IHandoffClient&gt;(endpoint)</c>.
    /// The non-keyed <see cref="IHandoffClient"/> singleton resolves to the
    /// <em>first</em> registered endpoint; multi-endpoint processes should
    /// use the keyed lookup to avoid routing a settlement message to the
    /// wrong topic.</para>
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="endpoint">The subscriber endpoint whose pending-handoff rows this client settles.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddNimBusHandoffClient(this IServiceCollection services, string endpoint)
    {
        if (string.IsNullOrEmpty(endpoint))
            throw new ArgumentException("Endpoint must be specified.", nameof(endpoint));

        RegisterHandoffClient(services, endpoint);
        return services;
    }

    /// <summary>
    /// Registers <see cref="IHandoffClientFactory"/> for processes that settle
    /// handoffs on endpoints resolved at runtime (route parameters, agent
    /// zones) rather than known at registration time. Requires a
    /// <see cref="ServiceBusClient"/> in the container. Idempotent.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddNimBusHandoffClientFactory(this IServiceCollection services)
    {
        services.TryAddSingleton<IHandoffClientFactory>(sp => new HandoffClientFactory(
            sp.GetRequiredService<ServiceBusClient>(),
            sp.GetService<ILoggerFactory>()));
        return services;
    }

    // Shared registration helper called by both AddNimBusHandoffClient (the
    // explicit settle-only entry point) and AddNimBusSubscriber (the implicit
    // "subscriber process can settle its own handoffs" path).
    //
    // Each endpoint registers a keyed IHandoffClient so multi-endpoint
    // processes (a single host that subscribes to or settles handoffs for
    // multiple topics) can coexist without silently routing one endpoint's
    // settlement messages to another. Adapter code in those processes
    // resolves via `sp.GetRequiredKeyedService<IHandoffClient>(endpoint)`.
    //
    // For the common single-endpoint case, the first registration also
    // wires a non-keyed IHandoffClient that just forwards to its keyed
    // sibling — so handler code can keep injecting plain `IHandoffClient`
    // without ceremony. Subsequent calls to RegisterHandoffClient leave the
    // non-keyed binding pointing at the first endpoint; multi-endpoint
    // processes are expected to use the keyed lookup.
    //
    // The handoff client publishes to the subscriber endpoint's topic, so it
    // builds its own ISender — independent of any publisher-side ISender
    // registered for an outbound endpoint. The sender is wrapped with the
    // OpenTelemetry decorator so settlement control messages emit the same
    // publish spans as any other NimBus send.
    private static void RegisterHandoffClient(IServiceCollection services, string endpoint)
    {
        // Keyed registration — one slot per endpoint. AddKeyedSingleton is
        // additive (unlike TryAddKeyedSingleton, which we don't want here):
        // re-registering the same endpoint is benign; different endpoints
        // each get their own binding.
        services.AddKeyedSingleton<IHandoffClient>(endpoint, (sp, _) =>
        {
            var client = sp.GetRequiredService<ServiceBusClient>();
            var serviceBusSender = client.CreateSender(endpoint);
            ISender innerSender = NimBusOpenTelemetryDecorators.InstrumentSender(
                new Sender(serviceBusSender), MessagingSystem.ServiceBus);
            return new HandoffClient(
                innerSender,
                new HandoffClientOptions { Endpoint = endpoint },
                sp.GetService<ILogger<HandoffClient>>());
        });

        // Single-endpoint convenience binding — TryAddSingleton means the
        // first registered endpoint wins. Multi-endpoint processes must use
        // the keyed lookup; the singular IHandoffClient remains useful for
        // the (much more common) one-endpoint-per-process case.
        services.TryAddSingleton<IHandoffClient>(sp =>
            sp.GetRequiredKeyedService<IHandoffClient>(endpoint));
    }

    // Marker singleton recorded by AddNimBusSubscriber so a second call
    // against a different endpoint can fail with a clear error instead of
    // silently keeping the first registration's handlers.
    private sealed class SubscriberEndpointMarker
    {
        public SubscriberEndpointMarker(string endpoint, NimBusSubscriberOptions options)
        {
            Endpoint = endpoint;
            Options = options;
        }

        public string Endpoint { get; }

        // The options the subscriber factory composes from, so a receiver can read the same
        // CloudEvents consume settings.
        public NimBusSubscriberOptions Options { get; }
    }
}
