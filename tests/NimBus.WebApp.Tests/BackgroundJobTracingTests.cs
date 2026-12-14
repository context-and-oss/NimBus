#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Diagnostics;
using NimBus.Core.Messages.PII;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Observability;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.AlertRules;
using NimBus.WebApp.Services.Approvals;
using NimBus.WebApp.Services.Heartbeat;
using NimBus.WebApp.Services.Operations;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace NimBus.WebApp.Tests;

[TestClass]
public sealed class BackgroundJobTracingTests
{
    private static readonly Action<ILogger, Exception?> LogTickFailed = LoggerMessage.Define(
        LogLevel.Error, new EventId(1, "TickFailed"), "Tick failed.");

    [TestMethod]
    public void Policy_defaults_to_false_for_every_built_in_job()
    {
        var policy = BackgroundJobTracePolicy.FromConfiguration(new ConfigurationBuilder().Build());

        Assert.IsFalse(policy.DefaultEnabled);
        foreach (var job in NimBusBackgroundJobs.All)
        {
            Assert.IsFalse(policy.IsEnabled(job), $"Expected '{job}' to default to false.");
        }
    }

    [TestMethod]
    public void Policy_supports_top_level_boolean_and_per_job_overrides()
    {
        var allEnabled = BackgroundJobTracePolicy.FromConfiguration(Config(new()
        {
            ["NimBus:Telemetry:TraceBackgroundJobs"] = "true",
        }));
        foreach (var job in NimBusBackgroundJobs.All)
        {
            Assert.IsTrue(allEnabled.IsEnabled(job), $"Expected '{job}' to be enabled.");
        }

        var singleEnabled = BackgroundJobTracePolicy.FromConfiguration(Config(new()
        {
            ["NimBus:Telemetry:TraceBackgroundJobs:heartbeat"] = "true",
        }));
        Assert.IsTrue(singleEnabled.IsEnabled(NimBusBackgroundJobs.Heartbeat));
        Assert.IsFalse(singleEnabled.IsEnabled(NimBusBackgroundJobs.Approvals));
        Assert.IsFalse(singleEnabled.IsEnabled(NimBusBackgroundJobs.AlertRules));
        Assert.IsFalse(singleEnabled.IsEnabled(NimBusBackgroundJobs.SqlServerRetention));
        Assert.IsFalse(singleEnabled.IsEnabled(NimBusBackgroundJobs.ClassificationRetention));
        Assert.IsFalse(singleEnabled.IsEnabled(NimBusBackgroundJobs.OperationReconciler));

        var allExceptOne = BackgroundJobTracePolicy.FromConfiguration(Config(new()
        {
            ["NimBus:Telemetry:TraceBackgroundJobs"] = "true",
            ["NimBus:Telemetry:TraceBackgroundJobs:Heartbeat"] = "false",
        }));
        Assert.IsFalse(allExceptOne.IsEnabled(NimBusBackgroundJobs.Heartbeat));
        Assert.IsTrue(allExceptOne.IsEnabled(NimBusBackgroundJobs.Approvals));

        var jsonDefaultChild = BackgroundJobTracePolicy.FromConfiguration(Config(new()
        {
            ["NimBus:Telemetry:TraceBackgroundJobs:Default"] = "true",
            ["NimBus:Telemetry:TraceBackgroundJobs:Approvals"] = "false",
        }));
        Assert.IsTrue(jsonDefaultChild.IsEnabled(NimBusBackgroundJobs.Heartbeat));
        Assert.IsFalse(jsonDefaultChild.IsEnabled(NimBusBackgroundJobs.Approvals));
    }

    [TestMethod]
    public void Policy_ignores_invalid_boolean_values()
    {
        var policy = BackgroundJobTracePolicy.FromConfiguration(Config(new()
        {
            ["NimBus:Telemetry:TraceBackgroundJobs"] = "not-a-bool",
            ["NimBus:Telemetry:TraceBackgroundJobs:Heartbeat"] = "maybe",
        }));

        Assert.IsFalse(policy.DefaultEnabled);
        Assert.IsFalse(policy.IsEnabled(NimBusBackgroundJobs.Heartbeat));
    }

