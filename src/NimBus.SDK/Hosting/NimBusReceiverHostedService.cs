using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NimBus.Core.CircuitBreaker;
using NimBus.Core.CloudEvents;
using NimBus.ServiceBus;
using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace NimBus.SDK.Hosting;

/// <summary>
/// Background service that receives messages from a Service Bus topic/subscription
/// using a <see cref="ServiceBusSessionProcessor"/> and delegates to <see cref="IServiceBusAdapter"/>.
/// </summary>
public partial class NimBusReceiverHostedService : BackgroundService
{
    private readonly ServiceBusClient _client;
    private readonly IServiceBusAdapter _adapter;
    private readonly NimBusReceiverOptions _options;
    private readonly ILogger<NimBusReceiverHostedService> _logger;
    private readonly IEndpointCircuitBreaker? _circuitBreaker;
    private readonly ExternalIngressGuard? _ingressGuard;
    private readonly string? _subscriberEndpoint;
    private readonly object _errorGate = new object();
    private ServiceBusSessionProcessor? _processor;
    private readonly TaskCompletionSource<bool> _startupCompletion =
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<ProcessorRecoveryRequest> _processorRecoveryRequested =
        new TaskCompletionSource<ProcessorRecoveryRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _recoverableErrorCount;
    private DateTimeOffset _firstRecoverableErrorAt;

    public NimBusReceiverHostedService(
        ServiceBusClient client,
        IServiceBusAdapter adapter,
        NimBusReceiverOptions options,
        ILogger<NimBusReceiverHostedService> logger,
        IEndpointCircuitBreaker? circuitBreaker = null)
        : this(client, adapter, options, logger, circuitBreaker, cloudEventReadOptions: null, subscriberEndpoint: null)
    {
    }

    /// <summary>
    /// Creates the receiver with what <c>AddNimBusReceiver</c> knows about the subscriber it feeds.
    /// </summary>
    /// <param name="client">The Service Bus client.</param>
    /// <param name="adapter">The subscriber pipeline messages are handed to.</param>
    /// <param name="options">The receiver options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="circuitBreaker">The endpoint's circuit breaker, when one is configured.</param>
    /// <param name="cloudEventReadOptions">The subscriber's CloudEvents consume options, so the
    /// external-ingress guard reads a message exactly as the pipeline will. Without them the guard
    /// refuses CloudEvents, which carry no native message type.</param>
    /// <param name="subscriberEndpoint">The endpoint the subscriber serves, used to warn about a
    /// receiver on another topic that has no external-ingress allow-list.</param>
    internal NimBusReceiverHostedService(
        ServiceBusClient client,
        IServiceBusAdapter adapter,
        NimBusReceiverOptions options,
        ILogger<NimBusReceiverHostedService> logger,
        IEndpointCircuitBreaker? circuitBreaker,
        CloudEventReadOptions? cloudEventReadOptions,
        string? subscriberEndpoint)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _circuitBreaker = circuitBreaker;
        _subscriberEndpoint = subscriberEndpoint;
        ValidateOptions(_options);
        _ingressGuard = _options.ExternalIngress is null
            ? null
            : new ExternalIngressGuard(_options.ExternalIngress, cloudEventReadOptions);
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        WarnWhenAnotherTopicIsUnguarded();
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
        await _startupCompletion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        RunProcessorLoopAsync(stoppingToken);

