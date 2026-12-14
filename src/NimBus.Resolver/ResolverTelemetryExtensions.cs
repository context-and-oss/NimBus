using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Instrumentation.Http;

namespace NimBus.Resolver;

/// <summary>
/// Configures Resolver-specific OpenTelemetry HTTP client tracing filters.
/// </summary>
internal static class ResolverTelemetryExtensions
{
    /// <summary>
    /// Configuration key that re-enables OpenTelemetry HTTP dependency spans for gRPC calls to the
    /// local Azure Functions host (for example <c>POST /Settlement/Complete</c>). Defaults to
    /// <see langword="false"/>.
    /// </summary>
    internal const string TraceFunctionsHostCallsConfigKey = "NimBus:Telemetry:TraceFunctionsHostCalls";

    /// <summary>
    /// Drops OpenTelemetry <c>HttpClient</c> trace spans for gRPC calls to the local Azure
    /// Functions host (such as Service Bus <c>Settlement</c> RPCs) unless
    /// <c>NimBus:Telemetry:TraceFunctionsHostCalls</c> is set to <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// Uses <c>PostConfigure</c> so the filter wraps any existing
    /// <see cref="HttpClientTraceInstrumentationOptions.FilterHttpRequestMessage"/> callback
    /// registered earlier (notably the one <c>UseAzureMonitor</c> assigns to suppress duplicate
    /// <c>HttpClient</c> spans under <c>Azure.Core.Http</c> spans) instead of overwriting or
    /// being overwritten by it.
    /// </remarks>
    internal static IServiceCollection AddNimBusResolverHttpClientTraceFilter(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<HttpClientTraceInstrumentationOptions>()
            .PostConfigure<IConfiguration>((options, configuration) =>
            {
                if (ShouldTraceFunctionsHostCalls(configuration))
                {
                    return;
                }

                var hostEndpoint = ResolveFunctionsHostEndpoint(configuration);
                if (hostEndpoint is null)
                {
                    return;
                }

                var previousFilter = options.FilterHttpRequestMessage;
                options.FilterHttpRequestMessage = request =>
                    !IsFunctionsHostGrpcCall(request, hostEndpoint)
                    && (previousFilter is null || previousFilter(request));
            });

        return services;
    }

    internal static bool ShouldTraceFunctionsHostCalls(IConfiguration configuration) =>
        bool.TryParse(configuration[TraceFunctionsHostCallsConfigKey], out var parsed) && parsed;

    /// <summary>
    /// Resolves the Azure Functions host gRPC endpoint using the same configuration keys as
    /// <c>Microsoft.Azure.Functions.Worker.Extensions.Rpc</c>:
    /// <c>Functions:Worker:HostEndpoint</c>, falling back to <c>http://{HOST}:{PORT}</c>.
    /// </summary>
    internal static Uri? ResolveFunctionsHostEndpoint(IConfiguration configuration)
    {
        var hostEndpoint = configuration["Functions:Worker:HostEndpoint"];
        if (!string.IsNullOrWhiteSpace(hostEndpoint)
            && Uri.TryCreate(hostEndpoint, UriKind.Absolute, out var endpointUri))
        {
            return endpointUri;
        }

        var host = configuration["HOST"];
        var port = configuration["PORT"];
        if (!string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(port))
        {
            var formattedHost = Uri.CheckHostName(host) == UriHostNameType.IPv6 && !host.StartsWith('[')
                ? $"[{host}]"
                : host;
            if (Uri.TryCreate($"http://{formattedHost}:{port}", UriKind.Absolute, out var fallbackUri))
            {
                return fallbackUri;
            }
        }

        return null;
    }

    internal static bool IsFunctionsHostGrpcCall(HttpRequestMessage request, Uri? hostEndpoint)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (hostEndpoint is null
            || request.Method != HttpMethod.Post
            || request.RequestUri is not { IsAbsoluteUri: true } requestUri)
        {
            return false;
        }

        if (Uri.Compare(
                requestUri,
                hostEndpoint,
                UriComponents.SchemeAndServer,
                UriFormat.Unescaped,
                StringComparison.OrdinalIgnoreCase) != 0)
        {
            return false;
        }

        var mediaType = request.Content?.Headers.ContentType?.MediaType;
        if (mediaType is not null)
        {
            return IsGrpcMediaType(mediaType);
        }

        return requestUri.AbsolutePath.StartsWith("/Settlement/", StringComparison.Ordinal)
            || requestUri.AbsolutePath.StartsWith("/AzureFunctionsRpcMessages.FunctionRpc/", StringComparison.Ordinal);
    }

    private static bool IsGrpcMediaType(string mediaType) =>
        mediaType.Equals("application/grpc", StringComparison.OrdinalIgnoreCase)
        || mediaType.StartsWith("application/grpc+", StringComparison.OrdinalIgnoreCase);
}