    [TestMethod]
    public void Processor_drops_dependency_spans_while_preserving_metrics_callbacks_even_when_registered_after_exporter()
    {
        var exported = new List<Activity>();
        var metricsObserved = new List<string>();
        var policy = BackgroundJobTracePolicy.FromConfiguration(new ConfigurationBuilder().Build());
        using var sqlSource = new ActivitySource("Test.SqlClient." + Guid.NewGuid().ToString("N"));
        using var httpSource = new ActivitySource("Test.HttpClient." + Guid.NewGuid().ToString("N"));
        using var sbSource = new ActivitySource("Test.ServiceBus." + Guid.NewGuid().ToString("N"));
        using var requestSource = new ActivitySource("Test.Request." + Guid.NewGuid().ToString("N"));

        var builder = Sdk.CreateTracerProviderBuilder()
            .AddSource(sqlSource.Name, httpSource.Name, sbSource.Name, requestSource.Name)
            // Register a metrics-style processor and the span exporter BEFORE
            // BackgroundJobTraceProcessor to match Startup.Observability where
            // AddApplicationInsightsTelemetry() runs first.
            .AddProcessor(new RecordingOnEndProcessor(metricsObserved))
            .AddProcessor(new SimpleActivityExportProcessor(new ListExporter<Activity>(exported)))
            .AddProcessor(new BackgroundJobTraceProcessor(policy));
        policy.RegisterEnabledSources(builder);
        using var provider = builder.Build()!;

        using (NimBusBackgroundJobTelemetry.BeginTick(NimBusBackgroundJobs.Heartbeat))
        {
            Assert.IsNull(Activity.Current, "Suppressed tick must not create a root activity.");
            using (var sql = sqlSource.StartActivity("SELECT 1", ActivityKind.Client))
            {
                Assert.IsNotNull(sql);
                Assert.IsFalse(sql.Recorded);
                Assert.IsTrue(sql.IsAllDataRequested,
                    "IsAllDataRequested must stay true so metric-extracting processors still observe OnEnd.");
            }
            using (httpSource.StartActivity("POST /webhook", ActivityKind.Client)) { }
            using (sbSource.StartActivity("ServiceBus.Send", ActivityKind.Producer)) { }
        }

        // Request/message spans outside a background tick remain unaffected.
        using (var request = requestSource.StartActivity("GET /api/v1/endpoints", ActivityKind.Server))
        {
            Assert.IsNotNull(request);
            Assert.IsTrue(request.Recorded);
            using (sqlSource.StartActivity("SELECT endpoints", ActivityKind.Client)) { }
        }

        provider.ForceFlush();

        Assert.HasCount(2, exported);
        Assert.AreEqual("SELECT endpoints", exported[0].DisplayName);
        Assert.AreEqual("GET /api/v1/endpoints", exported[1].DisplayName);

        CollectionAssert.AreEqual(
            new[] { "SELECT 1", "POST /webhook", "ServiceBus.Send", "SELECT endpoints", "GET /api/v1/endpoints" },
            metricsObserved,
            "Metrics processors must still observe completed dependencies from suppressed ticks.");
    }

