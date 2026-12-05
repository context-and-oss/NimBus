using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NimBus.Core.Events;
using NimBus.Core.Extensions;
using NimBus.Core.Inbox;
using NimBus.Core.Messages;
using NimBus.SDK;
using NimBus.SDK.EventHandlers;

namespace NimBus.EndToEnd.Tests.Infrastructure;

/// <summary>
/// Wires up the full NimBus publish-subscribe pipeline in memory.
/// Publisher → InMemoryBus → StrictMessageHandler → EventHandlerProvider → IEventHandler{T}
/// </summary>
internal sealed class EndToEndFixture
{
    private readonly InMemoryBus _publishBus;
    private readonly InMemoryBus _responseBus;
    private readonly EventHandlerProvider _eventHandlerProvider;
    private readonly IMessageHandler _messageHandler;

    public PublisherClient Publisher { get; }

    /// <summary>Messages published by the publisher.</summary>
    public InMemoryBus PublishBus => _publishBus;

    /// <summary>Response messages sent by StrictMessageHandler (resolution, error, etc.).</summary>
    public InMemoryBus ResponseBus => _responseBus;

    internal IMessageHandler MessageHandler => _messageHandler;

    public EndToEndFixture()
    {
        _publishBus = new InMemoryBus();
        _responseBus = new InMemoryBus();

        Publisher = new PublisherClient(_publishBus);

        _eventHandlerProvider = new EventHandlerProvider();
        var responseService = new ResponseService(_responseBus);

        _messageHandler = new StrictMessageHandler(
            _eventHandlerProvider,
            responseService,
            NullLogger.Instance);
    }

    public EndToEndFixture(IRetryPolicyProvider retryPolicyProvider)
    {
        _publishBus = new InMemoryBus();
        _responseBus = new InMemoryBus();

        Publisher = new PublisherClient(_publishBus);

        _eventHandlerProvider = new EventHandlerProvider();
        var responseService = new ResponseService(_responseBus);

        _messageHandler = new StrictMessageHandler(
            _eventHandlerProvider,
            responseService,
            NullLogger.Instance,
            retryPolicyProvider);
    }

    public EndToEndFixture(IFailureDispositionClassifier classifier, IRetryPolicyProvider? retryPolicyProvider = null)
    {
        _publishBus = new InMemoryBus();
        _responseBus = new InMemoryBus();

        Publisher = new PublisherClient(_publishBus);

        _eventHandlerProvider = new EventHandlerProvider();
        var responseService = new ResponseService(_responseBus);

        _messageHandler = new StrictMessageHandler(
            _eventHandlerProvider,
            responseService,
            NullLogger.Instance,
            retryPolicyProvider,
            pipeline: null,
            lifecycleNotifier: null,
            failureDispositionClassifier: classifier);
    }

    /// <summary>
    /// Constructor for pipeline and lifecycle integration tests.
    /// Uses a PipelineMessageHandler that wraps event handling with pipeline behaviors and lifecycle notifications.
    /// </summary>
    public EndToEndFixture(MessagePipeline? pipeline, MessageLifecycleNotifier? notifier)
    {
        _publishBus = new InMemoryBus();
        _responseBus = new InMemoryBus();

        Publisher = new PublisherClient(_publishBus);

        _eventHandlerProvider = new EventHandlerProvider();
        var responseService = new ResponseService(_responseBus);

        _messageHandler = new PipelineMessageHandler(
            NullLogger.Instance,
            _eventHandlerProvider,
            pipeline,
            notifier,
            responseService);
    }

    private EndToEndFixture(
        Func<IEventContextHandler, IEventContextHandler> decorateHandler,
        MessageLifecycleNotifier? notifier,
        IRetryPolicyProvider? retryPolicyProvider,
        InboxDuplicateDetector? inboxDuplicateDetector)
    {
        ArgumentNullException.ThrowIfNull(decorateHandler);

        _publishBus = new InMemoryBus();
        _responseBus = new InMemoryBus();

        Publisher = new PublisherClient(_publishBus);

        _eventHandlerProvider = new EventHandlerProvider();
        var responseService = new ResponseService(_responseBus);
        var contextHandler = decorateHandler(_eventHandlerProvider);

        _messageHandler = new StrictMessageHandler(
            contextHandler,
            responseService,
            NullLogger.Instance,
            retryPolicyProvider,
            pipeline: null,
            lifecycleNotifier: notifier,
            failureDispositionClassifier: null,
            inboxDuplicateDetector: inboxDuplicateDetector);
    }