    internal async Task RunProcessorLoopAsync(CancellationToken stoppingToken)
    {
        var restartCount = 0;

        // One long-lived stopping sentinel for the whole loop. A
        // per-iteration Task.Delay leaked one CancellationTokenRegistration
        // per circuit transition / infrastructure restart for the host's
        // lifetime — routine traffic once circuit-driven iterations exist.
        var stopping = Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            // Arm the state-change wait BEFORE sampling State: the wait
            // snapshots the current signal under the breaker's lock, so a
            // transition firing between these two statements completes the
            // armed task instead of being lost — unobserved, a missed
            // Closed->Open ran the processor at full concurrency through
            // the entire break, and a missed HalfOpen->Closed stranded the
            // receiver at probe concurrency until the next open.
            //
            // A wait that has already completed when State is sampled holds a
            // transition the sample reflects (or one that fired right after
            // it). Arming performs a due Open->HalfOpen advance itself, so
            // this is the normal case when stopping the processor outlasted
            // the break. Acting on that transition later would stop the
            // processor about to be started for the very state it led to,
            // cancelling whatever it had received. Arm and sample again until
            // the wait is pending: every later transition then completes it.
            using var circuitWaitCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            Task<CircuitStateChange>? circuitStateChanged = null;
            var circuitState = CircuitState.Closed;
            if (_circuitBreaker is not null)
            {
                do
                {
                    circuitStateChanged = _circuitBreaker.WaitForStateChangeAsync(circuitWaitCancellation.Token);
                    circuitState = _circuitBreaker.State;
                }
                while (circuitStateChanged.IsCompletedSuccessfully);
            }

            if (circuitState == CircuitState.Open)
            {
                _startupCompletion.TrySetResult(true);
                try
                {
                    await circuitStateChanged!.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            ResetRecoverableErrors();
            ResetRecoverySignal();

            var maxConcurrentSessions = circuitState == CircuitState.HalfOpen
                ? 1
                : _options.MaxConcurrentSessions;
            _processor = CreateProcessor(maxConcurrentSessions);
            var infrastructureRestart = false;

            try
            {
                LogStartingNimBusReceiver(_logger, _options.TopicName, _options.SubscriptionName, maxConcurrentSessions, _options.PrefetchCount);

                await _processor.StartProcessingAsync(stoppingToken).ConfigureAwait(false);
                _startupCompletion.TrySetResult(true);

                var completed = circuitStateChanged is null
                    ? await Task.WhenAny(_processorRecoveryRequested.Task, stopping).ConfigureAwait(false)
                    : await Task.WhenAny(_processorRecoveryRequested.Task, circuitStateChanged, stopping).ConfigureAwait(false);

                if (completed == stopping)
                {
                    break;
                }

                if (circuitStateChanged is not null && completed == circuitStateChanged)
                {
                    var change = await circuitStateChanged.ConfigureAwait(false);
                    if (change.To == CircuitState.Open)
                    {
                        LogPausingNimBusReceiver(_logger, _options.TopicName, _options.SubscriptionName, change.Endpoint, change.Reason);
                    }
                    else
                    {
                        LogReconfiguringNimBusReceiver(_logger, _options.TopicName, _options.SubscriptionName, change.Endpoint, change.From, change.To);
                    }

                    continue;
                }

                var recovery = await _processorRecoveryRequested.Task.ConfigureAwait(false);
                infrastructureRestart = true;
                restartCount++;

                LogRestartingNimBusReceiverForAfterConsecutive(_logger, recovery.Exception, _options.TopicName, _options.SubscriptionName, recovery.ErrorCount, restartCount, recovery.ErrorSource);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _startupCompletion.TrySetCanceled(stoppingToken);
                break;
            }
            catch (Exception ex)
            {
                _startupCompletion.TrySetException(ex);
                throw;
            }
            finally
            {
                await circuitWaitCancellation.CancelAsync().ConfigureAwait(false);
                await StopAndDisposeProcessorForLoopAsync(stoppingToken).ConfigureAwait(false);
            }

            if (infrastructureRestart
                && !stoppingToken.IsCancellationRequested
                && _options.ProcessorRestartDelay > TimeSpan.Zero)
            {
                await Task.Delay(_options.ProcessorRestartDelay, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Stops the receiver on host shutdown. The processor stops receiving, waits for the
    /// in-flight handlers to return and settle, and is then disposed, all under
    /// <paramref name="cancellationToken"/>, the host's shutdown deadline. When the deadline
    /// passes first, the receiver stops waiting, logs a warning and returns; the stop and
    /// disposal it started finish in the background.
    /// </summary>
    /// <param name="cancellationToken">The host's shutdown deadline.</param>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        LogStoppingNimBusReceiver(_logger, _options.TopicName, _options.SubscriptionName);

        // Cancels the stopping token. The loop leaves the processor alone once that token is
        // cancelled, so the stop below is the only one on host shutdown.
        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await StopAndDisposeProcessorAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogShutdownDeadlineReachedWhileDraining(_logger, _options.TopicName, _options.SubscriptionName);
        }
    }

    private ServiceBusSessionProcessor CreateProcessor(int maxConcurrentSessions)
    {
        var processorOptions = new ServiceBusSessionProcessorOptions
        {
            MaxConcurrentSessions = maxConcurrentSessions,
            MaxAutoLockRenewalDuration = _options.MaxAutoLockRenewalDuration,
            SessionIdleTimeout = _options.SessionIdleTimeout,
            PrefetchCount = _options.PrefetchCount,
            AutoCompleteMessages = false,
        };

        var processor = _client.CreateSessionProcessor(
            _options.TopicName,
            _options.SubscriptionName,
            processorOptions);

        processor.ProcessMessageAsync += OnMessageAsync;
        processor.ProcessErrorAsync += OnErrorAsync;

        return processor;
    }

    internal async Task StopAndDisposeProcessorAsync(CancellationToken cancellationToken)
    {
        var processor = Interlocked.Exchange(ref _processor, null);
        if (processor == null)
        {
            return;
        }

        OperationCanceledException? cancellationException = null;
        Task? stopTask = null;
        try
        {
            try
            {
                stopTask = processor.StopProcessingAsync(cancellationToken);
                await stopTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                cancellationException = ex;
                if (stopTask is not null)
                {
                    _ = ObserveProcessorStopAsync(stopTask);
                }
            }
            catch (Exception ex)
            {
                LogErrorWhileStoppingNimBusReceiver(_logger, ex, _options.TopicName, _options.SubscriptionName);
            }
        }
        finally
        {
            Task? disposeTask = null;
            try
            {
                disposeTask = DisposeProcessorAsync(processor).AsTask();
                await disposeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                cancellationException ??= ex;
                if (disposeTask is not null)
                {
                    _ = ObserveProcessorDisposalAsync(disposeTask);
                }
            }
            catch (Exception ex) when (cancellationException is not null)
            {
                // Preserve cooperative shutdown as the primary outcome even if
                // best-effort cleanup also fails. The cleanup failure remains
                // observable without replacing the cancellation exception.
                LogErrorWhileDisposingNimBusReceiver(_logger, ex, _options.TopicName, _options.SubscriptionName);
            }
            catch (Exception ex)
            {
                LogErrorWhileDisposingNimBusReceiverFor2(_logger, ex, _options.TopicName, _options.SubscriptionName);
            }
        }

        if (cancellationException is not null)
        {
            ExceptionDispatchInfo.Capture(cancellationException).Throw();
        }
    }

    private async Task StopAndDisposeProcessorForLoopAsync(CancellationToken stoppingToken)
    {
        if (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown: StopAsync stops and disposes the processor under the host's
            // shutdown token. Stopping it here could only use the already-cancelled stopping
            // token, which abandons the stop at once and lets the host exit while handlers
            // are still running and settling.
            return;
        }

        using var cleanupCancellation = new CancellationTokenSource(_options.ProcessorShutdownTimeout);
        try
        {
            await StopAndDisposeProcessorAsync(cleanupCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cleanupCancellation.IsCancellationRequested)
        {
            LogTimedOutAfterWhileStopping(_logger, _options.ProcessorShutdownTimeout, _options.TopicName, _options.SubscriptionName);
        }
    }

    private async Task ObserveProcessorStopAsync(Task stopTask)
    {
        try
        {
            await stopTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogNimBusReceiverStopCompleted(_logger, ex, _options.TopicName, _options.SubscriptionName);
        }
    }

    private async Task ObserveProcessorDisposalAsync(Task disposeTask)
    {
        try
        {
            await disposeTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogNimBusReceiverDisposalCompleted(_logger, ex, _options.TopicName, _options.SubscriptionName);
        }
    }

    protected virtual ValueTask DisposeProcessorAsync(ServiceBusSessionProcessor processor) =>
        processor.DisposeAsync();

    internal async Task OnMessageAsync(ProcessSessionMessageEventArgs args)
    {
        if (_ingressGuard is not null && _ingressGuard.Evaluate(args) is { } rejection)
        {
            await RejectIngressMessageAsync(args, rejection).ConfigureAwait(false);
            ResetRecoverableErrors();
            return;
        }

        await _adapter.Handle(args, args.CancellationToken).ConfigureAwait(false);
        ResetRecoverableErrors();
    }

    // Dead-lettered here, before the pipeline: no handler, pipeline behavior, inbox record or
    // session state sees a message the allow-list turned away, and no response reaches the Resolver.
    private async Task RejectIngressMessageAsync(ProcessSessionMessageEventArgs args, string rejection)
    {
        LogRejectedExternalIngressMessage(_logger, _options.TopicName, _options.SubscriptionName, args.Message.MessageId, args.Message.SessionId, rejection);

        await args.DeadLetterMessageAsync(
            args.Message,
            ExternalIngressGuard.DeadLetterReason,
            $"Refused on external ingress {_options.TopicName}/{_options.SubscriptionName}: {rejection}.",
            args.CancellationToken).ConfigureAwait(false);
    }

    // The endpoint's own subscription only receives what the provisioned rules let through. A
    // subscription on any other topic receives whatever its senders write, and without an
    // allow-list all of it runs with the endpoint's authority.
    private void WarnWhenAnotherTopicIsUnguarded()
    {
        if (_ingressGuard is null
            && !string.IsNullOrEmpty(_subscriberEndpoint)
            && !string.Equals(_options.TopicName, _subscriberEndpoint, StringComparison.OrdinalIgnoreCase))
        {
            LogReceiverOnAnotherTopicHasNoAllowList(_logger, _options.TopicName, _options.SubscriptionName, _subscriberEndpoint);
        }
    }

    private Task OnErrorAsync(ProcessErrorEventArgs args) =>
        HandleProcessorErrorAsync(args);

    internal async Task HandleProcessorErrorAsync(ProcessErrorEventArgs args)
    {
        LogErrorProcessingMessage(_logger, args.Exception, args.ErrorSource, args.FullyQualifiedNamespace, args.EntityPath);

        if (!IsRecoverableProcessorInfrastructureError(args))
        {
            return;
        }

        var state = RecordRecoverableError(args);

        if (state.ShouldRestart)
        {
            _processorRecoveryRequested.TrySetResult(new ProcessorRecoveryRequest(
                args.Exception,
                args.ErrorSource,
                state.ErrorCount));
        }

        if (state.Delay > TimeSpan.Zero)
        {
            try
            {
                await Task.Delay(state.Delay, args.CancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The processor is stopping or restarting.
            }
        }
    }

    private RecoverableErrorState RecordRecoverableError(ProcessErrorEventArgs args)
    {
        lock (_errorGate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_recoverableErrorCount == 0 || now - _firstRecoverableErrorAt > _options.RecoverableErrorWindow)
            {
                _firstRecoverableErrorAt = now;
                _recoverableErrorCount = 0;
            }

            _recoverableErrorCount++;

            return new RecoverableErrorState(
                _recoverableErrorCount,
                CalculateRecoverableErrorDelay(_recoverableErrorCount),
                _recoverableErrorCount >= _options.RecoverableErrorRestartThreshold);
        }
    }

    private TimeSpan CalculateRecoverableErrorDelay(int errorCount)
    {
        if (_options.RecoverableErrorDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var multiplier = Math.Pow(2, Math.Min(errorCount - 1, 5));
        var delayTicks = _options.RecoverableErrorDelay.Ticks * multiplier;
        if (delayTicks >= _options.MaxRecoverableErrorDelay.Ticks)
        {
            return _options.MaxRecoverableErrorDelay;
        }

        return TimeSpan.FromTicks((long)delayTicks);
    }

    private void ResetRecoverableErrors()
    {
        lock (_errorGate)
        {
            _recoverableErrorCount = 0;
            _firstRecoverableErrorAt = default;
        }
    }

    /// <summary>
    /// Test seam: the current processor's restart signal. It completes when an error asks for
    /// the processor to be restarted, and is replaced before each new processor is created.
    /// </summary>
    internal Task ProcessorRecoveryRequested => Volatile.Read(ref _processorRecoveryRequested).Task;

    private void ResetRecoverySignal()
    {
        _processorRecoveryRequested = new TaskCompletionSource<ProcessorRecoveryRequest>(
            TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static bool IsRecoverableProcessorInfrastructureError(ProcessErrorEventArgs args)
    {
        if (args.ErrorSource == ServiceBusErrorSource.ProcessMessageCallback)
        {
            return false;
        }

        if (args.Exception is ObjectDisposedException)
        {
            return true;
        }

        if (args.Exception is ServiceBusException serviceBusException)
        {
            return serviceBusException.Reason == ServiceBusFailureReason.ServiceCommunicationProblem
                || serviceBusException.Reason == ServiceBusFailureReason.ServiceTimeout
                || serviceBusException.Reason == ServiceBusFailureReason.ServiceBusy
                || serviceBusException.Reason == ServiceBusFailureReason.GeneralError;
        }

        return ContainsException<SocketException>(args.Exception)
            || ContainsException<WebSocketException>(args.Exception)
            || ContainsException<IOException>(args.Exception);
    }

    private static bool ContainsException<TException>(Exception exception)
        where TException : Exception
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is TException)
            {
                return true;
            }
        }

        return false;
    }

    [SuppressMessage("Usage", "CA2208:Instantiate argument exceptions correctly", Justification = "ParamName names the invalid option property, which callers and tests rely on.")]
    private static void ValidateOptions(NimBusReceiverOptions options)
    {
        options.ExternalIngress?.Validate();

        if (options.MaxConcurrentSessions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaxConcurrentSessions), "MaxConcurrentSessions must be greater than zero.");
        }

        if (options.MaxAutoLockRenewalDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaxAutoLockRenewalDuration), "MaxAutoLockRenewalDuration cannot be negative.");
        }

        if (options.SessionIdleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options.SessionIdleTimeout), "SessionIdleTimeout must be greater than zero.");
        }

        if (options.PrefetchCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options.PrefetchCount), "PrefetchCount cannot be negative.");
        }

        if (options.RecoverableErrorRestartThreshold <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options.RecoverableErrorRestartThreshold), "RecoverableErrorRestartThreshold must be greater than zero.");
        }

        if (options.RecoverableErrorWindow <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options.RecoverableErrorWindow), "RecoverableErrorWindow must be greater than zero.");
        }

        if (options.MaxRecoverableErrorDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaxRecoverableErrorDelay), "MaxRecoverableErrorDelay cannot be negative.");
        }

        if (options.RecoverableErrorDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options.RecoverableErrorDelay), "RecoverableErrorDelay cannot be negative.");
        }

        if (options.ProcessorRestartDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options.ProcessorRestartDelay), "ProcessorRestartDelay cannot be negative.");
        }

        if (options.ProcessorShutdownTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options.ProcessorShutdownTimeout), "ProcessorShutdownTimeout must be greater than zero.");
        }
    }

    private readonly struct RecoverableErrorState
    {
        public RecoverableErrorState(int errorCount, TimeSpan delay, bool shouldRestart)
        {
            ErrorCount = errorCount;
            Delay = delay;
            ShouldRestart = shouldRestart;
        }

        public int ErrorCount { get; }
        public TimeSpan Delay { get; }
        public bool ShouldRestart { get; }
    }

    private readonly struct ProcessorRecoveryRequest
    {
        public ProcessorRecoveryRequest(Exception exception, ServiceBusErrorSource errorSource, int errorCount)
        {
            Exception = exception;
            ErrorSource = errorSource;
            ErrorCount = errorCount;
        }

        public Exception Exception { get; }
        public ServiceBusErrorSource ErrorSource { get; }
        public int ErrorCount { get; }
    }

    [LoggerMessage(EventId = 3001, Level = LogLevel.Information, Message = "Starting NimBus receiver for {Topic}/{Subscription} (MaxConcurrentSessions={MaxSessions}, PrefetchCount={PrefetchCount})")]
    private static partial void LogStartingNimBusReceiver(ILogger logger, string topic, string subscription, int maxSessions, int prefetchCount);

    [LoggerMessage(EventId = 3002, Level = LogLevel.Warning, Message = "Pausing NimBus receiver for {Topic}/{Subscription}; endpoint circuit {EndpointId} opened. Reason: {Reason}")]
    private static partial void LogPausingNimBusReceiver(ILogger logger, string topic, string subscription, string endpointId, string reason);

    [LoggerMessage(EventId = 3003, Level = LogLevel.Information, Message = "Reconfiguring NimBus receiver for {Topic}/{Subscription}; endpoint circuit {EndpointId} changed from {FromState} to {ToState}")]
    private static partial void LogReconfiguringNimBusReceiver(ILogger logger, string topic, string subscription, string endpointId, CircuitState fromState, CircuitState toState);

    [LoggerMessage(EventId = 3004, Level = LogLevel.Warning, Message = "Restarting NimBus receiver for {Topic}/{Subscription} after {ErrorCount} consecutive recoverable processor errors. RestartCount={RestartCount}, LastErrorSource={ErrorSource}")]
    private static partial void LogRestartingNimBusReceiverForAfterConsecutive(ILogger logger, Exception exception, string topic, string subscription, int errorCount, int restartCount, ServiceBusErrorSource errorSource);

    [LoggerMessage(EventId = 3005, Level = LogLevel.Information, Message = "Stopping NimBus receiver for {Topic}/{Subscription}")]
    private static partial void LogStoppingNimBusReceiver(ILogger logger, string topic, string subscription);

    [LoggerMessage(EventId = 3006, Level = LogLevel.Warning, Message = "Error while stopping NimBus receiver for {Topic}/{Subscription}")]
    private static partial void LogErrorWhileStoppingNimBusReceiver(ILogger logger, Exception exception, string topic, string subscription);

    [LoggerMessage(EventId = 3007, Level = LogLevel.Warning, Message = "Error while disposing NimBus receiver for {Topic}/{Subscription} after cancelled shutdown")]
    private static partial void LogErrorWhileDisposingNimBusReceiver(ILogger logger, Exception exception, string topic, string subscription);

    [LoggerMessage(EventId = 3008, Level = LogLevel.Warning, Message = "Error while disposing NimBus receiver for {Topic}/{Subscription}")]
    private static partial void LogErrorWhileDisposingNimBusReceiverFor2(ILogger logger, Exception exception, string topic, string subscription);

    [LoggerMessage(EventId = 3009, Level = LogLevel.Warning, Message = "Timed out after {Timeout} while stopping or disposing NimBus receiver for {Topic}/{Subscription}; continuing processor recovery")]
    private static partial void LogTimedOutAfterWhileStopping(ILogger logger, TimeSpan timeout, string topic, string subscription);

    [LoggerMessage(EventId = 3010, Level = LogLevel.Warning, Message = "Host shutdown deadline reached before NimBus receiver for {Topic}/{Subscription} finished draining in-flight handlers; stopping and disposing the processor continue in the background")]
    private static partial void LogShutdownDeadlineReachedWhileDraining(ILogger logger, string topic, string subscription);

    [LoggerMessage(EventId = 3011, Level = LogLevel.Warning, Message = "NimBus receiver stop completed with an error after recovery stopped waiting for {Topic}/{Subscription}")]
    private static partial void LogNimBusReceiverStopCompleted(ILogger logger, Exception exception, string topic, string subscription);

    [LoggerMessage(EventId = 3012, Level = LogLevel.Warning, Message = "NimBus receiver disposal completed with an error after shutdown stopped waiting for {Topic}/{Subscription}")]
    private static partial void LogNimBusReceiverDisposalCompleted(ILogger logger, Exception exception, string topic, string subscription);

    [LoggerMessage(EventId = 3013, Level = LogLevel.Error, Message = "Error processing message. Source: {ErrorSource}, Namespace: {Namespace}, EntityPath: {EntityPath}")]
    private static partial void LogErrorProcessingMessage(ILogger logger, Exception exception, ServiceBusErrorSource errorSource, string @namespace, string entityPath);

    [LoggerMessage(EventId = 3014, Level = LogLevel.Warning, Message = "Dead-lettering a message from external ingress {Topic}/{Subscription} without processing it: {Rejection}. MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogRejectedExternalIngressMessage(ILogger logger, string topic, string subscription, string messageId, string sessionId, string rejection);

    [LoggerMessage(EventId = 3015, Level = LogLevel.Warning, Message = "NimBus receiver for {Topic}/{Subscription} reads a topic other than endpoint {EndpointId}'s own and has no ExternalIngress allow-list. Every message a sender puts on that topic runs through the endpoint's full pipeline, including operator commands such as resubmit and skip. Set NimBusReceiverOptions.ExternalIngress to the event types the topic may deliver.")]
    private static partial void LogReceiverOnAnotherTopicHasNoAllowList(ILogger logger, string topic, string subscription, string endpointId);
}