    [TestMethod]
    public void Processor_drops_all_dependency_spans_under_ratio_sampling()
    {
        var exported = new List<Activity>();
        var policy = BackgroundJobTracePolicy.FromConfiguration(new ConfigurationBuilder().Build());
        using var sqlSource = new ActivitySource("Test.RatioSql." + Guid.NewGuid().ToString("N"));

        using var provider = Sdk.CreateTracerProviderBuilder()
            .SetSampler(new TraceIdRatioBasedSampler(0.2))
            .AddSource(sqlSource.Name)
            .AddProcessor(new SimpleActivityExportProcessor(new ListExporter<Activity>(exported)))
            .AddProcessor(new BackgroundJobTraceProcessor(policy))
            .Build()!;

        for (var i = 0; i < 50; i++)
        {
            using (NimBusBackgroundJobTelemetry.BeginTick(NimBusBackgroundJobs.Heartbeat))
            {
                using (sqlSource.StartActivity("SELECT 1", ActivityKind.Client)) { }
                using (sqlSource.StartActivity("SELECT 2", ActivityKind.Client)) { }
            }
        }

        provider.ForceFlush();

        Assert.IsEmpty(exported, "No background dependency span should leak under ratio sampling.");
    }

    [TestMethod]
    public void Suppressed_tick_detaches_ambient_activity_and_restores_it_on_dispose()
    {
        var exported = new List<Activity>();
        var policy = BackgroundJobTracePolicy.FromConfiguration(new ConfigurationBuilder().Build());
        using var outerSource = new ActivitySource("Test.Outer." + Guid.NewGuid().ToString("N"));
        using var sqlSource = new ActivitySource("Test.Sql." + Guid.NewGuid().ToString("N"));

        using var provider = Sdk.CreateTracerProviderBuilder()
            .AddSource(outerSource.Name, sqlSource.Name)
            .AddProcessor(new SimpleActivityExportProcessor(new ListExporter<Activity>(exported)))
            .AddProcessor(new BackgroundJobTraceProcessor(policy))
            .Build()!;

        using var outer = outerSource.StartActivity("startup-or-caller");
        Assert.IsNotNull(outer);

        using (NimBusBackgroundJobTelemetry.BeginTick(NimBusBackgroundJobs.Approvals))
        {
            Assert.IsNull(Activity.Current);
            using (sqlSource.StartActivity("SELECT approvals", ActivityKind.Client)) { }
        }

        Assert.AreSame(outer, Activity.Current, "Outer activity must be restored after tick.");
        Assert.IsNull(NimBusBackgroundJobTelemetry.CurrentJob);

        outer.Dispose();
        provider.ForceFlush();

        Assert.HasCount(1, exported);
        Assert.AreEqual("startup-or-caller", exported[0].DisplayName);
    }

    [TestMethod]
    public void Logs_emitted_inside_suppressed_tick_are_still_exported_without_unsampled_trace_id()
    {
        var exportedLogs = new List<CapturedLog>();
        var exportedSpans = new List<Activity>();
        var policy = BackgroundJobTracePolicy.FromConfiguration(new ConfigurationBuilder().Build());
        using var sqlSource = new ActivitySource("Test.SqlLogs." + Guid.NewGuid().ToString("N"));

        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddSource(sqlSource.Name)
            .AddProcessor(new SimpleActivityExportProcessor(new ListExporter<Activity>(exportedSpans)))
            .AddProcessor(new BackgroundJobTraceProcessor(policy))
            .Build()!;

        using var loggerFactory = LoggerFactory.Create(logging =>
        {
            logging.AddOpenTelemetry(options =>
            {
                options.IncludeFormattedMessage = true;
                options.AddProcessor(new BackgroundJobLogProcessor(policy));
                options.AddProcessor(new TraceBasedLogFilterProcessor(new CapturingLogExporter(exportedLogs)));
            });
        });

        var logger = loggerFactory.CreateLogger("Test.BackgroundJob");

        using (NimBusBackgroundJobTelemetry.BeginTick(NimBusBackgroundJobs.AlertRules))
        {
            // Log emitted WHILE a suppressed dependency activity is still active (e.g. SQL retry/warning
            // inside a verbose store activity) must also survive trace-based log sampling.
            using (var dep = sqlSource.StartActivity("SELECT rules", ActivityKind.Client))
            {
                Assert.IsNotNull(dep);
                Assert.IsFalse(dep.Recorded);
                LogTickFailed(logger, new InvalidOperationException("inner sql warning"));
            }

            LogTickFailed(logger, new InvalidOperationException("outer tick failure"));
        }

        tracerProvider.ForceFlush();

        Assert.IsEmpty(exportedSpans, "Dependency span inside suppressed tick must be dropped.");
        Assert.HasCount(2, exportedLogs, "Both inner-dependency and outer tick logs must still be exported.");
        Assert.AreEqual("Tick failed.", exportedLogs[0].FormattedMessage);
        Assert.AreEqual(default, exportedLogs[0].TraceId,
            "Suppressed dependency TraceId must be cleared so logs survive EnableTraceBasedLogsSampler=true.");
        Assert.AreEqual("Tick failed.", exportedLogs[1].FormattedMessage);
        Assert.AreEqual(default, exportedLogs[1].TraceId);
    }