    /// <summary>
    /// Creates a fixture with an event-handler decorator that runs before the
    /// subscriber publishes its response and settles the broker message. Pass an
    /// <paramref name="inboxDuplicateDetector"/> to run the inbox check in the message
    /// handler, as the hosted compositions do.
    /// </summary>
    public static EndToEndFixture CreateWithHandlerDecorator(
        Func<IEventContextHandler, IEventContextHandler> decorateHandler,
        MessageLifecycleNotifier? notifier = null,
        IRetryPolicyProvider? retryPolicyProvider = null,
        InboxDuplicateDetector? inboxDuplicateDetector = null) =>
        new(decorateHandler, notifier, retryPolicyProvider, inboxDuplicateDetector);

    /// <summary>
    /// Registers an event handler factory.
    /// </summary>
    public void RegisterHandler<TEvent>(Func<IEventHandler<TEvent>> handlerFactory) where TEvent : IEvent
    {
        _eventHandlerProvider.RegisterHandler(handlerFactory);
    }

    /// <summary>Replies captured from request handlers registered via <see cref="RegisterRequestHandler{TRequest,TResponse}"/>.</summary>
    public Testing.InMemoryReplyDispatcher ReplyDispatcher { get; } = new();

    /// <summary>
    /// Registers a request/reply handler; responses are captured on <see cref="ReplyDispatcher"/>
    /// when the delivered request message carries a ReplyTo address.
    /// </summary>
    public void RegisterRequestHandler<TRequest, TResponse>(Func<IRequestHandler<TRequest, TResponse>> handlerFactory)
        where TRequest : IEvent
        where TResponse : class
    {
        var eventTypeId = new EventType(typeof(TRequest)).Id;
        _eventHandlerProvider.RegisterHandler(
            eventTypeId,
            () => new RequestJsonHandler<TRequest, TResponse>(handlerFactory(), ReplyDispatcher));
    }

    /// <summary>
    /// Registers a handler for a dynamically-typed event keyed only by its EventTypeId string
    /// (no compiled IEvent class) — the agent-zone consumer path.
    /// </summary>
    public void RegisterDynamicHandler(string eventTypeId, Func<IEventJsonHandler> handlerFactory)
    {
        _eventHandlerProvider.RegisterHandler(eventTypeId, handlerFactory);
    }

    /// <summary>
    /// Registers a fallback handler invoked for any event type with no specific handler
    /// registered. Used by the Mapping Executor to dispatch every inbound
    /// message to the executor regardless of EventTypeId.
    /// </summary>
    public void RegisterFallbackHandler(Func<IEventJsonHandler> handlerFactory)
    {
        _eventHandlerProvider.RegisterFallbackHandler(handlerFactory);
    }

    /// <summary>
    /// Delivers all pending published messages through the subscriber pipeline.
    /// </summary>
    public Task DeliverAll(CancellationToken cancellationToken = default)
    {
        return _publishBus.DeliverAll(_messageHandler, cancellationToken);
    }

    /// <summary>
    /// Delivers all pending published messages and returns per-message results.
    /// </summary>
    public Task<List<DeliveryResult>> DeliverAllWithResults(CancellationToken cancellationToken = default)
    {
        return _publishBus.DeliverAllWithResults(_messageHandler, cancellationToken);
    }
}

/// <summary>
/// A MessageHandler subclass that supports pipeline behaviors and lifecycle observers
/// while routing EventRequest messages to an EventHandlerProvider.
/// Used for E2E pipeline integration tests.
/// </summary>
internal sealed class PipelineMessageHandler : MessageHandler
{
    private readonly IEventContextHandler _eventContextHandler;

    public PipelineMessageHandler(
        Microsoft.Extensions.Logging.ILogger logger,
        IEventContextHandler eventContextHandler,
        MessagePipeline? pipeline,
        MessageLifecycleNotifier? notifier,
        IResponseService? responseService = null)
        : base(logger, pipeline, notifier, responseService)
    {
        _eventContextHandler = eventContextHandler;
    }

    public override async Task HandleEventRequest(
        IMessageContext messageContext,
        CancellationToken cancellationToken = default)
    {
        await _eventContextHandler.Handle(messageContext, cancellationToken);
        await messageContext.Complete(cancellationToken);
    }
}
