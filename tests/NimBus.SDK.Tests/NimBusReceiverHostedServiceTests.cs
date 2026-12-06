#pragma warning disable CA1707
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.CircuitBreaker;
using NimBus.SDK.Hosting;
using NimBus.ServiceBus;

namespace NimBus.SDK.Tests;

[TestClass]
public partial class NimBusReceiverHostedServiceTests
{
    [TestMethod]
    public async Task Open_pauses_then_half_open_and_closed_recreate_at_expected_concurrency()
    {
        var breaker = new ManualCircuitBreaker("orders");
        var client = new RecordingServiceBusClient { CircuitStateReader = () => breaker.State };
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
                MaxConcurrentSessions = 8,
                ProcessorRestartDelay = TimeSpan.Zero,
            },
            NullLogger<NimBusReceiverHostedService>.Instance,
            breaker);

        using var cts = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");
            Assert.AreEqual(8, client.ProcessorOptions[0].MaxConcurrentSessions);

            breaker.TransitionTo(CircuitState.Open);
            // The loop re-arms its state-change wait while Open, then parks on it.
            await breaker.ArmedWhileOpen.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, client.Processors[0].StopCalls);
            Assert.AreEqual(1, client.Processors.Count, "No processor may be recreated while the circuit is open.");

            breaker.TransitionTo(CircuitState.HalfOpen);
            await WaitUntilAsync(() => client.Processors.Count == 2, () => $"ProcessorCount={client.Processors.Count}");
            Assert.AreEqual(1, client.ProcessorOptions[1].MaxConcurrentSessions);

            breaker.TransitionTo(CircuitState.Closed);
            await WaitUntilAsync(() => client.Processors.Count == 3, () => $"ProcessorCount={client.Processors.Count}");
            Assert.AreEqual(8, client.ProcessorOptions[2].MaxConcurrentSessions);
            // Recorded as each processor was created, so this holds however late the loop ran.
            CollectionAssert.DoesNotContain(client.CreatedInCircuitStates, CircuitState.Open, "No processor may be created while the circuit is open.");
        }
        finally
        {
            await StopServiceAsync(cts, runTask);
        }
    }

    [TestMethod]
    public async Task Shutdown_while_circuit_is_open_does_not_hang()
    {
        var client = new RecordingServiceBusClient();
        var breaker = new ManualCircuitBreaker("orders");
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions { TopicName = "orders", SubscriptionName = "orders" },
            NullLogger<NimBusReceiverHostedService>.Instance,
            breaker);

        using var cts = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(cts.Token);
        await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");
        breaker.TransitionTo(CircuitState.Open);
        await WaitUntilAsync(() => client.Processors[0].StopCalls == 1, () => $"StopCalls={client.Processors[0].StopCalls}");

        await StopServiceAsync(cts, runTask);
    }

    [TestMethod]
    public async Task RecoverableProcessorErrors_RestartSessionProcessor()
    {
        var client = new RecordingServiceBusClient();
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
                RecoverableErrorRestartThreshold = 2,
                RecoverableErrorDelay = TimeSpan.Zero,
                ProcessorRestartDelay = TimeSpan.Zero,
            },
            NullLogger<NimBusReceiverHostedService>.Instance);

        using var cts = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(cts.Token);

        try
        {
            await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");
            Assert.AreEqual(1, client.Processors[0].StartCalls);

            await service.HandleProcessorErrorAsync(CreateErrorArgs(
                new ObjectDisposedException("connection"),
                ServiceBusErrorSource.AcceptSession));
            await service.HandleProcessorErrorAsync(CreateErrorArgs(
                new ObjectDisposedException("connection"),
                ServiceBusErrorSource.AcceptSession));

            await WaitUntilAsync(() => client.Processors.Count == 2, () => $"ProcessorCount={client.Processors.Count}");

            Assert.AreEqual(1, client.Processors[0].StopCalls);
            Assert.AreEqual(1, client.Processors[1].StartCalls);
        }
        finally
        {
            await StopServiceAsync(cts, runTask);
        }
    }

    [TestMethod]
    public async Task ProcessMessageCallbackErrors_DoNotRestartSessionProcessor()
    {
        var client = new RecordingServiceBusClient();
        var logger = new RecordingLogger();
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
                RecoverableErrorRestartThreshold = 1,
                RecoverableErrorDelay = TimeSpan.Zero,
                ProcessorRestartDelay = TimeSpan.Zero,
            },
            logger);

        using var cts = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(cts.Token);

        try
        {
            await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");

            var handlerFailure = new InvalidOperationException("handler failed");
            await service.HandleProcessorErrorAsync(CreateErrorArgs(handlerFailure, ServiceBusErrorSource.ProcessMessageCallback));
            Assert.AreEqual(1, client.Processors.Count);

            // Barrier: a recoverable error at threshold 1 restarts the processor once. The first
            // restart request wins, so had the handler error requested one, this restart would
            // carry the handler error instead.
            var infrastructureFailure = new ObjectDisposedException("connection");
            await service.HandleProcessorErrorAsync(CreateErrorArgs(infrastructureFailure, ServiceBusErrorSource.AcceptSession));
            await WaitUntilAsync(() => client.Processors.Count == 2, () => $"ProcessorCount={client.Processors.Count}");

            Assert.AreEqual(1, client.Processors[0].StopCalls);
            Assert.AreEqual(2, client.Processors.Count, "Only the infrastructure error restarted the processor.");
            CollectionAssert.DoesNotContain(logger.WarningExceptions.ToArray(), handlerFailure, "A handler error must not request a restart.");
            CollectionAssert.Contains(logger.WarningExceptions.ToArray(), infrastructureFailure);
        }
        finally
        {
            await StopServiceAsync(cts, runTask);
        }
    }

    [TestMethod]
    public async Task ReceiverOptions_AreAppliedToSessionProcessor()
    {
        var client = new RecordingServiceBusClient();
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
                MaxConcurrentSessions = 17,
                MaxAutoLockRenewalDuration = TimeSpan.FromMinutes(9),
                SessionIdleTimeout = TimeSpan.FromSeconds(42),
            },
            NullLogger<NimBusReceiverHostedService>.Instance);

        using var cts = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(cts.Token);

        try
        {
            await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");

            Assert.AreEqual("orders", client.TopicName);
            Assert.AreEqual("orders", client.SubscriptionName);
            Assert.AreEqual(17, client.Options.MaxConcurrentSessions);
            Assert.AreEqual(TimeSpan.FromMinutes(9), client.Options.MaxAutoLockRenewalDuration);
            Assert.AreEqual(TimeSpan.FromSeconds(42), client.Options.SessionIdleTimeout);
            Assert.IsFalse(client.Options.AutoCompleteMessages);
        }
        finally
        {
            await StopServiceAsync(cts, runTask);
        }
    }

    [TestMethod]
    public async Task RecoveryRestart_WithRealProcessorState_DoesNotFaultTheLoop()
    {
        // Regression: StopAndDisposeProcessorAsync used to detach the event handlers
        // BEFORE StopProcessingAsync. The Azure SDK forbids removing handlers from a
        // running processor (EnsureNotRunningAndInvoke throws InvalidOperationException),
        // so the recovery-restart path — the one place designed to keep the receiver
        // alive — crashed the host instead. The doubles in the other tests no-op
        // Start/Stop, which hides the guard; this test keeps the REAL base
        // start/stop semantics (IsProcessing state) on a loopback endpoint.
        var client = new RealStateServiceBusClient();
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
                RecoverableErrorRestartThreshold = 2,
                RecoverableErrorDelay = TimeSpan.Zero,
                ProcessorRestartDelay = TimeSpan.Zero,
            },
            NullLogger<NimBusReceiverHostedService>.Instance);

        using var cts = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(cts.Token);

        try
        {
            await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");
            await WaitUntilAsync(() => client.Processors[0].IsProcessing, () => "Processor not started");

            await service.HandleProcessorErrorAsync(CreateErrorArgs(
                new ObjectDisposedException("connection"),
                ServiceBusErrorSource.AcceptSession));
            await service.HandleProcessorErrorAsync(CreateErrorArgs(
                new ObjectDisposedException("connection"),
                ServiceBusErrorSource.AcceptSession));

            // With the buggy detach-before-stop order the loop task faults with
            // InvalidOperationException here instead of creating processor #2.
            await WaitUntilAsync(
                () => client.Processors.Count >= 2 || runTask.IsFaulted,
                () => $"ProcessorCount={client.Processors.Count}, Faulted={runTask.IsFaulted}");

            Assert.IsFalse(runTask.IsFaulted, $"Receiver loop faulted instead of restarting: {runTask.Exception?.GetBaseException().Message}");
            Assert.IsTrue(client.Processors.Count >= 2, "A replacement processor must be created after the restart request");
        }
        finally
        {
            await StopServiceAsync(cts, runTask);
        }
    }

    [TestMethod]
    public async Task RecoveryRestart_DisposeFailure_IsLoggedAndDoesNotFaultTheLoop()
    {
        var client = new RecordingServiceBusClient();
        var logger = new RecordingLogger();
        var disposalFailure = new ServiceBusException(
            "dead connection",
            ServiceBusFailureReason.ServiceCommunicationProblem);
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
                RecoverableErrorRestartThreshold = 1,
                RecoverableErrorDelay = TimeSpan.Zero,
                ProcessorRestartDelay = TimeSpan.Zero,
            },
            logger);
        service.FailNextDisposal(disposalFailure);

        using var cts = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(cts.Token);

        try
        {
            await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");

            await service.HandleProcessorErrorAsync(CreateErrorArgs(
                new ObjectDisposedException("connection"),
                ServiceBusErrorSource.AcceptSession));

            await WaitUntilAsync(
                () => client.Processors.Count >= 2 || runTask.IsCompleted,
                () => $"ProcessorCount={client.Processors.Count}, Status={runTask.Status}");

            Assert.IsFalse(runTask.IsFaulted, $"Receiver loop faulted instead of restarting: {runTask.Exception?.GetBaseException().Message}");
            Assert.IsTrue(client.Processors.Count >= 2, "A disposal failure must not prevent creation of the replacement processor");
            Assert.IsTrue(logger.WarningCalls >= 2, "Recovery and the tolerated disposal failure must both be logged");
            Assert.AreSame(disposalFailure, logger.LastWarningException, "The tolerated disposal failure must be logged");
        }
        finally
        {
            await StopServiceAsync(cts, runTask);
        }
    }

    [TestMethod]
    public async Task RecoveryRestart_HangingDisposal_IsBoundedAndDoesNotBlockReplacement()
    {
        var client = new RecordingServiceBusClient();
        var logger = new RecordingLogger();
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
                RecoverableErrorRestartThreshold = 1,
                RecoverableErrorDelay = TimeSpan.Zero,
                ProcessorRestartDelay = TimeSpan.Zero,
                ProcessorShutdownTimeout = TimeSpan.FromMilliseconds(100),
            },
            logger);
        service.BlockDisposal();

        using var cts = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(cts.Token);

        try
        {
            await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");

            await service.HandleProcessorErrorAsync(CreateErrorArgs(
                new ObjectDisposedException("connection"),
                ServiceBusErrorSource.AcceptSession));

            await WaitUntilAsync(
                () => client.Processors.Count >= 2 || runTask.IsCompleted,
                () => $"ProcessorCount={client.Processors.Count}, Status={runTask.Status}");

            Assert.IsFalse(runTask.IsFaulted, $"Receiver loop faulted instead of restarting: {runTask.Exception?.GetBaseException().Message}");
            Assert.IsTrue(client.Processors.Count >= 2, "A non-completing disposal must not block creation of the replacement processor.");
            Assert.IsTrue(logger.WarningCalls >= 2, "Recovery and the timed-out disposal must both be logged.");
        }
        finally
        {
            service.ReleaseDisposal();
            await StopServiceAsync(cts, runTask);
        }
    }

    [TestMethod]
    public async Task RecoveryRestart_HangingStop_IsBoundedAndDoesNotBlockReplacement()
    {
        var client = new RecordingServiceBusClient();
        var logger = new RecordingLogger();
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
                RecoverableErrorRestartThreshold = 1,
                RecoverableErrorDelay = TimeSpan.Zero,
                ProcessorRestartDelay = TimeSpan.Zero,
                ProcessorShutdownTimeout = TimeSpan.FromMilliseconds(100),
            },
            logger);

        using var cts = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(cts.Token);

        try
        {
            await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");
            client.Processors[0].BlockStop();

            await service.HandleProcessorErrorAsync(CreateErrorArgs(
                new ObjectDisposedException("connection"),
                ServiceBusErrorSource.AcceptSession));

            await WaitUntilAsync(
                () => client.Processors.Count >= 2 || runTask.IsCompleted,
                () => $"ProcessorCount={client.Processors.Count}, Status={runTask.Status}");

            Assert.IsFalse(runTask.IsFaulted, $"Receiver loop faulted instead of restarting: {runTask.Exception?.GetBaseException().Message}");
            Assert.IsTrue(client.Processors.Count >= 2, "A non-completing stop must not block creation of the replacement processor.");
            Assert.IsTrue(logger.WarningCalls >= 2, "Recovery and the timed-out stop must both be logged.");
        }
        finally
        {
            foreach (var processor in client.Processors)
            {
                processor.ReleaseStop();
            }

            await StopServiceAsync(cts, runTask);
        }
    }

    [TestMethod]
    public async Task CancelledProcessorStop_StillDisposesCapturedProcessor()
    {
        var client = new RecordingServiceBusClient();
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
            },
            NullLogger<NimBusReceiverHostedService>.Instance);

        using var runCancellation = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(runCancellation.Token);

        try
        {
            await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");
            client.Processors[0].CancelStop = true;
            using var stopCancellation = new CancellationTokenSource();
            stopCancellation.Cancel();

            await Assert.ThrowsExactlyAsync<TaskCanceledException>(
                () => service.StopAndDisposeProcessorAsync(stopCancellation.Token));

            Assert.AreEqual(1, service.DisposeCalls, "A cancelled stop must not make the captured processor unreachable without disposal");
        }
        finally
        {
            await StopServiceAsync(runCancellation, runTask);
        }
    }

    [TestMethod]
    public async Task CancelledProcessorStop_DoesNotWaitIndefinitelyForDisposal()
    {
        var client = new RecordingServiceBusClient();
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
            },
            NullLogger<NimBusReceiverHostedService>.Instance);

        using var runCancellation = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(runCancellation.Token);
        service.BlockDisposal();

        try
        {
            await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");
            client.Processors[0].CancelStop = true;
            using var stopCancellation = new CancellationTokenSource();
            stopCancellation.Cancel();

            var stopTask = service.StopAndDisposeProcessorAsync(stopCancellation.Token);
            var completed = await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(1)));
            if (completed != stopTask)
            {
                service.ReleaseDisposal();
                await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => stopTask);
            }

            Assert.AreSame(stopTask, completed, "Expired host shutdown must stop awaiting a non-completing processor disposal");
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => stopTask);
        }
        finally
        {
            service.ReleaseDisposal();
            await StopServiceAsync(runCancellation, runTask);
        }
    }

    [TestMethod]
    public async Task PrefetchCount_FlowsToSessionProcessorOptions()
    {
        var client = new RecordingServiceBusClient();
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
                PrefetchCount = 50,
            },
            NullLogger<NimBusReceiverHostedService>.Instance);

        using var runCancellation = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(runCancellation.Token);

        try
        {
            await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");

            Assert.AreEqual(50, client.Options.PrefetchCount, "PrefetchCount must reach the session processor or it has no effect");
        }
        finally
        {
            await StopServiceAsync(runCancellation, runTask);
        }
    }

    [TestMethod]
    public async Task PrefetchCount_DefaultsToZero()
    {
        var client = new RecordingServiceBusClient();
        var service = new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
            },
            NullLogger<NimBusReceiverHostedService>.Instance);

        using var runCancellation = new CancellationTokenSource();
        var runTask = service.RunProcessorLoopAsync(runCancellation.Token);

        try
        {
            await WaitUntilAsync(() => client.Processors.Count == 1, () => $"ProcessorCount={client.Processors.Count}");

            Assert.AreEqual(0, client.Options.PrefetchCount, "Prefetch must stay opt-in: it holds locks and can cause redelivery with slow handlers");
        }
        finally
        {
            await StopServiceAsync(runCancellation, runTask);
        }
    }

    [TestMethod]
    public void NegativePrefetchCount_IsRejected()
    {
        var client = new RecordingServiceBusClient();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new TestableNimBusReceiverHostedService(
            client,
            new NoopServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = "orders",
                SubscriptionName = "orders",
                PrefetchCount = -1,
            },
            NullLogger<NimBusReceiverHostedService>.Instance));
    }

    private static async Task StopServiceAsync(CancellationTokenSource cts, Task runTask)
    {
        cts.Cancel();
        var completed = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(5)));
        if (completed != runTask)
        {
            Assert.Fail("Timed out waiting for receiver loop to stop.");
        }

        await runTask;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, Func<string> describeState)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate())
        {
            if (cts.IsCancellationRequested)
            {
                Assert.Fail($"Timed out waiting for condition. {describeState()}");
            }

            await Task.Delay(10);
        }
    }

    private static ProcessErrorEventArgs CreateErrorArgs(Exception exception, ServiceBusErrorSource errorSource) =>
        new ProcessErrorEventArgs(
            exception,
            errorSource,
            "test.servicebus.windows.net",
            "orders/subscriptions/orders",
            "test-processor",
            CancellationToken.None);

    private sealed class RecordingServiceBusClient : ServiceBusClient
    {
        public RecordingServiceBusClient()
            : base("Endpoint=sb://test.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=ZmFrZQ==")
        {
        }

        public List<RecordingServiceBusSessionProcessor> Processors { get; } = new List<RecordingServiceBusSessionProcessor>();
        public List<ServiceBusSessionProcessorOptions> ProcessorOptions { get; } = new List<ServiceBusSessionProcessorOptions>();
        public string TopicName { get; private set; } = string.Empty;
        public string SubscriptionName { get; private set; } = string.Empty;
        public ServiceBusSessionProcessorOptions Options { get; private set; } = new ServiceBusSessionProcessorOptions();
        public Exception? StartException { get; set; }

        /// <summary>Reads the circuit state as each processor is created, when set.</summary>
        public Func<CircuitState>? CircuitStateReader { get; set; }

        /// <summary>The circuit state at each processor's creation.</summary>
        public List<CircuitState> CreatedInCircuitStates { get; } = new List<CircuitState>();

        public override ServiceBusSessionProcessor CreateSessionProcessor(
            string topicName,
            string subscriptionName,
            ServiceBusSessionProcessorOptions options)
        {
            TopicName = topicName;
            SubscriptionName = subscriptionName;
            Options = options;
            ProcessorOptions.Add(options);
            if (CircuitStateReader is not null)
            {
                CreatedInCircuitStates.Add(CircuitStateReader());
            }

            var processor = new RecordingServiceBusSessionProcessor(this, topicName, subscriptionName, options)
            {
                StartException = StartException,
            };
            Processors.Add(processor);
            return processor;
        }
    }

    // Client whose processors keep the REAL ServiceBusSessionProcessor start/stop
    // behavior (IsProcessing state and the running-processor handler-removal guard).
    // Points at loopback so the background receive tasks fail fast without leaving
    // the machine; those connection errors only surface through ProcessErrorAsync.
    private sealed class RealStateServiceBusClient : ServiceBusClient
    {
        public RealStateServiceBusClient()
            : base("Endpoint=sb://127.0.0.1;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=ZmFrZQ==")
        {
        }

        public List<ServiceBusSessionProcessor> Processors { get; } = new List<ServiceBusSessionProcessor>();

        public override ServiceBusSessionProcessor CreateSessionProcessor(
            string topicName,
            string subscriptionName,
            ServiceBusSessionProcessorOptions options)
        {
            var processor = base.CreateSessionProcessor(topicName, subscriptionName, options);
            Processors.Add(processor);
            return processor;
        }
    }

    private sealed class TestableNimBusReceiverHostedService : NimBusReceiverHostedService
    {
        private TaskCompletionSource? _disposeCompletion;
        private Exception? _disposeFailure;

        public TestableNimBusReceiverHostedService(
            ServiceBusClient client,
            IServiceBusAdapter adapter,
            NimBusReceiverOptions options,
            ILogger<NimBusReceiverHostedService> logger,
            IEndpointCircuitBreaker? circuitBreaker = null)
            : base(client, adapter, options, logger, circuitBreaker)
        {
        }

        public int DisposeCalls { get; private set; }

        /// <summary>Whether each disposal began after the processor's stop task had completed.</summary>
        public List<bool> DisposedAfterStopCompleted { get; } = new List<bool>();

        public void BlockDisposal()
        {
            _disposeCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseDisposal()
        {
            _disposeCompletion?.TrySetResult();
        }

        public void FailNextDisposal(Exception exception)
        {
            _disposeFailure = exception;
        }

        protected override ValueTask DisposeProcessorAsync(ServiceBusSessionProcessor processor)
        {
            DisposeCalls++;
            DisposedAfterStopCompleted.Add(processor is RecordingServiceBusSessionProcessor { StopTask.IsCompleted: true });
            var disposalFailure = Interlocked.Exchange(ref _disposeFailure, null);
            if (disposalFailure is not null)
            {
                return new ValueTask(Task.FromException(disposalFailure));
            }

            return _disposeCompletion is null
                ? default
                : new ValueTask(_disposeCompletion.Task);
        }
    }

    private sealed class ManualCircuitBreaker(string endpoint) : IEndpointCircuitBreaker
    {
        private TaskCompletionSource<CircuitStateChange> _signal = CreateSignal();

        public event Action<CircuitStateChange>? StateChanged;
        public string Endpoint { get; } = endpoint;
        public CircuitState State { get; private set; }
        public void RecordSuccess() { }
        public void RecordFailure(Exception exception) { }

        private readonly TaskCompletionSource _armedWhileOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when a state-change wait is armed while the circuit is Open.</summary>
        public Task ArmedWhileOpen => _armedWhileOpen.Task;

        public Task<CircuitStateChange> WaitForStateChangeAsync(CancellationToken cancellationToken)
        {
            var wait = _signal.Task.WaitAsync(cancellationToken);
            if (State == CircuitState.Open)
            {
                _armedWhileOpen.TrySetResult();
            }

            return wait;
        }

        public void TransitionTo(CircuitState state)
        {
            var change = new CircuitStateChange(Endpoint, State, state, "test", DateTimeOffset.UtcNow);
            State = state;
            var signal = _signal;
            _signal = CreateSignal();
            signal.TrySetResult(change);
            StateChanged?.Invoke(change);
        }

        private static TaskCompletionSource<CircuitStateChange> CreateSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class RecordingLogger : ILogger<NimBusReceiverHostedService>
    {
        private int _warningCalls;

        public int WarningCalls => Volatile.Read(ref _warningCalls);
        public Exception? LastWarningException { get; private set; }
        public System.Collections.Concurrent.ConcurrentQueue<Exception?> WarningExceptions { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<string> WarningMessages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
            {
                return;
            }

            LastWarningException = exception;
            WarningExceptions.Enqueue(exception);
            WarningMessages.Enqueue(formatter(state, exception));
            Interlocked.Increment(ref _warningCalls);
        }
    }

    private sealed class RecordingServiceBusSessionProcessor : ServiceBusSessionProcessor
    {
        private TaskCompletionSource? _stopCompletion;

        public RecordingServiceBusSessionProcessor(
            ServiceBusClient client,
            string topicName,
            string subscriptionName,
            ServiceBusSessionProcessorOptions options)
            : base(client, topicName, subscriptionName, options)
        {
        }

        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public bool CancelStop { get; set; }
        public Exception? StartException { get; set; }
        public Exception? StopException { get; set; }

        /// <summary>The task the last <see cref="StopProcessingAsync"/> call returned.</summary>
        public Task? StopTask { get; private set; }

        /// <summary>Whether the token handed to the last stop was already cancelled when it was called.</summary>
        public bool StopTokenWasCancelled { get; private set; }

        /// <summary>
        /// Drives the processor's real message callback, as a received message would. Like the
        /// real processor, a stop does not complete until the callbacks raised here have returned.
        /// </summary>
        public async Task RaiseMessageAsync()
        {
            var callback = OnProcessSessionMessageAsync(new ProcessSessionMessageEventArgs(
                ServiceBusModelFactory.ServiceBusReceivedMessage(sessionId: "session-1"),
                receiver: null!,
                CancellationToken.None));
            _inFlightCallbacks.TryAdd(callback, 0);
            try
            {
                await callback;
            }
            finally
            {
                _inFlightCallbacks.TryRemove(callback, out _);
            }
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte> _inFlightCallbacks = new();

        public void BlockStop()
        {
            _stopCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseStop()
        {
            _stopCompletion?.TrySetResult();
        }

        public override Task StartProcessingAsync(CancellationToken cancellationToken = default)
        {
            StartCalls++;
            return StartException is null ? Task.CompletedTask : Task.FromException(StartException);
        }

        public override Task StopProcessingAsync(CancellationToken cancellationToken = default)
        {
            StopCalls++;
            StopTokenWasCancelled = cancellationToken.IsCancellationRequested;
            StopTask = StopProcessingCoreAsync(cancellationToken);
            return StopTask;
        }

        private Task StopProcessingCoreAsync(CancellationToken cancellationToken)
        {
            if (StopException is not null)
            {
                return Task.FromException(StopException);
            }

            if (CancelStop)
            {
                return Task.FromCanceled(cancellationToken);
            }

            var inFlight = _inFlightCallbacks.Keys.ToArray();
            if (inFlight.Length == 0)
            {
                return _stopCompletion?.Task ?? Task.CompletedTask;
            }

            return DrainAsync(_stopCompletion?.Task ?? Task.CompletedTask, inFlight);

            static async Task DrainAsync(Task stopCompletion, Task[] callbacks)
            {
                await stopCompletion;

                // The handler's own outcome is reported through the error callback, not the stop.
                await Task.WhenAll(callbacks).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }

    }

    private sealed class NoopServiceBusAdapter : IServiceBusAdapter
    {
        public Task Handle(ServiceBusReceivedMessage message, ServiceBusSessionMessageActions sessionActions, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task Handle(ServiceBusReceivedMessage message, ServiceBusMessageActions messageActions, ServiceBusSessionMessageActions sessionActions, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task Handle(ServiceBusReceivedMessage message, ServiceBusSessionReceiver sessionReceiver, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task Handle(ProcessSessionMessageEventArgs args, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