    [TestMethod]
    public void Log_processor_leaves_trace_context_intact_for_opted_in_jobs_and_requests()
    {
        var exportedLogs = new List<CapturedLog>();
        var policy = BackgroundJobTracePolicy.FromConfiguration(Config(new()
        {
            ["NimBus:Telemetry:TraceBackgroundJobs:Heartbeat"] = "true",
        }));
        using var requestSource = new ActivitySource("Test.RequestLog." + Guid.NewGuid().ToString("N"));

        var tracerBuilder = Sdk.CreateTracerProviderBuilder()
            .AddSource(requestSource.Name)
            .AddProcessor(new BackgroundJobTraceProcessor(policy));
        policy.RegisterEnabledSources(tracerBuilder);
        using var tracerProvider = tracerBuilder.Build()!;

        using var loggerFactory = LoggerFactory.Create(logging =>
        {
            logging.AddOpenTelemetry(options =>
            {
                options.IncludeFormattedMessage = true;
                options.AddProcessor(new BackgroundJobLogProcessor(policy));
                options.AddProcessor(new SimpleLogRecordExportProcessor(new CapturingLogExporter(exportedLogs)));
            });
        });

        var logger = loggerFactory.CreateLogger("Test.BackgroundJob");

        ActivityTraceId heartbeatTraceId;
        using (NimBusBackgroundJobTelemetry.BeginTick(NimBusBackgroundJobs.Heartbeat))
        {
            heartbeatTraceId = Activity.Current!.TraceId;
            LogTickFailed(logger, null);
        }

        ActivityTraceId unsampledRequestTraceId;
        using (var req = requestSource.StartActivity("GET /api", ActivityKind.Server))
        {
            req!.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
            unsampledRequestTraceId = req.TraceId;
            LogTickFailed(logger, null);
        }

        Assert.HasCount(2, exportedLogs);
        Assert.AreEqual(heartbeatTraceId, exportedLogs[0].TraceId,
            "Opted-in job logs must keep their trace context.");
        Assert.AreEqual(unsampledRequestTraceId, exportedLogs[1].TraceId,
            "Logs outside background jobs must not have their trace context altered.");
    }

    [TestMethod]
    public void Per_job_opt_in_exports_root_and_child_spans_only_for_that_job()
    {
        var exported = new List<Activity>();
        var policy = BackgroundJobTracePolicy.FromConfiguration(Config(new()
        {
            ["NimBus:Telemetry:TraceBackgroundJobs:Heartbeat"] = "true",
        }));
        using var sqlSource = new ActivitySource("Test.SqlPerJob." + Guid.NewGuid().ToString("N"));

        var builder = Sdk.CreateTracerProviderBuilder()
            .AddSource(sqlSource.Name)
            .AddProcessor(new SimpleActivityExportProcessor(new ListExporter<Activity>(exported)))
            .AddProcessor(new BackgroundJobTraceProcessor(policy));
        policy.RegisterEnabledSources(builder);
        using var provider = builder.Build()!;

        using (NimBusBackgroundJobTelemetry.BeginTick(NimBusBackgroundJobs.Heartbeat))
        {
            Assert.IsNotNull(Activity.Current);
            using (sqlSource.StartActivity("SELECT heartbeat", ActivityKind.Client)) { }
        }

        using (NimBusBackgroundJobTelemetry.BeginTick(NimBusBackgroundJobs.Approvals))
        {
            Assert.IsNull(Activity.Current);
            using (sqlSource.StartActivity("SELECT approvals", ActivityKind.Client)) { }
        }

        provider.ForceFlush();

        Assert.HasCount(2, exported);
        var child = exported.Single(a => a.DisplayName == "SELECT heartbeat");
        var root = exported.Single(a => a.DisplayName == "NimBus.BackgroundJob.Heartbeat");
        Assert.AreEqual(root.TraceId, child.TraceId);
        Assert.AreEqual(root.SpanId, child.ParentSpanId);
        Assert.AreEqual(NimBusBackgroundJobs.Heartbeat, root.GetTagItem("nimbus.background_job"));
    }

