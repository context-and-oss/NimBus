using CrmErpDemo.Contracts.Events;
using NimBus.SDK.EventHandlers;
using OrderProcess.Workflow;

namespace OrderProcess.Handlers;

// One handler per message the process manager consumes. Each only names the transition; what
// the transition does is in OrderWorkflow, and how it is applied in OrderProcessManager.

/// <summary>A placed order starts its workflow.</summary>
public sealed class CrmOrderPlacedHandler(OrderProcessManager process) : IEventHandler<CrmOrderPlaced>
{
    public Task Handle(CrmOrderPlaced message, IEventHandlerContext context, CancellationToken cancellationToken = default) =>
        process.StartAsync(message, context, cancellationToken);
}

/// <summary>ERP's answer to ReserveOrderStock when it has the stock.</summary>
public sealed class ErpStockReservedHandler(OrderProcessManager process) : IEventHandler<ErpStockReserved>
{
    public Task Handle(ErpStockReserved message, IEventHandlerContext context, CancellationToken cancellationToken = default) =>
        process.AdvanceAsync(message.OrderId, context, (workflow, now) => workflow.StockReserved(message, now), cancellationToken);
}

/// <summary>ERP's answer to ReserveOrderStock when it does not have the stock.</summary>
public sealed class ErpStockRejectedHandler(OrderProcessManager process) : IEventHandler<ErpStockRejected>
{
    public Task Handle(ErpStockRejected message, IEventHandlerContext context, CancellationToken cancellationToken = default) =>
        process.AdvanceAsync(message.OrderId, context, (workflow, now) => workflow.StockRejected(message, now), cancellationToken);
}

/// <summary>ERP's answer to IssueOrderInvoice when it invoiced the order.</summary>
public sealed class ErpInvoiceIssuedHandler(OrderProcessManager process) : IEventHandler<ErpInvoiceIssued>
{
    public Task Handle(ErpInvoiceIssued message, IEventHandlerContext context, CancellationToken cancellationToken = default) =>
        process.AdvanceAsync(message.OrderId, context, (workflow, now) => workflow.InvoiceIssued(message, now), cancellationToken);
}

/// <summary>ERP's answer to IssueOrderInvoice when it would not invoice the order.</summary>
public sealed class ErpInvoiceRefusedHandler(OrderProcessManager process) : IEventHandler<ErpInvoiceRefused>
{
    public Task Handle(ErpInvoiceRefused message, IEventHandlerContext context, CancellationToken cancellationToken = default) =>
        process.AdvanceAsync(message.OrderId, context, (workflow, now) => workflow.InvoiceRefused(message, now), cancellationToken);
}

/// <summary>ERP's answer to ReleaseOrderStock.</summary>
public sealed class ErpStockReleasedHandler(OrderProcessManager process) : IEventHandler<ErpStockReleased>
{
    public Task Handle(ErpStockReleased message, IEventHandlerContext context, CancellationToken cancellationToken = default) =>
        process.AdvanceAsync(message.OrderId, context, (workflow, now) => workflow.StockReleased(message, now), cancellationToken);
}
