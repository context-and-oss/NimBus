using System.Globalization;
using CrmErpDemo.Contracts.Commands;
using CrmErpDemo.Contracts.Events;
using NimBus.Core.Events;

namespace OrderProcess.Workflow;

/// <summary>Where an order's workflow is. The last three are final.</summary>
public enum OrderWorkflowStatus
{
    /// <summary>ReserveOrderStock is sent; waiting for ERP's answer.</summary>
    AwaitingStock = 0,

    /// <summary>The stock is reserved and IssueOrderInvoice is sent; waiting for ERP's answer.</summary>
    AwaitingInvoice = 1,

    /// <summary>ERP refused the invoice and ReleaseOrderStock is sent; waiting for ERP's answer.</summary>
    Releasing = 2,

    /// <summary>Done: ERP invoiced the order.</summary>
    Invoiced = 3,

    /// <summary>Done: ERP could not reserve the stock. Nothing to undo.</summary>
    Rejected = 4,

    /// <summary>Done: the invoice was refused and the reserved stock is back on hand.</summary>
    Cancelled = 5,
}

/// <summary>A message a transition sends, with the id that identifies it for good.</summary>
/// <param name="MessageId">Derived from the workflow and the step, so sending the step again repeats the id.</param>
/// <param name="Message">The command or event.</param>
public sealed record OutgoingMessage(string MessageId, IEvent Message);

/// <summary>
/// The durable state of one order's process, and the only place its rules live. NimBus delivers
/// the messages in order and keeps their audit trail; which message may follow which, and what
/// to send next, is decided here.
/// </summary>
/// <remarks>
/// Each transition is deterministic: the same state and the same inbound message give the same
/// new state and the same outgoing message ids. Nothing here reads a clock, a random number or
/// the database, so every rule is tested without infrastructure.
/// </remarks>
public sealed class OrderWorkflow
{
    /// <summary>The order id from CRM: the workflow id, and the session id of every message.</summary>
    public Guid Id { get; set; }

    public OrderWorkflowStatus Status { get; set; }

    /// <summary>SQL Server's rowversion. A save fails when another writer changed the row first.</summary>
    public byte[] Version { get; set; } = [];

    /// <summary>The correlation id of the message that started the workflow. Every later message carries it.</summary>
    public string CorrelationId { get; set; } = string.Empty;

    /// <summary>The id of the CrmOrderPlaced message that started the workflow.</summary>
    public string OriginatingMessageId { get; set; } = string.Empty;

    public Guid AccountId { get; set; }

    /// <summary>The ERP customer CRM named for the account when the order was placed, if it knew one.</summary>
    public Guid? ErpCustomerId { get; set; }

    public string Sku { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }

    /// <summary>ERP's invoice number, once invoiced.</summary>
    public string? InvoiceNumber { get; set; }