    [TestMethod]
    public void Global_opt_in_traces_all_built_in_jobs()
    {
        var exported = new List<Activity>();
        var policy = BackgroundJobTracePolicy.FromConfiguration(Config(new()
        {
            ["NimBus:Telemetry:TraceBackgroundJobs"] = "true",
        }));

        var builder = Sdk.CreateTracerProviderBuilder()
            .AddProcessor(new SimpleActivityExportProcessor(new ListExporter<Activity>(exported)))
            .AddProcessor(new BackgroundJobTraceProcessor(policy));
        policy.RegisterEnabledSources(builder);
        using var provider = builder.Build()!;

        foreach (var job in NimBusBackgroundJobs.All)
        {
            using (NimBusBackgroundJobTelemetry.BeginTick(job))
            {
                Assert.IsNotNull(Activity.Current, $"Expected root activity for '{job}'.");
            }
        }

        provider.ForceFlush();

        var expectedNames = NimBusBackgroundJobs.All.Select(j => $"NimBus.BackgroundJob.{j}").ToList();
        CollectionAssert.AreEquivalent(expectedNames, exported.Select(a => a.DisplayName).ToList());
    }

    [TestMethod]
    public async Task HeartbeatBackgroundService_suppresses_spans_and_preserves_failure_logs_by_default()
    {
        var exportedSpans = new List<Activity>();
        var exportedLogs = new List<CapturedLog>();
        var policy = BackgroundJobTracePolicy.FromConfiguration(new ConfigurationBuilder().Build());
        using var sqlSource = new ActivitySource("Test.HeartbeatSql." + Guid.NewGuid().ToString("N"));

        using var tracer = Sdk.CreateTracerProviderBuilder()
            .AddSource(sqlSource.Name)
            .AddProcessor(new SimpleActivityExportProcessor(new ListExporter<Activity>(exportedSpans)))
            .AddProcessor(new BackgroundJobTraceProcessor(policy))
            .Build()!;

        using var loggerFactory = LoggerFactory.Create(logging =>
            logging.AddOpenTelemetry(options =>
            {
                options.IncludeFormattedMessage = true;
                options.AddProcessor(new SimpleLogRecordExportProcessor(new CapturingLogExporter(exportedLogs)));
            }));

        string? observedJob = null;
        var services = new ServiceCollection();
        services.AddScoped<IHeartbeatService>(_ => new StubHeartbeatService(() =>
        {
            observedJob = NimBusBackgroundJobTelemetry.CurrentJob;
            using (sqlSource.StartActivity("SELECT heartbeat_settings", ActivityKind.Client)) { }
            throw new InvalidOperationException("simulated sql error");
        }));

        await using var sp = services.BuildServiceProvider();
        var worker = new HeartbeatBackgroundService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            loggerFactory.CreateLogger<HeartbeatBackgroundService>());

        await worker.RunOnceAsync(CancellationToken.None);
        tracer.ForceFlush();

