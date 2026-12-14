#pragma warning disable CA1707, CA1515, CA2007
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenTelemetry;
using OpenTelemetry.Instrumentation.Http;
using OpenTelemetry.Trace;

namespace NimBus.Resolver.Tests;

[TestClass]
public class ResolverTelemetryFilterTests
{
    private const string DummyAppInsightsConnectionString =
        "InstrumentationKey=00000000-0000-0000-0000-000000000000";

    private static readonly Dictionary<string, string?> NoExporters = new()
    {
        ["OTEL_EXPORTER_OTLP_ENDPOINT"] = string.Empty,
        ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = string.Empty,
    };

    [TestMethod]
    [DataRow("/Settlement/Complete")]
    [DataRow("/Settlement/Abandon")]
    [DataRow("/Settlement/Deadletter")]
    [DataRow("/Settlement/Defer")]
    [DataRow("/Settlement/RenewMessageLock")]
    [DataRow("/Settlement/GetSessionState")]
    [DataRow("/Settlement/SetSessionState")]
    [DataRow("/Settlement/ReleaseSession")]
    [DataRow("/Settlement/RenewSessionLock")]
    [DataRow("/AzureFunctionsRpcMessages.FunctionRpc/EventStream")]
    public void Filter_drops_Functions_host_gRPC_calls_by_default(string rpcPath)
    {
        var builder = CreateHostBuilder(new Dictionary<string, string?>
        {
            ["Functions:Worker:HostEndpoint"] = "http://127.0.0.1:50051/",
        });
        builder.AddServiceDefaults();
        builder.Services.AddResolverHttpClientTraceFilter();

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<IOptionsMonitor<HttpClientTraceInstrumentationOptions>>()
            .Get(Options.DefaultName);

        Assert.IsNotNull(options.FilterHttpRequestMessage);

        using var request = CreateGrpcRequest($"http://127.0.0.1:50051{rpcPath}");
        Assert.IsFalse(options.FilterHttpRequestMessage(request), $"Expected '{rpcPath}' to be filtered out.");
    }

    [TestMethod]
    public void Filter_drops_gRPC_calls_matched_by_HOST_and_PORT_fallback()
    {
        var builder = CreateHostBuilder(new Dictionary<string, string?>
        {
            ["HOST"] = "127.0.0.1",
            ["PORT"] = "51234",
        });
        builder.AddServiceDefaults();
        builder.Services.AddResolverHttpClientTraceFilter();

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<IOptionsMonitor<HttpClientTraceInstrumentationOptions>>()
            .Get(Options.DefaultName);

        Assert.IsNotNull(options.FilterHttpRequestMessage);

        using var settlementRequest = CreateGrpcRequest("http://127.0.0.1:51234/Settlement/Complete", "application/grpc+proto");
        Assert.IsFalse(options.FilterHttpRequestMessage(settlementRequest));

        using var otherPortRequest = CreateGrpcRequest("http://127.0.0.1:59999/Settlement/Complete");
        Assert.IsTrue(options.FilterHttpRequestMessage(otherPortRequest));
    }

    [TestMethod]
    public void Filter_keeps_non_host_and_non_gRPC_HTTP_dependencies()
    {
        var builder = CreateHostBuilder(new Dictionary<string, string?>
        {
            ["Functions:Worker:HostEndpoint"] = "http://127.0.0.1:50051",
        });
        builder.AddServiceDefaults();
        builder.Services.AddResolverHttpClientTraceFilter();

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<IOptionsMonitor<HttpClientTraceInstrumentationOptions>>()
            .Get(Options.DefaultName);

        Assert.IsNotNull(options.FilterHttpRequestMessage);

        using var webhookCall = new HttpRequestMessage(HttpMethod.Post, "https://nimbus-webapp.azurewebsites.net/api/storage-hook");
        Assert.IsTrue(options.FilterHttpRequestMessage(webhookCall));

        using var externalSettlementCall = CreateGrpcRequest("https://payments.example.com/Settlement/Complete");
        Assert.IsTrue(options.FilterHttpRequestMessage(externalSettlementCall));

        using var plainHttpOnSameAuthority = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:50051/api/status");
        Assert.IsTrue(options.FilterHttpRequestMessage(plainHttpOnSameAuthority));
    }

    [TestMethod]
    public void Filter_drops_Settlement_path_to_host_even_without_content_type()
    {
        var hostEndpoint = new Uri("http://127.0.0.1:50051");
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:50051/Settlement/Complete");

        Assert.IsTrue(ResolverTelemetryExtensions.IsFunctionsHostGrpcCall(request, hostEndpoint));
    }