    /// <summary>Why ERP rejected the reservation or refused the invoice.</summary>
    public string? Reason { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// The id of the message this workflow sends for <paramref name="step"/>. The ordinal counts
    /// how often the workflow has taken the step, which in this process is once; it is never a
    /// retry counter, so a retried transition sends the same id again.
    /// </summary>
    public string MessageIdFor(string step, int ordinal = 1) =>
        string.Create(CultureInfo.InvariantCulture, $"{Id:D}:{step}:{ordinal}");

    /// <summary>Starts the workflow for a placed order: asks ERP to reserve the stock.</summary>
    public static (OrderWorkflow Workflow, IReadOnlyList<OutgoingMessage> Outgoing) Start(
        CrmOrderPlaced placed, string messageId, string correlationId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(placed);

        var workflow = new OrderWorkflow
        {
            Id = placed.OrderId,
            Status = OrderWorkflowStatus.AwaitingStock,
            CorrelationId = correlationId,
            OriginatingMessageId = messageId,
            AccountId = placed.AccountId,
            ErpCustomerId = placed.ErpCustomerId,
            Sku = placed.Sku,
            Quantity = placed.Quantity,
            UnitPrice = placed.UnitPrice,
            CreatedAt = now,
            UpdatedAt = now,
        };

        return (workflow,
        [
            new OutgoingMessage(workflow.MessageIdFor("reserve-stock"), new ReserveOrderStock
            {
                OrderId = workflow.Id,
                Sku = workflow.Sku,
                Quantity = workflow.Quantity,
            }),
        ]);
    }

    /// <summary>ERP reserved the stock: ask for the invoice.</summary>
    public IReadOnlyList<OutgoingMessage> StockReserved(ErpStockReserved reserved, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(reserved);
        Move(OrderWorkflowStatus.AwaitingStock, OrderWorkflowStatus.AwaitingInvoice, nameof(ErpStockReserved), now);

        return
        [
            new OutgoingMessage(MessageIdFor("issue-invoice"), new IssueOrderInvoice
            {
                OrderId = Id,
                AccountId = AccountId,
                ErpCustomerId = ErpCustomerId,
                Sku = Sku,
                Quantity = Quantity,
                UnitPrice = UnitPrice,
            }),
            StatusChanged(OrderStatus.Reserved, now),
        ];
    }

    /// <summary>ERP could not reserve the stock: the order ends here, with nothing to undo.</summary>
    public IReadOnlyList<OutgoingMessage> StockRejected(ErpStockRejected rejected, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(rejected);
        Move(OrderWorkflowStatus.AwaitingStock, OrderWorkflowStatus.Rejected, nameof(ErpStockRejected), now);
        Reason = rejected.Reason;

        return [StatusChanged(OrderStatus.Rejected, now)];
    }

    /// <summary>ERP invoiced the order: done.</summary>
    public IReadOnlyList<OutgoingMessage> InvoiceIssued(ErpInvoiceIssued issued, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(issued);
        Move(OrderWorkflowStatus.AwaitingInvoice, OrderWorkflowStatus.Invoiced, nameof(ErpInvoiceIssued), now);
        InvoiceNumber = issued.InvoiceNumber;

        return [StatusChanged(OrderStatus.Invoiced, now)];
    }

    /// <summary>
    /// ERP refused the invoice. The stock is still reserved, so the workflow compensates: it asks
    /// ERP to release it, and stays open until ERP says it has.
    /// </summary>
    public IReadOnlyList<OutgoingMessage> InvoiceRefused(ErpInvoiceRefused refused, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(refused);
        Move(OrderWorkflowStatus.AwaitingInvoice, OrderWorkflowStatus.Releasing, nameof(ErpInvoiceRefused), now);
        Reason = refused.Reason;

        return
        [
            new OutgoingMessage(MessageIdFor("release-stock"), new ReleaseOrderStock { OrderId = Id, Reason = Reason }),
            StatusChanged(OrderStatus.Cancelling, now),
        ];
    }

    /// <summary>ERP released the stock: the order is cancelled.</summary>
    public IReadOnlyList<OutgoingMessage> StockReleased(ErpStockReleased released, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(released);
        Move(OrderWorkflowStatus.Releasing, OrderWorkflowStatus.Cancelled, nameof(ErpStockReleased), now);

        return [StatusChanged(OrderStatus.Cancelled, now)];
    }

    // A message the current status does not expect is not skipped: it throws, the message is
    // recorded as Failed, and an operator sees an order whose process went off its path.
    private void Move(OrderWorkflowStatus from, OrderWorkflowStatus to, string cause, DateTimeOffset now)
    {
        if (Status != from)
        {
            throw new InvalidOperationException(
                $"Order {Id:D} is {Status}; {cause} is only expected while it is {from}.");
        }

        Status = to;
        UpdatedAt = now;
    }

    private OutgoingMessage StatusChanged(OrderStatus status, DateTimeOffset now) =>
        new(MessageIdFor($"status-{status.ToString().ToLowerInvariant()}"), new OrderStatusChanged
        {
            OrderId = Id,
            Status = status,
            InvoiceNumber = InvoiceNumber,
            Reason = Reason,
            ChangedAt = now,
        });
}