        Assert.AreEqual(NimBusBackgroundJobs.Heartbeat, observedJob);
        Assert.IsNull(NimBusBackgroundJobTelemetry.CurrentJob);
        Assert.IsEmpty(exportedSpans);
        Assert.HasCount(1, exportedLogs);
        Assert.AreEqual(LogLevel.Error, exportedLogs[0].LogLevel);
    }

    [TestMethod]
    public async Task AlertRuleEvaluatorService_suppresses_spans_by_default()
    {
        var exportedSpans = new List<Activity>();
        var policy = BackgroundJobTracePolicy.FromConfiguration(new ConfigurationBuilder().Build());
        using var sqlSource = new ActivitySource("Test.AlertRulesSql." + Guid.NewGuid().ToString("N"));

        using var tracer = Sdk.CreateTracerProviderBuilder()
            .AddSource(sqlSource.Name)
            .AddProcessor(new SimpleActivityExportProcessor(new ListExporter<Activity>(exportedSpans)))
            .AddProcessor(new BackgroundJobTraceProcessor(policy))
            .Build()!;

        string? observedJob = null;
        var store = new TracingMessageStore(sqlSource, () => observedJob = NimBusBackgroundJobTelemetry.CurrentJob);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddScoped(_ => new AlertRuleEvaluator(
            store,
            store,
            new AlertRuleDelivery(null, null, null, null),
            time,
            NullLogger<AlertRuleEvaluator>.Instance,
            "test-instance"));

        await using var sp = services.BuildServiceProvider();
        var worker = new AlertRuleEvaluatorService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            time,
            NullLogger<AlertRuleEvaluatorService>.Instance);

        await worker.RunOnceAsync(CancellationToken.None);
        tracer.ForceFlush();

        Assert.AreEqual(NimBusBackgroundJobs.AlertRules, observedJob);
        Assert.IsNull(NimBusBackgroundJobTelemetry.CurrentJob);
        Assert.IsEmpty(exportedSpans);
    }

    [TestMethod]
    public async Task ApprovalRequestWorker_suppresses_spans_by_default()
    {
        var exportedSpans = new List<Activity>();
        var policy = BackgroundJobTracePolicy.FromConfiguration(new ConfigurationBuilder().Build());
        using var sqlSource = new ActivitySource("Test.ApprovalsSql." + Guid.NewGuid().ToString("N"));

        using var tracer = Sdk.CreateTracerProviderBuilder()
            .AddSource(sqlSource.Name)
            .AddProcessor(new SimpleActivityExportProcessor(new ListExporter<Activity>(exportedSpans)))
            .AddProcessor(new BackgroundJobTraceProcessor(policy))
            .Build()!;

        string? observedJob = null;
        var store = new TracingMessageStore(sqlSource, () => observedJob = NimBusBackgroundJobTelemetry.CurrentJob);
        var platform = new PlatformConfiguration();
        var services = new ServiceCollection();
        services.AddSingleton<IApprovalRequestStore>(store);
        services.AddSingleton<IMessageTrackingStore>(store);
        services.AddSingleton<IEndpointMetadataStore>(store);
        services.AddSingleton<IManagerClient>(new StubManagerClient());
        services.AddSingleton<IOperatorCommands>(new StubOperatorCommands());
        services.AddSingleton<IPlatform>(platform);
        services.AddSingleton<IEventJsonMasker>(new EventJsonMasker(platform, string.Empty));
        services.AddSingleton<IAuditLogService>(new StubAuditLogService());
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor());
        services.AddSingleton<IApprovalNotifier>(new StubApprovalNotifier());
        services.AddLogging();
        services.AddScoped<OperatorOperationJournal>();
        services.AddScoped<ApprovalRequestService>();

        await using var sp = services.BuildServiceProvider();
        var worker = new ApprovalRequestWorker(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ApprovalRequestWorker>.Instance);

        await worker.RunOnceAsync(checkMessages: true, removeOrphans: false);
        tracer.ForceFlush();

        Assert.AreEqual(NimBusBackgroundJobs.Approvals, observedJob);
        Assert.IsNull(NimBusBackgroundJobTelemetry.CurrentJob);
        Assert.IsEmpty(exportedSpans);
    }

    [TestMethod]
    public async Task OperatorOperationReconciler_suppresses_spans_by_default()
    {
        var exportedSpans = new List<Activity>();
        var policy = BackgroundJobTracePolicy.FromConfiguration(new ConfigurationBuilder().Build());
        using var sqlSource = new ActivitySource("Test.ReconcilerSql." + Guid.NewGuid().ToString("N"));

        using var tracer = Sdk.CreateTracerProviderBuilder()
            .AddSource(sqlSource.Name)
            .AddProcessor(new SimpleActivityExportProcessor(new ListExporter<Activity>(exportedSpans)))
            .AddProcessor(new BackgroundJobTraceProcessor(policy))
            .Build()!;

        string? observedJob = null;
        var store = new TracingMessageStore(sqlSource, () => observedJob = NimBusBackgroundJobTelemetry.CurrentJob);
        var services = new ServiceCollection();
        services.AddSingleton<IOperatorOperationStore>(store);
        services.AddSingleton<IMessageTrackingStore>(store);
        services.AddSingleton<IManagerClient>(new StubManagerCommandClient());
        services.AddSingleton<IAuditLogService>(new StubAuditLogService());
        services.AddLogging();
        services.AddScoped<OperatorOperationJournal>();

        await using var sp = services.BuildServiceProvider();
        var reconciler = new OperatorOperationReconciler(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperatorOperationReconciler>.Instance);

        await reconciler.RunOnceAsync(purge: false);
        tracer.ForceFlush();

        Assert.AreEqual(NimBusBackgroundJobs.OperationReconciler, observedJob);
        Assert.IsNull(NimBusBackgroundJobTelemetry.CurrentJob);
        Assert.IsEmpty(exportedSpans);
    }

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private sealed class RecordingOnEndProcessor(List<string> observed) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data) => observed.Add(data.DisplayName);
    }

    private sealed class TraceBasedLogFilterProcessor(BaseExporter<LogRecord> exporter) : BaseProcessor<LogRecord>
    {
        private readonly SimpleLogRecordExportProcessor _inner = new(exporter);

        public override void OnEnd(LogRecord data)
        {
            // Mirrors Azure Monitor's EnableTraceBasedLogsSampler filter: drops logs tied to an
            // unsampled trace while exporting logs with no active trace or a recorded trace.
            if (data.TraceId != default && !data.TraceFlags.HasFlag(ActivityTraceFlags.Recorded))
                return;

            _inner.OnEnd(data);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed record CapturedLog(LogLevel LogLevel, string? FormattedMessage, ActivityTraceId TraceId, ActivityTraceFlags TraceFlags);

    private sealed class CapturingLogExporter(List<CapturedLog> target) : BaseExporter<LogRecord>
    {
        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            foreach (var item in batch)
            {
                // OpenTelemetry pools and resets LogRecord instances once Export returns,
                // so snapshot the fields synchronously inside Export.
                target.Add(new CapturedLog(item.LogLevel, item.FormattedMessage, item.TraceId, item.TraceFlags));
            }

            return ExportResult.Success;
        }
    }

    private sealed class ListExporter<T>(List<T> target) : BaseExporter<T>
        where T : class
    {
        public override ExportResult Export(in Batch<T> batch)
        {
            foreach (var item in batch)
            {
                target.Add(item);
            }

            return ExportResult.Success;
        }
    }

    private sealed class StubHeartbeatService(Action onTick) : IHeartbeatService
    {
        public Task<HeartbeatSettings> GetSettingsAsync() => Task.FromResult(new HeartbeatSettings());
        public Task<HeartbeatSettings> SetSettingsAsync(HeartbeatSettings settings) => Task.FromResult(settings);
        public Task<IReadOnlyList<HeartbeatOverviewItem>> GetOverviewAsync() => Task.FromResult<IReadOnlyList<HeartbeatOverviewItem>>([]);
        public Task<IReadOnlyList<ServiceHealth>> GetServiceHealthAsync() => Task.FromResult<IReadOnlyList<ServiceHealth>>([]);
        public Task SetEndpointEnabledAsync(string endpointId, bool enabled) => Task.CompletedTask;
        public Task<bool> ProbeResolverAsync() => Task.FromResult(false);
        public Task<int> SendHeartbeatsAsync(bool force = false) => Task.FromResult(0);
        public Task<int> SweepTimeoutsAsync() => Task.FromResult(0);
        public Task<bool> RunScheduledTickAsync(CancellationToken cancellationToken = default)
        {
            onTick();
            return Task.FromResult(false);
        }
    }

    private sealed class TracingMessageStore(ActivitySource source, Action onQuery) : InMemoryMessageStore
    {
        public override Task<AlertRuleEvaluatorStatus> GetAlertRuleEvaluatorStatus()
        {
            onQuery();
            using (source.StartActivity("SELECT alert_rule_status", ActivityKind.Client)) { }
            return base.GetAlertRuleEvaluatorStatus();
        }

        public override Task<IReadOnlyList<ApprovalRequest>> ListApprovalRequests(ApprovalRequestQuery query)
        {
            onQuery();
            using (source.StartActivity("SELECT approval_requests", ActivityKind.Client)) { }
            return base.ListApprovalRequests(query);
        }

        public override Task<IReadOnlyList<OperatorOperation>> ListDueOperatorOperations(
            IReadOnlyCollection<OperatorOperationStatus> statuses, DateTime updatedBeforeUtc, int limit)
        {
            onQuery();
            using (source.StartActivity("SELECT due_operations", ActivityKind.Client)) { }
            return base.ListDueOperatorOperations(statuses, updatedBeforeUtc, limit);
        }
    }

    private class StubManagerClient : IManagerClient
    {
        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson) => Task.CompletedTask;
        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId) => Task.CompletedTask;
    }

    private sealed class StubManagerCommandClient : StubManagerClient, IManagerCommandClient
    {
        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson, string commandMessageId) => Task.CompletedTask;
        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId, string commandMessageId) => Task.CompletedTask;
    }

    private sealed class StubOperatorCommands : IOperatorCommands
    {
        public Task<OperatorTargetLookup> FindByMessageAsync(string eventId, string messageId) => Task.FromResult(new OperatorTargetLookup(OperatorCommandStatus.NotFound));
        public Task<OperatorTargetLookup> FindCurrentAsync(string endpointId, string eventId) => Task.FromResult(new OperatorTargetLookup(OperatorCommandStatus.NotFound));
        public Task<string> ResolveEventTypeIdAsync(OperatorCommandTarget target) => Task.FromResult(string.Empty);
        public Task<OperatorCommandResult> ResubmitAsync(OperatorCommandTarget target, OperatorCommandContext context) => Task.FromResult(OperatorCommandResult.Accepted);
        public Task<OperatorCommandResult> ResubmitWithChangesAsync(OperatorCommandTarget target, string eventTypeId, string eventJson, string auditData, OperatorCommandContext context) => Task.FromResult(OperatorCommandResult.Accepted);
        public Task<OperatorCommandResult> SkipAsync(OperatorCommandTarget target, OperatorCommandContext context) => Task.FromResult(OperatorCommandResult.Accepted);
        public Task<OperatorCommandResult> SetReportedAsync(string endpointId, string eventId, bool reported, string? ticketId, OperatorCommandContext context) => Task.FromResult(OperatorCommandResult.Accepted);
    }

    private sealed class StubAuditLogService : IAuditLogService
    {
        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubApprovalNotifier : IApprovalNotifier
    {
        public Task NotifyAsync(ApprovalRequest request, HttpRequest? origin, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
