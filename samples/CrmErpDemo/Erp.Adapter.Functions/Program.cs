using Azure.Identity;
using Azure.Messaging.ServiceBus;
using CrmErpDemo.Contracts.E2E;
using CrmErpDemo.Contracts.Dtos;
using CrmErpDemo.Contracts.Events;
using CrmErpDemo.Contracts.Security;
using Erp.Adapter.Functions;
using Erp.Adapter.Functions.AdapterMcp;
using Erp.Adapter.Functions.Clients;
using Erp.Adapter.Functions.HandoffMode;
using Erp.Adapter.Functions.Handlers;
using Erp.Adapter.Functions.Pipeline;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Azure.Functions.Worker.OpenTelemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NimBus.Core.Extensions;
using NimBus.Core.Pipeline;
using NimBus.Extensions.Notifications;
using NimBus.SDK.Extensions;

var builder = FunctionsApplication.CreateBuilder(args);

builder.ConfigureFunctionsWebApplication();

// This demo adapter stays deliberately minimal: one NimBus retry rule (ErpResilience, the retry
// showcase), no inbox or circuit breaker (a Functions trigger can't be paused by a breaker anyway),
// and its HTTP clients retry inside the standard resilience handler. The e2e suite is tuned to that
// timing: failures of erp-api itself are still not retried by NimBus. For the shape a production
// adapter should follow, see docs/building-adapters.md#resilience and the template in
// akakaule/nimbus-adapter-kit.
builder.AddServiceDefaults(options => options.UseStandardResilienceHandler = true);

builder.Services
    .AddOpenTelemetry()
    .UseFunctionsWorkerDefaults();

// Aspire runs the Functions host with telemetryMode=OpenTelemetry, so the host no longer
// forwards the worker's logs: they leave only through the OTLP exporter, which has no endpoint
// in Azure. Writing them to the console as well puts the NimBus lines (Processing, Completed,
// failures) into the container logs and Log Analytics, as for crm-adapter. The filters keep the
// per-request Azure SDK, HttpClient and Polly chatter out, as crm-adapter's appsettings.json does.
builder.Logging.AddConsole();
builder.Logging.AddFilter("Azure", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Logging.AddFilter("Polly", LogLevel.Warning);

// ServiceBusClient uses the same AzureWebJobsServiceBus connection as the triggers: a
// namespace plus managed identity in Azure, a connection string locally.
builder.Services.AddSingleton<ServiceBusClient>(sp =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    if (cfg["AzureWebJobsServiceBus:fullyQualifiedNamespace"] is { Length: > 0 } fullyQualifiedNamespace)
        return new ServiceBusClient(fullyQualifiedNamespace, new DefaultAzureCredential());
    var connection = cfg["AzureWebJobsServiceBus"]
        ?? throw new InvalidOperationException("AzureWebJobsServiceBus is required.");
    return new ServiceBusClient(connection);
});

static string ResolveErpApiBaseUrl(IConfiguration cfg) =>
    cfg["services:erp-api:https:0"]
        ?? cfg["services:erp-api:http:0"]
        ?? cfg["Erp:ApiBaseUrl"]
        ?? throw new InvalidOperationException("Erp API base URL is required (service discovery or Erp:ApiBaseUrl).");

// In Azure erp-api requires sign-in; every client below, the notification webhook included,
// presents the demo service key (Demo__ServiceKey).
builder.Services.AddDemoServiceKey(builder.Configuration, ResolveErpApiBaseUrl(builder.Configuration));

// The ERP client records its calls per customer for the adapter MCP server's adapter_get_last_call.
ErpAdapterMcp.AddErpApiClient(builder.Services, ResolveErpApiBaseUrl(builder.Configuration));

builder.Services.AddHttpClient<IServiceModeClient, ServiceModeClient>(c =>
{
    c.BaseAddress = new Uri(ResolveErpApiBaseUrl(builder.Configuration));
    c.Timeout = TimeSpan.FromSeconds(2);
});

builder.Services.AddHttpClient<IHandoffModeClient, HandoffModeClient>(c =>
{
    c.BaseAddress = new Uri(ResolveErpApiBaseUrl(builder.Configuration));
    c.Timeout = TimeSpan.FromSeconds(2);
});

builder.Services.AddHttpClient<IProcessingDelayClient, ProcessingDelayClient>(c =>
{
    c.BaseAddress = new Uri(ResolveErpApiBaseUrl(builder.Configuration));
    c.Timeout = TimeSpan.FromSeconds(2);
});

