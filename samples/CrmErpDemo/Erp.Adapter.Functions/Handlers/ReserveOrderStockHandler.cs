using CrmErpDemo.Contracts.Commands;
using Erp.Adapter.Functions.Clients;
using Microsoft.Extensions.Logging;
using NimBus.SDK.EventHandlers;

namespace Erp.Adapter.Functions.Handlers;

/// <summary>
/// Executes the first step of the order process: asks ERP to reserve the stock. ERP answers the
/// order process manager with ErpStockReserved or ErpStockRejected through its outbox. Too little
/// stock is one of those answers, not a failure, so this handler completes either way.
/// </summary>
public sealed class ReserveOrderStockHandler(
    IErpApiClient erp,
    IServiceModeClient modeClient,
    ILogger<ReserveOrderStockHandler> logger)
    : IEventHandler<ReserveOrderStock>
{
    public async Task Handle(ReserveOrderStock message, IEventHandlerContext context, CancellationToken cancellationToken = default)
    {
        await ErrorModeGuard.ThrowIfEnabledAsync(modeClient, context, logger, cancellationToken);

        logger.LogInformation("Reserving {Quantity} of {Sku} for order {OrderId}", message.Quantity, message.Sku, message.OrderId);
        await erp.ReserveOrderStockAsync(
            message.OrderId,
            new ReserveStockPayload(message.Sku, message.Quantity, context.CorrelationId),
            cancellationToken);
    }
}
