using Crm.Adapter.Clients;
using CrmErpDemo.Contracts.Events;
using NimBus.SDK.EventHandlers;

namespace Crm.Adapter.Handlers;

/// <summary>
/// Stores what the order process manager reports about an order. CRM decides nothing here: the
/// process manager owns the order's workflow, and this keeps CRM's copy of its status current.
/// The statuses of one order arrive on one session, so a later status never overtakes an earlier
/// one, also when an earlier one failed and waits for an operator.
/// </summary>
public sealed class OrderStatusChangedHandler(ICrmApiClient crm, ILogger<OrderStatusChangedHandler> logger) : IEventHandler<OrderStatusChanged>
{
    public async Task Handle(OrderStatusChanged message, IEventHandlerContext context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Order {OrderId} is now {Status}", message.OrderId, message.Status);
        await crm.SetOrderStatusAsync(
            message.OrderId,
            new OrderStatusPayload(message.Status.ToString(), message.InvoiceNumber, message.Reason, message.ChangedAt),
            cancellationToken);
    }
}
