using Azure.Messaging.ServiceBus;
using CrmErpDemo.Contracts.Endpoints;
using CrmErpDemo.Contracts.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using NimBus.Core.CloudEvents;
using NimBus.Core.Extensions;
using NimBus.Core.Outbox;
using NimBus.Core.Pipeline;
using NimBus.Outbox.SqlServer;
using NimBus.SDK.Extensions;
using NimBus.SDK.Hosting;
using OrderProcess;
using OrderProcess.Handlers;
using OrderProcess.Workflow;

// Order process manager — the orchestration showcase (docs/orchestration.md).
//
// One sales order is one workflow. The process manager keeps its state in its own database and
// drives ERP one command at a time, on the order's session:
//
//   CrmOrderPlaced                        -> ReserveOrderStock
//   ErpStockReserved                      -> IssueOrderInvoice
//   ErpStockRejected                      -> (done: Rejected)
//   ErpInvoiceIssued                      -> (done: Invoiced)
//   ErpInvoiceRefused                     -> ReleaseOrderStock   (the compensation)
//   ErpStockReleased                      -> (done: Cancelled)
//
// and tells CRM each time with OrderStatusChanged. NimBus owns the delivery: ordering per order,
// retries, deferral behind a failed message, the audit trail. The application owns the rest:
// the state, which message may follow which, and what to send next (Workflow/OrderWorkflow.cs).
//
// It is its own endpoint, not a part of the ERP adapter, because an endpoint cannot consume the
// events it produces: ERP's answers have to be delivered somewhere else.

const string Endpoint = nameof(OrderProcessEndpoint);

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults(options => options.UseStandardResilienceHandler = true);
builder.AddAzureServiceBusClient("servicebus");

var connectionString = builder.Configuration.GetConnectionString("orders")
    ?? throw new InvalidOperationException("ConnectionStrings:orders is required.");

// A context per transition, from a factory: the store opens the connection and the transaction
// itself (Workflow/SqlOrderWorkflowStore.cs).
builder.Services.AddDbContextFactory<OrderProcessDbContext>(options => options.UseSqlServer(connectionString));
builder.Services.AddSingleton<IOrderWorkflowStore, SqlOrderWorkflowStore>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<OrderProcessManager>();

// The outbox is registered before the publisher, which then writes to it instead of sending:
// a command leaves only if the state change that decided it is committed, and always then.
// The dispatcher below sends the committed rows.
builder.Services.AddNimBusSqlServerOutbox(connectionString);
builder.Services.AddNimBusPublisher(Endpoint);
builder.Services.AddSingleton(sp =>
    new OutboxDispatcherSender(sp.GetRequiredService<ServiceBusClient>().CreateSender(Endpoint)));
var outbox = builder.Configuration.GetSection("Outbox");
builder.Services.AddNimBusOutboxDispatcher(
    outbox.GetValue("PollingInterval", TimeSpan.FromSeconds(1)),
    outbox.GetValue("BatchSize", 100));

builder.Services.AddNimBus(n =>
{
    n.AddPipelineBehavior<LoggingMiddleware>();
    n.AddPipelineBehavior<ValidationMiddleware>();
});

builder.Services.AddNimBusSubscriber(
    configure: options =>
    {
        options.Endpoint = Endpoint;
        // Demo: store the failing handler's stack trace so the WebApp's "Technical details"
        // shows it. Off by default in the SDK; a production service decides this deliberately.
        options.IncludeStackTraceInErrorResponses = true;
        // CRM publishes native NimBus messages and ERP publishes CloudEvents; this endpoint
        // receives both.
        options.UseCloudEvents(ce => ce.Mode = CompatibilityMode.AutoDetect);
    },
    configureBuilder: sub => sub.AddHandlersFromAssemblyContaining<CrmOrderPlacedHandler>());
builder.Services.AddNimBusReceiver(opts =>
{
    opts.TopicName = Endpoint;
    opts.SubscriptionName = Endpoint;
    // The SDK defaults stay unless Receiver__* overrides them (only the load-test switch does).
    ReceiverSettings.Apply(opts, builder.Configuration);
});
builder.Services.AddNimBusDeferredProcessorHostedService(Endpoint);

var host = builder.Build();

// The tables, before the receiver starts. EnsureCreated is a no-op on the empty database Aspire
// creates, so the check is for this service's own table: HasTables would also be true for the
// outbox table alone. Retried, because SQL Server may still be starting.
var startupLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
for (var attempt = 1; ; attempt++)
{
    try
    {
        await using var db = await host.Services.GetRequiredService<IDbContextFactory<OrderProcessDbContext>>().CreateDbContextAsync();
        var creator = (IRelationalDatabaseCreator)db.GetService<IDatabaseCreator>();
        if (!await creator.ExistsAsync())
            await creator.CreateAsync();
        var workflowsExist = await db.Database.SqlQueryRaw<int>(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.OrderWorkflows', N'U') IS NOT NULL THEN 1 ELSE 0 END AS Value")
            .FirstAsync();
        if (workflowsExist == 0)
            await creator.CreateTablesAsync();

        await ((SqlServerOutbox)host.Services.GetRequiredService<IOutbox>()).EnsureTableExistsAsync();
        break;
    }
    catch (Exception exception) when (attempt < 10)
    {
        startupLogger.LogWarning(exception, "Startup init attempt {Attempt} failed: {Message}", attempt, exception.Message);
        await Task.Delay(TimeSpan.FromSeconds(3));
    }
}

host.Run();
