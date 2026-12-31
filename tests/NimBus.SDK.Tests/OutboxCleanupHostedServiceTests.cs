#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Outbox;
using NimBus.SDK.Extensions;
using NimBus.SDK.Hosting;

namespace NimBus.SDK.Tests;

[TestClass]
public sealed class OutboxCleanupHostedServiceTests
{
    private static readonly DateTimeOffset ClockStart = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    [TestMethod]
    public void Options_defaults_and_bounds_match_contract()
    {
        var options = new OutboxCleanupOptions();

        Assert.AreEqual(TimeSpan.FromHours(1), options.CleanupInterval);
        Assert.AreEqual(TimeSpan.FromDays(7), options.RetentionPeriod);
        Assert.AreEqual(TimeSpan.FromMilliseconds(1), OutboxCleanupOptions.MinCleanupInterval);
        Assert.AreEqual(TimeSpan.FromDays(49), OutboxCleanupOptions.MaxCleanupInterval);
        Assert.AreEqual(TimeSpan.FromHours(1), OutboxCleanupOptions.MinRetentionPeriod);
        Assert.AreEqual(TimeSpan.FromDays(3650), OutboxCleanupOptions.MaxRetentionPeriod);
        options.Validate();
    }

    [TestMethod]
    [DataRow(1, 60)]
    [DataRow(49 * 24 * 60 * 60 * 1000L, 3650 * 24 * 60)]
    public void Options_accept_boundary_values(long intervalMs, int retentionMinutes)
    {
        var options = new OutboxCleanupOptions
        {
            CleanupInterval = TimeSpan.FromMilliseconds(intervalMs),
            RetentionPeriod = TimeSpan.FromMinutes(retentionMinutes),
        };

        options.Validate();
    }

