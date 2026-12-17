using CrmErpDemo.Contracts.Commands;
using Erp.Adapter.Functions.Clients;
using Microsoft.Extensions.Logging;
using NimBus.SDK.EventHandlers;

namespace Erp.Adapter.Functions.Handlers;

/// <summary>
/// Executes the compensation step of the order process: asks ERP to put the stock reserved for
/// an order back on hand. ERP answers with ErpStockReleased.
/// </summary>
public sealed class ReleaseOrderStockHandler(
    IErpApiClient erp,
    IServiceModeClient modeClient,
    ILogger<ReleaseOrderStockHandler> logger)
    : IEventHandler<ReleaseOrderStock>
{
    public async Task Handle(ReleaseOrderStock message, IEventHandlerContext context, CancellationToken cancellationToken = default)
    {
        await ErrorModeGuard.ThrowIfEnabledAsync(modeClient, context, logger, cancellationToken);

        logger.LogInformation("Releasing the stock reserved for order {OrderId} (reason: {Reason})", message.OrderId, message.Reason ?? "<none>");
        await erp.ReleaseOrderStockAsync(
            message.OrderId,
            new ReleaseStockPayload(message.Reason, context.CorrelationId),
            cancellationToken);
    }
}
