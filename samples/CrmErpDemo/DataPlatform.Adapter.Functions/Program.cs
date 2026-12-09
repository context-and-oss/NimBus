using Azure.Data.Tables;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using CrmErpDemo.Contracts.Events;
using DataPlatform.Adapter.Functions.Handlers;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Azure.Functions.Worker.OpenTelemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NimBus.Core.CloudEvents;
using NimBus.Core.Inbox;
using NimBus.Inbox.AzureTables;
using NimBus.SDK.Extensions;

var builder = FunctionsApplication.CreateBuilder(args);

builder.ConfigureFunctionsWebApplication();
builder.AddServiceDefaults(options => options.UseStandardResilienceHandler = true);

builder.Services
    .AddOpenTelemetry()
    .UseFunctionsWorkerDefaults();

// The same filters as erp-adapter and crm-adapter: keep the per-request Azure SDK, HttpClient
// and Polly chatter out of the logs.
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

// Reuse the Functions host account. Aspire supplies a local Azurite connection
// string or a primary Table service URI and the adapter's identity in Azure.
const string inboxTableName = "DataPlatformInbox";
var inboxTable = builder.Configuration["AzureWebJobsStorage:tableServiceUri"] is { Length: > 0 } tableUri
    ? new TableClient(new Uri(tableUri), inboxTableName, new DefaultAzureCredential())
    : new TableClient(builder.Configuration["AzureWebJobsStorage"]
        ?? throw new InvalidOperationException("AzureWebJobsStorage is required for the DataPlatform inbox."), inboxTableName);
await inboxTable.CreateIfNotExistsAsync();
builder.Services.AddNimBusAzureTableInbox(inboxTable);

// Register EnrichedContactHandler for DI resolution. The SP-factory below resolves it
// ONCE at ISubscriberClient construction and captures it for the lifetime of the host, so
// Singleton is the honest lifetime (its only dependency, ILogger<T>, is itself a singleton).
builder.Services.AddSingleton<EnrichedContactHandler>();

// AutoDetect is required now that Erp.Api publishes CloudEvents-binary: the body is the
// raw domain JSON (not the native MessageContent envelope), so a native-only subscriber
// would mis-parse ErpCustomerCreated. Native messages are still handled untouched.
builder.Services.AddNimBusSubscriber(
    configure: options =>
    {
        options.Endpoint = "DataPlatformEndpoint";
        // Demo: store the failing handler's stack trace so the WebApp's "Technical details"
        // shows it. Off by default in the SDK; a production adapter decides this deliberately.
        options.IncludeStackTraceInErrorResponses = true;
        options.UseCloudEvents(ce => ce.Mode = CompatibilityMode.AutoDetect);
    },
    configureBuilder: sub =>
    {
        sub.UseInbox(options => options.DeduplicationStore = InboxStore.AzureTable);
        sub.AddHandler<ErpCustomerCreated, ErpCustomerCreatedHandler>();

        // Consume the AI-agent enriched-contact event on this endpoint.
        // The event has no compiled IEvent class; it is identified only by its EventTypeId string.
        // Use the DI-aware overload so EnrichedContactHandler receives its ILogger from the container.
        sub.AddDynamicHandler("crm.contact.enriched.v1", sp => sp.GetRequiredService<EnrichedContactHandler>());
    });

builder.Build().Run();