    [TestMethod]
    [DataRow(0L)]
    [DataRow(-1L)]
    [DataRow(1L)] // 1 tick < 1 ms
    public void Options_reject_cleanup_interval_below_minimum(long ticks)
    {
        var options = new OutboxCleanupOptions { CleanupInterval = TimeSpan.FromTicks(ticks) };

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => options.Validate());
    }

    [TestMethod]
    public void Options_reject_cleanup_interval_above_maximum()
    {
        var options = new OutboxCleanupOptions
        {
            CleanupInterval = OutboxCleanupOptions.MaxCleanupInterval + TimeSpan.FromMilliseconds(1),
        };

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => options.Validate());
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-60)]
    [DataRow(59)]
    public void Options_reject_retention_period_below_one_hour_floor(int minutes)
    {
        var options = new OutboxCleanupOptions { RetentionPeriod = TimeSpan.FromMinutes(minutes) };

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => options.Validate());
    }

    [TestMethod]
    public void Options_reject_retention_period_above_maximum()
    {
        var options = new OutboxCleanupOptions
        {
            RetentionPeriod = OutboxCleanupOptions.MaxRetentionPeriod + TimeSpan.FromSeconds(1),
        };

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => options.Validate());
    }

    [TestMethod]
    public async Task Tick_purges_dispatched_rows_with_configured_age_and_logs_information()
    {
        var clock = new ManualTimeProvider(ClockStart);
        var cleanup = new ScriptedOutboxCleanup { NextResult = 42 };
        var logger = new CapturingLogger();
        var options = new OutboxCleanupOptions
        {
            CleanupInterval = TimeSpan.FromMinutes(15),
            RetentionPeriod = TimeSpan.FromDays(3),
        };
        using var sut = new OutboxCleanupHostedService(cleanup, options, clock, logger);

        await sut.StartAsync(CancellationToken.None);
        await clock.FireTimerAsync();
        await logger.WaitForAsync(e => e.Level == LogLevel.Information, 1);
        await sut.StopAsync(CancellationToken.None);

        Assert.HasCount(1, cleanup.Calls);
        Assert.AreEqual(TimeSpan.FromDays(3), cleanup.Calls[0]);
        Assert.AreEqual(TimeSpan.FromMinutes(15), clock.LastPeriod);
        Assert.IsFalse(logger.Entries.Any(e => e.Level == LogLevel.Warning));
        var info = logger.Entries.Single(e => e.Level == LogLevel.Information);
        Assert.AreEqual(42, Convert.ToInt32(info.Value("PurgedMessageCount"), CultureInfo.InvariantCulture));
    }

    [TestMethod]
    public async Task Empty_purge_logs_debug_only()
    {
        var clock = new ManualTimeProvider(ClockStart);
        var cleanup = new ScriptedOutboxCleanup { NextResult = 0 };
        var logger = new CapturingLogger();
        using var sut = new OutboxCleanupHostedService(cleanup, new OutboxCleanupOptions(), clock, logger);

        await sut.StartAsync(CancellationToken.None);
        await clock.FireTimerAsync();
        await logger.WaitForAsync(e => e.Level == LogLevel.Debug, 1);
        await sut.StopAsync(CancellationToken.None);

        Assert.HasCount(1, cleanup.Calls);
        Assert.IsFalse(logger.Entries.Any(e => e.Level == LogLevel.Information));
        Assert.IsFalse(logger.Entries.Any(e => e.Level == LogLevel.Warning));
    }

    [TestMethod]
    public async Task Purge_failure_is_logged_and_retried_on_next_tick()
    {
        var clock = new ManualTimeProvider(ClockStart);
        var cleanup = new ScriptedOutboxCleanup { FailFirstCall = true, NextResult = 5 };
        var logger = new CapturingLogger();
        using var sut = new OutboxCleanupHostedService(cleanup, new OutboxCleanupOptions(), clock, logger);

        await sut.StartAsync(CancellationToken.None);
        await clock.FireTimerAsync();
        await logger.WaitForAsync(e => e.Level == LogLevel.Warning, 1);

        await clock.FireTimerAsync();
        await logger.WaitForAsync(e => e.Level == LogLevel.Information, 1);
        await sut.StopAsync(CancellationToken.None);

        Assert.HasCount(2, cleanup.Calls);
        Assert.AreEqual(1, logger.Entries.Count(e => e.Level == LogLevel.Warning));
        Assert.IsNotNull(logger.Entries.Single(e => e.Level == LogLevel.Warning).Exception);
    }

    [TestMethod]
    public async Task Stop_cancels_in_progress_purge_without_warning()
    {
        var clock = new ManualTimeProvider(ClockStart);
        var cleanup = new ScriptedOutboxCleanup { BlockUntilCancelled = true };
        var logger = new CapturingLogger();
        using var sut = new OutboxCleanupHostedService(cleanup, new OutboxCleanupOptions(), clock, logger);

        await sut.StartAsync(CancellationToken.None);
        await clock.FireTimerAsync();
        await cleanup.PurgeStarted.WaitAsync(WaitTimeout);
        await sut.StopAsync(CancellationToken.None).WaitAsync(WaitTimeout);

        Assert.IsTrue(cleanup.ObservedCancellation);
        Assert.IsFalse(logger.Entries.Any(e => e.Level == LogLevel.Warning));
    }

    [TestMethod]
    public async Task Purge_runs_outside_ambient_TransactionScope()
    {
        var clock = new ManualTimeProvider(ClockStart);
        var cleanup = new ScriptedOutboxCleanup { NextResult = 1 };
        var logger = new CapturingLogger();
        using var sut = new OutboxCleanupHostedService(cleanup, new OutboxCleanupOptions(), clock, logger);
        using var stopping = new CancellationTokenSource();

        // Enter ExecuteAsync while an ambient TransactionScope is active on this async flow.
        Task execute;
        using (var scope = new TransactionScope(TransactionScopeOption.Required, TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.IsNotNull(Transaction.Current);
            execute = (Task)typeof(OutboxCleanupHostedService)
                .GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(sut, [stopping.Token])!;
            await clock.FireTimerAsync();
            await logger.WaitForAsync(e => e.Level == LogLevel.Information, 1);
            await stopping.CancelAsync();
            await execute.WaitAsync(WaitTimeout);
            scope.Complete();
        }

        Assert.HasCount(1, cleanup.ObservedAmbientTransactions);
        Assert.IsNull(cleanup.ObservedAmbientTransactions[0], "Cleanup must suppress any ambient TransactionScope.");
    }

    [TestMethod]
    public async Task Mutating_options_after_construction_does_not_affect_running_service()
    {
        var clock = new ManualTimeProvider(ClockStart);
        var cleanup = new ScriptedOutboxCleanup { NextResult = 1 };
        var logger = new CapturingLogger();
        var options = new OutboxCleanupOptions
        {
            CleanupInterval = TimeSpan.FromMinutes(30),
            RetentionPeriod = TimeSpan.FromHours(2),
        };
        using var sut = new OutboxCleanupHostedService(cleanup, options, clock, logger);

        options.CleanupInterval = TimeSpan.FromHours(12);
        options.RetentionPeriod = TimeSpan.FromDays(90);

        await sut.StartAsync(CancellationToken.None);
        await clock.FireTimerAsync();
        await logger.WaitForAsync(e => e.Level == LogLevel.Information, 1);
        await sut.StopAsync(CancellationToken.None);

        Assert.AreEqual(TimeSpan.FromMinutes(30), clock.LastPeriod);
        Assert.AreEqual(TimeSpan.FromHours(2), cleanup.Calls[0]);
    }

    [TestMethod]
    public void AddNimBusOutboxDispatcher_alone_does_not_register_cleanup_hosted_service()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ServiceBusClient("Endpoint=sb://localhost/;SharedAccessKeyName=test;SharedAccessKey=dGVzdA=="));
        services.AddSingleton(sp => new OutboxDispatcherSender(sp.GetRequiredService<ServiceBusClient>().CreateSender("ep")));
        services.AddSingleton<IOutbox>(new OutboxWithCleanup());
        services.AddNimBusOutboxDispatcher();

        using var provider = services.BuildServiceProvider();
        Assert.AreEqual(0, provider.GetServices<IHostedService>().OfType<OutboxCleanupHostedService>().Count());
    }

    [TestMethod]
    public async Task Default_registration_works_in_both_orders_for_IOutboxCleanup_and_IOutbox()
    {
        await AssertDefaultRegistrationResolvesAsync(registerOutboxFirst: true, registerAsCleanupInterface: true);
        await AssertDefaultRegistrationResolvesAsync(registerOutboxFirst: false, registerAsCleanupInterface: true);
        await AssertDefaultRegistrationResolvesAsync(registerOutboxFirst: true, registerAsCleanupInterface: false);
        await AssertDefaultRegistrationResolvesAsync(registerOutboxFirst: false, registerAsCleanupInterface: false);
    }

    private static async Task AssertDefaultRegistrationResolvesAsync(bool registerOutboxFirst, bool registerAsCleanupInterface)
    {
        var clock = new ManualTimeProvider(ClockStart);
        var outbox = new OutboxWithCleanup { NextResult = 3 };
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);

        void RegisterOutbox()
        {
            if (registerAsCleanupInterface)
                services.AddSingleton<IOutboxCleanup>(outbox);
            else
                services.AddSingleton<IOutbox>(outbox);
        }

        if (registerOutboxFirst)
        {
            RegisterOutbox();
            services.AddNimBusOutboxCleanup(o => o.RetentionPeriod = TimeSpan.FromHours(6));
        }
        else
        {
            services.AddNimBusOutboxCleanup(o => o.RetentionPeriod = TimeSpan.FromHours(6));
            RegisterOutbox();
        }

        using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().OfType<OutboxCleanupHostedService>().ToList();
        Assert.HasCount(1, hosted);

        await hosted[0].StartAsync(CancellationToken.None);
        await clock.FireTimerAsync();
        await WaitUntilAsync(() => outbox.Calls.Count == 1);
        await hosted[0].StopAsync(CancellationToken.None);

        Assert.AreEqual(TimeSpan.FromHours(6), outbox.Calls[0]);
    }

    [TestMethod]
    public void Default_registration_fails_fast_when_no_outbox_is_registered()
    {
        var services = new ServiceCollection();
        services.AddNimBusOutboxCleanup();

        using var provider = services.BuildServiceProvider();
        var ex = Assert.ThrowsExactly<InvalidOperationException>(
            () => provider.GetServices<IHostedService>().ToList());

        StringAssert.Contains(ex.Message, nameof(IOutboxCleanup), StringComparison.Ordinal);
    }

    [TestMethod]
    public void Default_registration_fails_fast_when_IOutbox_does_not_implement_IOutboxCleanup()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOutbox>(new OutboxWithoutCleanup());
        services.AddNimBusOutboxCleanup();

        using var provider = services.BuildServiceProvider();
        var ex = Assert.ThrowsExactly<InvalidOperationException>(
            () => provider.GetServices<IHostedService>().ToList());

        StringAssert.Contains(ex.Message, nameof(OutboxWithoutCleanup), StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, nameof(IOutboxCleanup), StringComparison.Ordinal);
    }

    [TestMethod]
    public void Registration_validates_options_eagerly()
    {
        var services = new ServiceCollection();
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => services.AddNimBusOutboxCleanup(o => o.RetentionPeriod = TimeSpan.FromMinutes(30)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => services.AddNimBusOutboxCleanup(o => o.RetentionPeriod = TimeSpan.FromDays(3651)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => services.AddNimBusOutboxCleanup(o => o.CleanupInterval = TimeSpan.Zero));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => services.AddNimBusOutboxCleanup(_ => new ScriptedOutboxCleanup(), o => o.RetentionPeriod = TimeSpan.FromDays(3651)));
    }

    [TestMethod]
    public void Default_registration_called_twice_registers_one_hosted_service()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxCleanup>(new ScriptedOutboxCleanup());
        var secondCallbackInvoked = false;
        services.AddNimBusOutboxCleanup();
        services.AddNimBusOutboxCleanup(o =>
        {
            secondCallbackInvoked = true;
            o.RetentionPeriod = TimeSpan.Zero; // discarded because marker is already present
        });

        using var provider = services.BuildServiceProvider();
        Assert.IsFalse(secondCallbackInvoked, "A repeated default registration must check the marker before invoking the callback.");
        Assert.AreEqual(1, provider.GetServices<IHostedService>().OfType<OutboxCleanupHostedService>().Count());
    }

    [TestMethod]
    public async Task Factory_overload_runs_multiple_outboxes_with_distinct_captured_options()
    {
        var clock = new ManualTimeProvider(ClockStart);
        var first = new ScriptedOutboxCleanup { NextResult = 1 };
        var second = new ScriptedOutboxCleanup { NextResult = 2 };

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddKeyedSingleton<IOutboxCleanup>("orders", first);
        services.AddKeyedSingleton<IOutboxCleanup>("billing", second);
        services.AddNimBusOutboxCleanup(
            sp => sp.GetRequiredKeyedService<IOutboxCleanup>("orders"),
            o => o.RetentionPeriod = TimeSpan.FromHours(2));
        services.AddNimBusOutboxCleanup(
            sp => sp.GetRequiredKeyedService<IOutboxCleanup>("billing"),
            o => o.RetentionPeriod = TimeSpan.FromDays(14));

        using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().OfType<OutboxCleanupHostedService>().ToList();
        Assert.HasCount(2, hosted, "Factory registrations must not be dropped by TryAddEnumerable.");

        foreach (var h in hosted)
            await h.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => clock.TimerCount == 2);
        await clock.FireTimerAsync();
        await WaitUntilAsync(() => first.Calls.Count == 1 && second.Calls.Count == 1);
        foreach (var h in hosted)
            await h.StopAsync(CancellationToken.None);

        Assert.AreEqual(TimeSpan.FromHours(2), first.Calls[0]);
        Assert.AreEqual(TimeSpan.FromDays(14), second.Calls[0]);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Default_marker_does_not_block_factory_overload_in_either_order(bool defaultFirst)
    {
        var clock = new ManualTimeProvider(ClockStart);
        var primary = new ScriptedOutboxCleanup { NextResult = 1 };
        var secondary = new ScriptedOutboxCleanup { NextResult = 1 };

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IOutboxCleanup>(primary);

        if (defaultFirst)
        {
            services.AddNimBusOutboxCleanup(o => o.RetentionPeriod = TimeSpan.FromHours(3));
            services.AddNimBusOutboxCleanup(_ => secondary, o => o.RetentionPeriod = TimeSpan.FromHours(9));
        }
        else
        {
            services.AddNimBusOutboxCleanup(_ => secondary, o => o.RetentionPeriod = TimeSpan.FromHours(9));
            services.AddNimBusOutboxCleanup(o => o.RetentionPeriod = TimeSpan.FromHours(3));
        }

        using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().OfType<OutboxCleanupHostedService>().ToList();
        Assert.HasCount(2, hosted);

        foreach (var h in hosted)
            await h.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => clock.TimerCount == 2);
        await clock.FireTimerAsync();
        await WaitUntilAsync(() => primary.Calls.Count == 1 && secondary.Calls.Count == 1);
        foreach (var h in hosted)
            await h.StopAsync(CancellationToken.None);

        Assert.AreEqual(TimeSpan.FromHours(3), primary.Calls[0]);
        Assert.AreEqual(TimeSpan.FromHours(9), secondary.Calls[0]);
    }

    [TestMethod]
    public void Factory_overload_returning_null_throws_InvalidOperationException()
    {
        var services = new ServiceCollection();
        services.AddNimBusOutboxCleanup(_ => null!);

        using var provider = services.BuildServiceProvider();
        Assert.ThrowsExactly<InvalidOperationException>(
            () => provider.GetServices<IHostedService>().ToList());
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Timed out waiting for condition.");
            await Task.Delay(5);
        }
    }

    private class ScriptedOutboxCleanup : IOutboxCleanup
    {
        private readonly object _gate = new();
        private readonly List<TimeSpan> _calls = [];
        private readonly List<Transaction?> _ambientTransactions = [];
        private readonly TaskCompletionSource _purgeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int NextResult { get; set; }
        public bool FailFirstCall { get; set; }
        public bool BlockUntilCancelled { get; set; }
        public bool ObservedCancellation { get; private set; }
        public Task PurgeStarted => _purgeStarted.Task;

        public IReadOnlyList<TimeSpan> Calls
        {
            get { lock (_gate) return _calls.ToList(); }
        }

        public IReadOnlyList<Transaction?> ObservedAmbientTransactions
        {
            get { lock (_gate) return _ambientTransactions.ToList(); }
        }

        public async Task<int> PurgeDispatchedAsync(TimeSpan olderThan, CancellationToken cancellationToken = default)
        {
            int callNumber;
            lock (_gate)
            {
                _calls.Add(olderThan);
                _ambientTransactions.Add(Transaction.Current);
                callNumber = _calls.Count;
            }

            _purgeStarted.TrySetResult();

            if (FailFirstCall && callNumber == 1)
                throw new InvalidOperationException("transient SQL error");

            if (BlockUntilCancelled)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    ObservedCancellation = true;
                    throw;
                }
            }

            return NextResult;
        }
    }

    private sealed class OutboxWithCleanup : ScriptedOutboxCleanup, IOutbox
    {
        public Task StoreAsync(OutboxMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StoreBatchAsync(IEnumerable<OutboxMessage> messages, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<OutboxMessage>> GetPendingAsync(int batchSize, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OutboxMessage>>([]);
        public Task MarkAsDispatchedAsync(string messageId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkAsDispatchedAsync(IEnumerable<string> messageIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class OutboxWithoutCleanup : IOutbox
    {
        public Task StoreAsync(OutboxMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StoreBatchAsync(IEnumerable<OutboxMessage> messages, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<OutboxMessage>> GetPendingAsync(int batchSize, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OutboxMessage>>([]);
        public Task MarkAsDispatchedAsync(string messageId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkAsDispatchedAsync(IEnumerable<string> messageIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly ConcurrentQueue<ManualTimer> _timers = new();

        public int TimerCount => _timers.Count;
        public TimeSpan? LastPeriod { get; private set; }

        public override DateTimeOffset GetUtcNow() => start;

        public async Task FireTimerAsync()
        {
            await WaitUntilAsync(() => !_timers.IsEmpty);
            foreach (var timer in _timers)
                timer.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            LastPeriod = period;
            var timer = new ManualTimer(callback, state);
            _timers.Enqueue(timer);
            return timer;
        }

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private volatile bool _disposed;

            public void Fire()
            {
                if (!_disposed)
                    callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;
            public void Dispose() => _disposed = true;
            public ValueTask DisposeAsync()
            {
                _disposed = true;
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed record LogEntry(LogLevel Level, EventId EventId, string Message, Exception? Exception, IReadOnlyList<KeyValuePair<string, object?>> State)
    {
        public object? Value(string key) => State.FirstOrDefault(kv => kv.Key == key).Value;
    }

    private sealed class CapturingLogger : ILogger<OutboxCleanupHostedService>
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyList<LogEntry> Entries => _entries.ToList();

        public Task WaitForAsync(Func<LogEntry, bool> predicate, int count) =>
            WaitUntilAsync(() => _entries.Count(predicate) >= count);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
            _entries.Enqueue(new LogEntry(logLevel, eventId, formatter(state, exception), exception, values.ToList()));
        }
    }
}