    [TestMethod]
    public void TraceFunctionsHostCalls_true_reenables_tracing_for_Functions_host_calls()
    {
        var builder = CreateHostBuilder(new Dictionary<string, string?>
        {
            ["Functions:Worker:HostEndpoint"] = "http://127.0.0.1:50051",
            [ResolverTelemetryExtensions.TraceFunctionsHostCallsConfigKey] = "true",
        });
        builder.AddServiceDefaults();
        builder.Services.AddResolverHttpClientTraceFilter();

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<IOptionsMonitor<HttpClientTraceInstrumentationOptions>>()
            .Get(Options.DefaultName);

        using var request = CreateGrpcRequest("http://127.0.0.1:50051/Settlement/Complete");
        Assert.IsTrue(options.FilterHttpRequestMessage?.Invoke(request) ?? true);
    }

    [TestMethod]
    [DataRow(null, false)]
    [DataRow("", false)]
    [DataRow("false", false)]
    [DataRow("not-a-bool", false)]
    [DataRow("true", true)]
    [DataRow("TRUE", true)]
    public void ShouldTraceFunctionsHostCalls_parses_configuration_safely(string? rawValue, bool expected)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ResolverTelemetryExtensions.TraceFunctionsHostCallsConfigKey] = rawValue,
            })
            .Build();

        Assert.AreEqual(expected, ResolverTelemetryExtensions.ShouldTraceFunctionsHostCalls(config));
    }

    [TestMethod]
    public void ResolveFunctionsHostEndpoint_prefers_HostEndpoint_and_handles_IPv6_fallback()
    {
        var preferred = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Functions:Worker:HostEndpoint"] = "http://127.0.0.1:50051/",
                ["HOST"] = "127.0.0.1",
                ["PORT"] = "59999",
            })
            .Build();
        Assert.AreEqual(new Uri("http://127.0.0.1:50051/"), ResolverTelemetryExtensions.ResolveFunctionsHostEndpoint(preferred));

        var ipv6Fallback = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HOST"] = "::1",
                ["PORT"] = "50051",
            })
            .Build();
        Assert.AreEqual(new Uri("http://[::1]:50051/"), ResolverTelemetryExtensions.ResolveFunctionsHostEndpoint(ipv6Fallback));

        var missing = new ConfigurationBuilder().Build();
        Assert.IsNull(ResolverTelemetryExtensions.ResolveFunctionsHostEndpoint(missing));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Filter_wraps_Azure_Monitor_HttpClient_filter_regardless_of_registration_order(bool registerFilterBeforeServiceDefaults)
    {
        var builder = CreateHostBuilder(new Dictionary<string, string?>
        {
            ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = DummyAppInsightsConnectionString,
            ["Functions:Worker:HostEndpoint"] = "http://127.0.0.1:50051",
        });

        if (registerFilterBeforeServiceDefaults)
        {
            builder.Services.AddResolverHttpClientTraceFilter();
            builder.AddServiceDefaults();
        }
        else
        {
            builder.AddServiceDefaults();
            builder.Services.AddResolverHttpClientTraceFilter();
        }

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<IOptionsMonitor<HttpClientTraceInstrumentationOptions>>()
            .Get(Options.DefaultName);

        Assert.IsNotNull(options.FilterHttpRequestMessage);

        // 1. Functions host gRPC settlement call is dropped by NimBus's filter.
        using var settlementRequest = CreateGrpcRequest("http://127.0.0.1:50051/Settlement/Complete");
        Assert.IsFalse(options.FilterHttpRequestMessage(settlementRequest));

        // 2. Ordinary outbound HTTP call is kept.
        using var externalRequest = new HttpRequestMessage(HttpMethod.Post, "https://nimbus-webapp.azurewebsites.net/api/storage-hook");
        Assert.IsTrue(options.FilterHttpRequestMessage(externalRequest));

        // 3. Azure Monitor's built-in filter still suppresses HttpClient spans nested under an Azure.Core.Http span.
        using var azureSource = new ActivitySource("Azure.Core.Http");
        using var httpSource = new ActivitySource("System.Net.Http");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name is "Azure.Core.Http" or "System.Net.Http",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using var azureSdkActivity = azureSource.StartActivity("Azure.Core.Http.Request");
        Assert.IsNotNull(azureSdkActivity);
        using var childHttpActivity = httpSource.StartActivity("System.Net.Http.HttpRequestOut");
        Assert.IsNotNull(childHttpActivity);

        Assert.IsFalse(
            options.FilterHttpRequestMessage(externalRequest),
            "Azure Monitor's Azure.Core.Http parent-span filter must still run.");
    }

    [TestMethod]
    public void Filter_preserves_custom_configured_filter_when_wrapping()
    {
        var builder = CreateHostBuilder(new Dictionary<string, string?>
        {
            ["Functions:Worker:HostEndpoint"] = "http://127.0.0.1:50051",
        });
        builder.AddServiceDefaults();
        builder.Services.Configure<HttpClientTraceInstrumentationOptions>(options =>
        {
            options.FilterHttpRequestMessage = request =>
                request.RequestUri?.AbsolutePath != "/ignored";
        });
        builder.Services.AddResolverHttpClientTraceFilter();

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<IOptionsMonitor<HttpClientTraceInstrumentationOptions>>()
            .Get(Options.DefaultName);

        Assert.IsNotNull(options.FilterHttpRequestMessage);

        using var settlementRequest = CreateGrpcRequest("http://127.0.0.1:50051/Settlement/Complete");
        Assert.IsFalse(options.FilterHttpRequestMessage(settlementRequest));

        using var customIgnored = new HttpRequestMessage(HttpMethod.Get, "https://example.com/ignored");
        Assert.IsFalse(options.FilterHttpRequestMessage(customIgnored));

        using var allowed = new HttpRequestMessage(HttpMethod.Get, "https://example.com/allowed");
        Assert.IsTrue(options.FilterHttpRequestMessage(allowed));
    }

    [TestMethod]
    public async Task TracerProvider_drops_Functions_host_Settlement_span_and_exports_other_HTTP_spans()
    {
        using var hostServer = new StubHttpServer();
        using var externalServer = new StubHttpServer();

        var recorder = new RecordedActivityProcessor();
        var builder = CreateHostBuilder(new Dictionary<string, string?>
        {
            ["Functions:Worker:HostEndpoint"] = hostServer.BaseAddress.ToString(),
        });
        builder.AddServiceDefaults();
        builder.Services.AddOpenTelemetry()
            .WithTracing(tracing => tracing.AddProcessor(recorder));
        builder.Services.AddResolverHttpClientTraceFilter();

        using var host = builder.Build();
        _ = host.Services.GetRequiredService<TracerProvider>();

        using var httpClient = new HttpClient();
        using var settlementRequest = CreateGrpcRequest($"{hostServer.BaseAddress}Settlement/Complete");
        using var settlementResponse = await httpClient.SendAsync(settlementRequest);
        Assert.AreEqual(HttpStatusCode.OK, settlementResponse.StatusCode);

        using var externalRequest = new HttpRequestMessage(HttpMethod.Post, $"{externalServer.BaseAddress}api/storage-hook");
        using var externalResponse = await httpClient.SendAsync(externalRequest);
        Assert.AreEqual(HttpStatusCode.OK, externalResponse.StatusCode);

        var exportedUrls = recorder.Exported
            .Select(a => a.GetTagItem("url.full")?.ToString())
            .Where(u => u is not null)
            .ToList();

        Assert.IsFalse(
            exportedUrls.Any(u => u!.Contains("/Settlement/Complete", StringComparison.Ordinal)),
            $"Expected Functions host Settlement span to be dropped, but exported: [{string.Join(", ", exportedUrls)}]");
        Assert.IsTrue(
            exportedUrls.Any(u => u!.Contains("/api/storage-hook", StringComparison.Ordinal)),
            $"Expected non-host HTTP span to be exported, but exported: [{string.Join(", ", exportedUrls)}]");
    }

    private static HostApplicationBuilder CreateHostBuilder(Dictionary<string, string?> settings)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = "Production",
            Args = [],
        });
        builder.Configuration.AddInMemoryCollection(NoExporters);
        builder.Configuration.AddInMemoryCollection(settings);
        return builder;
    }

    private static HttpRequestMessage CreateGrpcRequest(string url, string mediaType = "application/grpc")
    {
        var content = new ByteArrayContent([]);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = content,
        };
    }

    private sealed class RecordedActivityProcessor : BaseProcessor<Activity>
    {
        public ConcurrentQueue<Activity> Exported { get; } = new();

        public override void OnEnd(Activity data)
        {
            if (data.Recorded)
            {
                Exported.Enqueue(data);
            }
        }
    }

    private sealed class StubHttpServer : IDisposable
    {
        private static readonly byte[] OkResponse =
            Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public Uri BaseAddress { get; }

        public StubHttpServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseAddress = new Uri($"http://127.0.0.1:{port}/");
            _acceptLoop = Task.Run(AcceptAsync);
        }

        private async Task AcceptAsync()
        {
            var buffer = new byte[4096];
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    await using var stream = client.GetStream();
                    _ = await stream.ReadAsync(buffer, _cts.Token);
                    await stream.WriteAsync(OkResponse, _cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException)
            {
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                _acceptLoop.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
            }

            _cts.Dispose();
        }
    }
}
