#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Diagnostics;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Resolver;
using NimBus.SDK.Hosting;
using NimBus.ServiceBus;
using NimBus.ServiceBus.Provisioning;
using NimBus.ServiceBusEmulator.Tests;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Simulation;

namespace NimBus.WebApp.Tests.Simulation;

/// <summary>
/// The simulator end to end on the local Service Bus emulator: the real
/// <see cref="SimulationService"/> publishing from Storefront and hosting Billing and Warehouse,
/// with the Resolver hosted in-process over the in-memory message store. The emulator is a local
/// process and needs no secrets, so these run in the regular test pass.
/// </summary>
[TestClass]
[TestCategory("Emulator")]
public sealed class SimulationEmulatorTests
{
    public TestContext TestContext { get; set; } = null!;

    private const string WarehouseSession = "sim-StorefrontEndpoint-001";

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task Happy_path_completes_simulated_sessions_on_both_owned_endpoints()
    {
        await using var fixture = await Fixture.StartAsync();

        Assert.AreEqual(SimulationCommandStatus.Ok, (await fixture.Service.StartAsync()).Status);

        await WaitUntilAsync(
            async () => await fixture.CompletedSimulatedCountAsync(SimulationTestPlatform.Billing) > 0
                && await fixture.CompletedSimulatedCountAsync(SimulationTestPlatform.Warehouse) > 0,
            TimeSpan.FromSeconds(60),
            fixture.Describe);

        var stop = Stopwatch.StartNew();
        Assert.AreEqual(SimulationCommandStatus.Ok, (await fixture.Service.StopAsync()).Status);
        Assert.IsTrue(stop.Elapsed < TimeSpan.FromSeconds(fixture.Options.DrainSeconds + fixture.Options.StopDeadlineSeconds + 10),
            $"Stop took {stop.Elapsed}.");
        Assert.AreEqual(SimulationState.Stopped, fixture.Service.State);
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task Pause_freezes_publishing_and_leaves_the_backlog_until_resume()
    {
        await using var fixture = await Fixture.StartAsync();
        // A slow Billing handler behind a fast publisher guarantees a backlog at pause time.
        fixture.Configure(speed: 1, ratePerMinute: 200, billing: new SimulatedFailure { Mode = SimulatedFailureMode.Slow, LatencyMinMs = 1_500, LatencyMaxMs = 2_000 });
        await fixture.Service.StartAsync();
        await WaitUntilAsync(async () => (await fixture.Service.GetStatusAsync()).Counters.HandledOk >= 3, TimeSpan.FromSeconds(60), fixture.Describe);

        Assert.AreEqual(SimulationCommandStatus.Ok, (await fixture.Service.PauseAsync()).Status);
        Assert.AreEqual(SimulationState.Paused, fixture.Service.State);

        var published = (await fixture.Service.GetStatusAsync()).Counters.Published;
        var rows = await fixture.WaitForStableRowCountAsync();
        // Real time is unavoidable here: the claim is that, against a real broker, nothing is
        // published or tracked over a period. Nothing signals "a publish did not happen", and the
        // fixture runs on TimeProvider.System because the emulator and the Service Bus processors
        // (delivery, lock renewal, the slow handler's latency) live on real time; a fake clock would
        // freeze the end-to-end flow this test exercises. The window spans about ten publish
        // ticks at 200/min (one every 300 ms).
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.AreEqual(published, (await fixture.Service.GetStatusAsync()).Counters.Published, "Publishing must stop while paused.");
        Assert.AreEqual(rows, await fixture.RowCountAsync(), "No new tracking rows may appear while paused.");
        var backlog = await fixture.ActiveMessagesAsync(SimulationTestPlatform.Billing);
        Assert.IsTrue(backlog > 0, "Messages published before the pause stay in Billing's subscription.");

        var handledBefore = (await fixture.Service.GetStatusAsync()).Counters.HandledOk;
        Assert.AreEqual(SimulationCommandStatus.Ok, (await fixture.Service.StartAsync()).Status);
        await WaitUntilAsync(
            async () =>
            {
                var counters = (await fixture.Service.GetStatusAsync()).Counters;
                return counters.Published > published && counters.HandledOk > handledBefore;
            },
            TimeSpan.FromSeconds(60),
            fixture.Describe);

        await fixture.Service.StopAsync();
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task Resubmit_unblocks_a_failed_session_and_replays_its_deferred_messages()
    {
        await using var fixture = await Fixture.StartAsync();
        // Every Warehouse delivery on one session fails, exhausts the simulator's three
        // retries and blocks the session; later messages on it are deferred.
        fixture.Configure(speed: 1, ratePerMinute: 120, warehouse: new SimulatedFailure
        {
            Mode = SimulatedFailureMode.Random,
            Rate = 100,
            SessionPattern = WarehouseSession,
            ExceptionMessage = "simulated warehouse outage",
        });
        await fixture.Service.StartAsync();

        await WaitUntilAsync(
            async () =>
            {
                var events = await fixture.SessionEventsAsync(SimulationTestPlatform.Warehouse, WarehouseSession);
                var exhausted = (await fixture.Service.GetStatusAsync()).Recent.Any(d =>
                    d.EndpointId == SimulationTestPlatform.Warehouse && d.SessionId == WarehouseSession
                    && d.Attempt == SimulationLimits.SimulatorMaxRetries + 1);
                return exhausted
                    && events.Any(e => e.ResolutionStatus == ResolutionStatus.Failed)
                    && events.Any(e => e.ResolutionStatus == ResolutionStatus.Deferred);
            },
            TimeSpan.FromSeconds(90),
            fixture.Describe);

        // Stop new traffic and heal Warehouse, then resubmit like the WebApp does.
        fixture.Configure(speed: 1, ratePerMinute: 120, publishersEnabled: false);
        var failed = (await fixture.SessionEventsAsync(SimulationTestPlatform.Warehouse, WarehouseSession))
            .Where(e => e.ResolutionStatus == ResolutionStatus.Failed)
            .ToList();
        var manager = new ManagerClient(fixture.Client);
        foreach (var failedEvent in failed)
        {
            var errorResponse = await fixture.Store.GetFailedMessage(failedEvent.EventId, SimulationTestPlatform.Warehouse);
            Assert.IsNotNull(errorResponse, $"No failed message stored for {failedEvent.EventId}.");
            await manager.Resubmit(errorResponse, SimulationTestPlatform.Warehouse, errorResponse.EventTypeId,
                errorResponse.MessageContent.EventContent!.EventJson!);
        }

        await WaitUntilAsync(
            async () =>
            {
                var events = await fixture.SessionEventsAsync(SimulationTestPlatform.Warehouse, WarehouseSession);
                return events.Count >= 2 && events.All(e => e.ResolutionStatus == ResolutionStatus.Completed);
            },
            TimeSpan.FromSeconds(60),
            fixture.Describe);

        await fixture.Service.StopAsync();
    }

    /// <summary>
    /// Operations → Session state reads the state the real pipeline writes: a session blocked by
    /// a failed event, with later events parked behind it, shows its blocking event, deferred
    /// count and parked messages, and the guarded actions treat it as in use.
    /// </summary>
    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task Session_state_lookup_reads_a_session_the_pipeline_blocked()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Configure(speed: 1, ratePerMinute: 120, warehouse: new SimulatedFailure
        {
            Mode = SimulatedFailureMode.Random,
            Rate = 100,
            SessionPattern = WarehouseSession,
            ExceptionMessage = "simulated warehouse outage",
        });
        await fixture.Service.StartAsync();
        await WaitUntilAsync(
            async () =>
            {
                var events = await fixture.SessionEventsAsync(SimulationTestPlatform.Warehouse, WarehouseSession);
                return events.Any(e => e.ResolutionStatus == ResolutionStatus.Failed)
                    && events.Any(e => e.ResolutionStatus == ResolutionStatus.Deferred);
            },
            TimeSpan.FromSeconds(90),
            fixture.Describe);
        Assert.AreEqual(SimulationCommandStatus.Ok, (await fixture.Service.StopAsync()).Status);

        var sessions = new SessionStateService(fixture.Client, fixture.Store, NullLogger<SessionStateService>.Instance);
        // The Resolver records parked events asynchronously, so let the store catch up with the
        // session state before comparing the two.
        NimBus.WebApp.ManagementApi.SessionStateView view = null!;
        await WaitUntilAsync(
            async () =>
            {
                view = await sessions.GetAsync(SimulationTestPlatform.Warehouse, WarehouseSession);
                return !view.Locked && view.DeferredCount > 0
                    && view.StoreDeferredCount == view.DeferredCount
                    && view.DeferredSubscriptionCount == view.DeferredCount;
            },
            TimeSpan.FromSeconds(30),
            async () => $"Last view: {view?.StateJson} store deferred {view?.StoreDeferredCount}, Deferred subscription {view?.DeferredSubscriptionCount}. {await fixture.Describe()}");

        var events = await fixture.SessionEventsAsync(SimulationTestPlatform.Warehouse, WarehouseSession);
        Assert.IsTrue(view.Readable, view.StateJson);
        Assert.IsTrue(view.Blocked, view.StateJson);
        var blocking = events.SingleOrDefault(e => e.EventId == view.BlockedByEventId);
        Assert.IsNotNull(blocking, $"The blocking event {view.BlockedByEventId} isn't stored on the session.");
        Assert.AreEqual(ResolutionStatus.Failed, blocking.ResolutionStatus);
        Assert.AreEqual(nameof(ResolutionStatus.Failed), view.BlockingEventStatus);
        Assert.AreEqual(events.Count(e => e.ResolutionStatus == ResolutionStatus.Deferred), view.DeferredCount, view.StateJson);
        Assert.IsTrue(view.HasUnreplayedMessages);

        // The guarded actions see a session in use: cleanup won't touch it, and marking its
        // parked messages replayed is refused while they still wait.
        var preview = await sessions.PreviewCleanupAsync(SimulationTestPlatform.Warehouse,
            new NimBus.WebApp.ManagementApi.SessionCleanupPreviewRequest { IncludeStaleBlocks = true });
        Assert.AreEqual(NimBus.WebApp.ManagementApi.SessionCleanupCandidateClassification.InUse,
            preview.Sessions.Single(s => s.SessionId == WarehouseSession).Classification);
        var markReplayed = await sessions.ChangeAsync(SimulationTestPlatform.Warehouse, WarehouseSession,
            new NimBus.WebApp.ManagementApi.SessionStateChangeRequest
            {
                Action = NimBus.WebApp.ManagementApi.SessionStateChangeRequestAction.MarkReplayed,
                ExpectedVersion = view.StateVersion,
            },
            _ => Task.CompletedTask);
        Assert.AreEqual(SessionStateChangeStatus.Invalid, markReplayed.Status);
        Assert.AreEqual(view.StateVersion, (await sessions.GetAsync(SimulationTestPlatform.Warehouse, WarehouseSession)).StateVersion,
            "A refused action leaves the state as it was.");
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task Stop_drains_in_flight_deliveries_and_leaves_nothing_locked()
    {
        // Each delivery attempt gets a consumer span, which says how its message was settled.
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NimBusInstrumentation.ConsumerActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);

        await using var fixture = await Fixture.StartAsync();
        fixture.Configure(speed: 1, ratePerMinute: 120, billing: new SimulatedFailure { Mode = SimulatedFailureMode.Slow, LatencyMinMs = 1_500, LatencyMaxMs = 2_500 });

        // Billing's deliveries stay in the handler until its drain has begun, so they can't end before
        // the stop. Another endpoint's delivery says nothing about Billing's drain.
        fixture.Time.HoldBilling();
        await fixture.Service.StartAsync(TestContext.CancellationToken).WaitAsync(TestContext.CancellationToken);
        await WaitUntilAsync(() => Task.FromResult(fixture.Time.Held.Count > 0), TimeSpan.FromSeconds(60), fixture.Describe);

        var held = fixture.Time.Held.Count;
        Assert.IsTrue(fixture.Service.InFlightDeliveries >= held, "The service must count the deliveries inside a handler.");
        var stopRequestedAt = DateTimeOffset.UtcNow;
        var stop = fixture.Service.StopAsync();
        IReadOnlyList<Activity> inFlightAtStop;
        try
        {
            await Task.WhenAny(fixture.Hosts.BillingDrain, stop).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.IsTrue(
                fixture.Hosts.BillingDrain.IsCompleted && !(await fixture.Hosts.BillingDrain).IsCompleted,
                "Stop must wait in Billing's drain while its deliveries are in flight.");
            inFlightAtStop = fixture.Time.Held; // Also those that came in after the stop was requested.
        }
        finally
        {
            fixture.Time.Release();
        }

        Assert.AreEqual(SimulationCommandStatus.Ok, (await stop.WaitAsync(TestContext.CancellationToken)).Status);
        Assert.IsFalse(fixture.Hosts.BillingDrainCutShort, "Stop must not stop Billing before its drain has finished.");

        var status = await fixture.Service.GetStatusAsync();
        Assert.IsTrue(
            status.Recent.Any(d => d.EndpointId == SimulationTestPlatform.Billing && d.Outcome == SimulatedDeliveryOutcome.Completed && d.At > stopRequestedAt),
            "A delivery in flight at Stop must complete during the drain.");
        Assert.AreEqual(0, fixture.Service.InFlightDeliveries, "Nothing may still be inside a handler after Stop.");

        var waiting = await fixture.TakeEverySessionAsync();
        foreach (var delivery in inFlightAtStop)
        {
            var messageId = delivery.GetTagItem(MessagingAttributes.MessageId) as string;
            Assert.AreEqual(ConsumerOutcome.Completed, delivery.GetTagItem(MessagingAttributes.NimBusOutcome), $"Delivery of {messageId}, in flight at Stop.");
            Assert.AreEqual(1, fixture.Time.Handled.Count(a => Equals(a.GetTagItem(MessagingAttributes.MessageId), messageId)), $"Deliveries of {messageId}.");
            Assert.IsFalse(waiting.Contains((SimulationTestPlatform.Billing, messageId!)), $"{messageId} is still in the subscription after Stop.");
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, Func<Task<string>> describe)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed > timeout)
                Assert.Fail($"Timed out after {timeout}. {await describe()}");
            await Task.Delay(250);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly EmulatorProcess _emulator;
        private readonly ServiceProvider _resolverServices;
        private readonly NimBusReceiverHostedService _resolverReceiver;
        private readonly ServiceBusAdministrationClient _admin;

        private Fixture(
            EmulatorProcess emulator,
            ServiceBusClient client,
            InMemoryMessageStore store,
            ServiceProvider resolverServices,
            NimBusReceiverHostedService resolverReceiver,
            SimulationOptions options,
            SimulationService service,
            DrainObservingHostFactory hosts,
            HoldingTimeProvider time)
        {
            _emulator = emulator;
            Client = client;
            Store = store;
            _resolverServices = resolverServices;
            _resolverReceiver = resolverReceiver;
            Options = options;
            Service = service;
            Hosts = hosts;
            Time = time;
            _admin = new ServiceBusAdministrationClient(emulator.ConnectionString);
        }

        public ServiceBusClient Client { get; }

        public InMemoryMessageStore Store { get; }

        public SimulationOptions Options { get; }

        public SimulationService Service { get; }

        public HoldingTimeProvider Time { get; }

        public DrainObservingHostFactory Hosts { get; }

        public static async Task<Fixture> StartAsync()
        {
            var emulator = await EmulatorProcess.StartAsync();
            try
            {
                using var provisioning = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                await new ServiceBusTopologyProvisioner(emulator.ConnectionString, SimulationTestPlatform.Create, _ => { })
                    .ApplyAsync(provisioning.Token);

                var client = new ServiceBusClient(emulator.ConnectionString);
                var store = new InMemoryMessageStore();

                // The Resolver, hosted the way samples/AspirePubSub/AspirePubSub.ResolverWorker does.
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new[]
                    {
                        new KeyValuePair<string, string?>("ResolverId", "Resolver"),
                        new KeyValuePair<string, string?>("ConnectionStrings:servicebus", emulator.ConnectionString),
                    })
                    .Build();
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddSingleton<IConfiguration>(configuration);
                services.AddSingleton<IMessageTrackingStore>(store);
                services.AddResolver();
                var resolverServices = services.BuildServiceProvider();
                var resolverReceiver = new NimBusReceiverHostedService(
                    resolverServices.GetRequiredService<ServiceBusClient>(),
                    resolverServices.GetRequiredService<IServiceBusAdapter>(),
                    new NimBusReceiverOptions { TopicName = "Resolver", SubscriptionName = "Resolver", MaxConcurrentSessions = 8 },
                    NullLogger<NimBusReceiverHostedService>.Instance);
                await resolverReceiver.StartAsync(provisioning.Token);

                var options = new SimulationOptions
                {
                    EnabledByDefault = true,
                    OwnedEndpoints = new List<string> { SimulationTestPlatform.Billing, SimulationTestPlatform.Warehouse },
                    SessionPoolSize = 4,
                    DrainSeconds = 15,
                    PauseDeadlineSeconds = 10,
                    StopDeadlineSeconds = 10,
                };
                var simulationConfiguration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new[] { new KeyValuePair<string, string?>("Environment", "dev") })
                    .Build();
                var hosts = new DrainObservingHostFactory(new SimulatedEndpointHostFactory(client, NullLoggerFactory.Instance, TimeProvider.System));
                var time = new HoldingTimeProvider();
                var service = new SimulationService(
                    SimulationTestPlatform.Create(),
                    Microsoft.Extensions.Options.Options.Create(options),
                    simulationConfiguration,
                    hosts,
                    new ServiceBusSimulationPublisherFactory(client),
                    new FakePayloadSimulationEventFactory(new FakeEventPayloadGenerator()),
                    time,
                    NullLoggerFactory.Instance);

                return new Fixture(emulator, client, store, resolverServices, resolverReceiver, options, service, hosts, time);
            }
            catch
            {
                await emulator.DisposeAsync();
                throw;
            }
        }

        /// <summary>Replaces the config: Storefront's types at one rate, and the two owned failure modes.</summary>
        public void Configure(double speed, int ratePerMinute, SimulatedFailure? billing = null, SimulatedFailure? warehouse = null, bool publishersEnabled = true)
        {
            var config = Service.Config with
            {
                Speed = speed,
                Publishers = Service.Config.Publishers
                    .Select(p => p with { EventTypes = p.EventTypes.Select(e => e with { Enabled = publishersEnabled, RatePerMinute = ratePerMinute }).ToList() })
                    .ToList(),
                Subscribers = new[]
                {
                    new SimulationSubscriberConfig(SimulationTestPlatform.Billing, billing ?? new SimulatedFailure()),
                    new SimulationSubscriberConfig(SimulationTestPlatform.Warehouse, warehouse ?? new SimulatedFailure()),
                },
            };
            var result = Service.UpdateConfig(config);
            Assert.AreEqual(SimulationCommandStatus.Ok, result.Status, string.Join("\n", result.Errors));
        }

        public async Task<List<UnresolvedEvent>> SessionEventsAsync(string endpointId, string sessionId) =>
            (await Store.GetEventsByFilter(new EventFilter { EndPointId = endpointId, SessionId = sessionId }, null!, 10_000))
                .Events.Where(e => e.SessionId == sessionId).ToList();

        public async Task<int> CompletedSimulatedCountAsync(string endpointId) =>
            (await Store.GetCompletedEventsOnEndpoint(endpointId)).Count(e => e.SessionId?.StartsWith("sim-", StringComparison.Ordinal) == true);

        public async Task<int> RowCountAsync() =>
            (await Store.GetEventsByFilter(new EventFilter(), null!, 100_000)).Events.Count();

        public async Task<int> WaitForStableRowCountAsync()
        {
            var previous = -1;
            for (var probe = 0; probe < 40; probe++)
            {
                var current = await RowCountAsync();
                if (current == previous)
                    return current;
                previous = current;
                await Task.Delay(TimeSpan.FromSeconds(1));
            }

            Assert.Fail("Tracking rows kept changing after the pause.");
            return previous;
        }

        public async Task<long> ActiveMessagesAsync(string endpointId) =>
            (await _admin.GetSubscriptionRuntimePropertiesAsync(endpointId, endpointId)).Value.ActiveMessageCount;

        /// <summary>
        /// Takes every session of the pool on both endpoints, which fails for one that a receiver
        /// still holds, and returns the messages that wait in them.
        /// </summary>
        public async Task<HashSet<(string EndpointId, string MessageId)>> TakeEverySessionAsync()
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                return await TakeAsync(budget.Token).WaitAsync(budget.Token);
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                throw new TimeoutException("The sessions of the pool could not all be taken within 20 s after Stop.");
            }

            async Task<HashSet<(string EndpointId, string MessageId)>> TakeAsync(CancellationToken cancellationToken)
            {
                var waiting = new HashSet<(string EndpointId, string MessageId)>();
                foreach (var endpointId in new[] { SimulationTestPlatform.Billing, SimulationTestPlatform.Warehouse })
                {
                    for (var slot = 0; slot < Options.SessionPoolSize; slot++)
                    {
                        var sessionId = $"{Options.SessionPrefix}{SimulationTestPlatform.Storefront}-{slot:D3}";
                        try
                        {
                            var session = await Client.AcceptSessionAsync(endpointId, endpointId, sessionId, cancellationToken: cancellationToken);
                            foreach (var message in await session.PeekMessagesAsync(100, cancellationToken: cancellationToken))
                                waiting.Add((endpointId, message.MessageId));
                            await session.CloseAsync(cancellationToken);
                        }
                        catch (ServiceBusException e) when (e.Reason == ServiceBusFailureReason.SessionCannotBeLocked)
                        {
                            Assert.Fail($"Session {sessionId} on {endpointId} is still locked after Stop.");
                        }
                    }
                }

                return waiting;
            }
        }

        public async Task<string> Describe()
        {
            var status = await Service.GetStatusAsync();
            var rows = (await Store.GetEventsByFilter(new EventFilter(), null!, 100_000)).Events
                .GroupBy(e => $"{e.EndpointId}/{e.ResolutionStatus}")
                .Select(g => $"{g.Key}={g.Count()}");
            return $"State={status.State} Published={status.Counters.Published} HandledOk={status.Counters.HandledOk} " +
                $"HandlerErrors={status.Counters.HandlerErrors} PublishErrors={status.Counters.PublishErrors} " +
                $"Rows=[{string.Join(", ", rows)}]{Environment.NewLine}{_emulator.DumpOutput()[^Math.Min(4000, _emulator.DumpOutput().Length)..]}";
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await Service.ShutdownAsync(shutdown.Token);
                await _resolverReceiver.StopAsync(shutdown.Token);
            }
            finally
            {
                Service.Dispose();
                await Client.DisposeAsync();
                await _resolverServices.DisposeAsync();
                await _emulator.DisposeAsync();
            }
        }
    }

    /// <summary>Creates the real hosts and shows when Billing's drain has begun.</summary>
    private sealed class DrainObservingHostFactory(ISimulatedEndpointHostFactory inner) : ISimulatedEndpointHostFactory
    {
        private readonly TaskCompletionSource<Task> _billingDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes once the real drain has been entered; its result is that drain.</summary>
        public Task<Task> BillingDrain => _billingDrain.Task;

        /// <summary>Whether Billing was stopped while its drain was still waiting and had time left.</summary>
        public bool BillingDrainCutShort { get; private set; }

        public ISimulatedEndpointHost Create(string endpointId, IReadOnlyCollection<string> eventTypeIds, SimulatedHandlerBehavior behavior)
        {
            var host = inner.Create(endpointId, eventTypeIds, behavior);
            return endpointId == SimulationTestPlatform.Billing ? new Host(host, this) : host;
        }

        private sealed class Host(ISimulatedEndpointHost inner, DrainObservingHostFactory observed) : ISimulatedEndpointHost
        {
            private Func<bool> _draining = () => false;

            public string EndpointId => inner.EndpointId;

            public Task StartAsync(CancellationToken cancellationToken) => inner.StartAsync(cancellationToken);

            public Task DrainAsync(TimeSpan maxDuration, CancellationToken cancellationToken)
            {
                var drain = inner.DrainAsync(maxDuration, cancellationToken);
                var watch = Stopwatch.StartNew();
                _draining = () => !drain.IsCompleted && watch.Elapsed < maxDuration - TimeSpan.FromSeconds(1);
                observed._billingDrain.TrySetResult(drain);
                return drain;
            }

            public Task StopAsync(CancellationToken cancellationToken)
            {
                observed.BillingDrainCutShort = _draining();
                return inner.StopAsync(cancellationToken);
            }
        }
    }

    /// <summary>
    /// The system clock, except that between <see cref="HoldBilling"/> and <see cref="Release"/> the
    /// delay of Billing's slow handler does not start, so its deliveries stay in flight.
    /// </summary>
    private sealed class HoldingTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<(ITimer Timer, TimeSpan Delay, Activity Delivery)> _held = new();
        private readonly List<Activity> _handled = new();
        private bool _holding;

        /// <summary>The deliveries held in the handler now.</summary>
        public IReadOnlyList<Activity> Held
        {
            get { lock (_lock) { return _held.Select(h => h.Delivery).ToList(); } }
        }

        /// <summary>Every delivery that reached Billing's slow handler, held or not.</summary>
        public IReadOnlyList<Activity> Handled
        {
            get { lock (_lock) { return _handled.ToList(); } }
        }

        public void HoldBilling()
        {
            lock (_lock) { _holding = true; }
        }

        public void Release()
        {
            lock (_lock)
            {
                _holding = false;
                foreach (var (timer, delay, _) in _held)
                    timer.Change(delay, Timeout.InfiniteTimeSpan);
                _held.Clear();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_lock)
            {
                var delivery = Activity.Current;
                if (delivery is null || !SimulationTestPlatform.Billing.Equals(delivery.GetTagItem(MessagingAttributes.DestinationName)))
                    return base.CreateTimer(callback, state, dueTime, period);

                _handled.Add(delivery);
                if (!_holding)
                    return base.CreateTimer(callback, state, dueTime, period);

                var timer = base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
                _held.Add((timer, dueTime, delivery));
                return timer;
            }
        }
    }
}
