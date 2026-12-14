using NimBus.Resolver;
using NimBus.Core.Extensions;
using NimBus.MessageStore;
using NimBus.MessageStore.SqlServer;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Azure.Functions.Worker.OpenTelemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = FunctionsApplication.CreateBuilder(args);

builder.ConfigureFunctionsWebApplication();

builder.AddServiceDefaults(options => options.UseStandardResilienceHandler = true);

// Configure OpenTelemetry for distributed tracing and metrics
builder.Services
    .AddOpenTelemetry()
    .UseFunctionsWorkerDefaults();

builder.Services.AddNimBusResolverHttpClientTraceFilter();

// Suppress noisy framework/SDK categories by default, then apply Logging:LogLevel:*
// configuration so deployments can override any category via environment variables.
// Structured logs flow through Microsoft.Extensions.Logging + OpenTelemetry (ADR-006),
// avoiding duplicate console-sink ingestion into Log Analytics.
builder.Logging.AddFilter("Azure", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Identity", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Logging.AddFilter("Polly", LogLevel.Warning);
builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));

var storageProvider = ResolverStorageProvider.Select(builder.Configuration);

builder.Services.AddNimBus(nimbus =>
{
    if (ResolverStorageProvider.IsSqlServer(storageProvider))
    {
        nimbus.AddSqlServerMessageStore();
    }
    else
    {
        nimbus.AddCosmosDbMessageStore();
    }
});

builder.Services.AddResolver();

builder.Build().Run();