builder.Services.AddHttpClient<IHandoffJobRegistration, HandoffJobRegistration>(c =>
    c.BaseAddress = new Uri(ResolveErpApiBaseUrl(builder.Configuration)));

builder.Services.AddNimBus(n =>
{
    n.AddPipelineBehavior<LoggingMiddleware>();
    n.AddPipelineBehavior<ValidationMiddleware>();
    n.AddPipelineBehavior<ServiceModeMiddleware>();
    // Runs after the service-mode gate: don't delay messages that are being rejected,
    // but hold the rest for the configured time before their handler runs.
    n.AddPipelineBehavior<ProcessingDelayMiddleware>();
    if (E2eSettings.IsEnabled(builder.Configuration, builder.Environment)) n.AddPipelineBehavior<E2eMiddleware>();
});

// The deferred-processor BackgroundService is intentionally NOT registered here —
// ErpDeferredProcessorFunction's [ServiceBusTrigger] owns the trigger subscription
// directly. The shared dispatch body lives in NimBus.SDK.Hosting.DeferredMessageDispatcher.
builder.Services.AddNimBusSubscriber(
    configure: options =>
    {
        options.Endpoint = "ErpEndpoint";
        // Demo: store the failing handler's stack trace so the WebApp's "Technical details"
        // shows it. Off by default in the SDK; a production adapter decides this deliberately.
        options.IncludeStackTraceInErrorResponses = true;
    },
    configureBuilder: sub =>
    {
        sub.AddHandlersFromAssemblyContaining<CrmAccountCreatedHandler>();

        // Request/reply responder — request handlers are registered explicitly
        // (not assembly-scanned); the reply travels back on CrmEndpoint-reply.
        sub.AddRequestHandler<ErpCreditCheckRequested, ErpCreditCheckResult, ErpCreditCheckRequestedHandler>();

        // Retry showcase: a rate-limited call (the "Rate limited" error-mode reason) is retried by
        // NimBus; every other failure is recorded as Failed on its first attempt. Policies configured
        // here replace a provider registered in DI, so the E2E profile's scripted rule is added to
        // the same provider instead of relying on the one AddE2eExecution registers.
        sub.ConfigureRetryPolicies(policies =>
        {
            ErpResilience.ConfigureRetries(policies);
            if (E2eSettings.IsEnabled(builder.Configuration, builder.Environment)) policies.AddE2eRetryRule();
        });
    });

// Demo notifications: when an inbound ERP message fails, dead-letters, or blocks its session,
// NimBus fires a webhook to the ERP API, which surfaces it as a live operator alert in Erp.Web.
// Reuses the same erp-api base URL the adapter already calls; AddNimBus above registered the
// MessageLifecycleNotifier this path depends on. A JSON Template keeps the payload stable (and
// exercises the channel's JSON-string escaping for quotes/newlines in error text).
builder.Services.AddNimBusNotifications(channels =>
{
    channels.AddWebhook(opts =>
    {
        opts.Url = ResolveErpApiBaseUrl(builder.Configuration).TrimEnd('/') + "/api/webhooks/notifications";
        opts.MinSeverity = NotificationSeverity.Warning; // passes Error + Critical, skips Info noise
        opts.Template =
            "{\"severity\":\"{Severity}\",\"title\":\"{Title}\",\"message\":\"{Message}\"," +
            "\"eventId\":\"{EventId}\",\"eventTypeId\":\"{EventTypeId}\",\"messageId\":\"{MessageId}\"," +
            "\"correlationId\":\"{CorrelationId}\",\"errorDetails\":\"{ErrorDetails}\"}";
    });
}, options =>
{
    options.NotifyOnFailure = true;      // Error    (service-mode reject, handler throw)
    options.NotifyOnDeadLetter = true;   // Critical (retries exhausted)
    options.NotifyOnSessionBlock = true; // Critical (default-on for this path anyway)
});

builder.Services.AddE2eExecution(builder.Configuration, builder.Environment, ResolveErpApiBaseUrl(builder.Configuration));

// The adapter's read-only MCP server at /api/mcp, for operations agents that look
// into ERP while they work on a failed message. Only with an Entra adapter registration
// (AdapterMcp__TenantId, AdapterMcp__Audience); without one AdapterMcpFunction answers 404.
ErpAdapterMcp.AddServer(builder.Services, builder.Configuration);
builder.Build().Run();
