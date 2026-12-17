using CrmErpDemo.Contracts.Commands;
using CrmErpDemo.Contracts.Events;
using NimBus.Core.Endpoints;

namespace CrmErpDemo.Contracts.Endpoints;

// Order process showcase (docs/orchestration.md): a process manager that owns the state of
// each sales order and drives ERP one command at a time. It is its own endpoint because an
// endpoint cannot consume what it produces: ERP's answers have to arrive somewhere else.

/// <summary>
/// The order process manager: takes a placed order from CRM, commands ERP to reserve stock and
/// issue the invoice, and tells CRM how far the order has come.
/// </summary>
public sealed class OrderProcessEndpoint : Endpoint
{
    public OrderProcessEndpoint()
    {
        // What starts a workflow, and ERP's answer to each command.
        Consumes<CrmOrderPlaced>();
        Consumes<ErpStockReserved>();
        Consumes<ErpStockRejected>();
        Consumes<ErpInvoiceIssued>();
        Consumes<ErpInvoiceRefused>();
        Consumes<ErpStockReleased>();

        // One command per step. ErpEndpoint must stay the only consumer of each.
        Produces<ReserveOrderStock>();
        Produces<IssueOrderInvoice>();
        Produces<ReleaseOrderStock>();

        // The workflow's status, for CRM to show.
        Produces<OrderStatusChanged>();
    }

    /// <inheritdoc />
    public override ISystem System => new OrderProcessSystem();

    /// <inheritdoc />
    public override string Description =>
        "Order process manager. Consumes CrmOrderPlaced and ERP's stock and invoice outcomes; sends ERP the ReserveOrderStock, IssueOrderInvoice and ReleaseOrderStock commands; publishes OrderStatusChanged for CRM.";
}

internal sealed class OrderProcessSystem : ISystem
{
    public string SystemId => "OrderProcess";
}
