namespace Erp.Api.Entities;

/// <summary>
/// ERP's side of a CRM sales order: what the order process manager has asked ERP to do with it
/// so far. The row is created by the stock reservation, the first command of the process.
/// </summary>
public class SalesOrder
{
    /// <summary>The CRM order id: one order has the same id in CRM, ERP and the process manager.</summary>
    public Guid Id { get; set; }

    /// <summary>The ERP customer invoiced, once the invoice is issued.</summary>
    public Guid? CustomerId { get; set; }

    /// <summary>The CRM account the invoice was asked for.</summary>
    public Guid? CrmAccountId { get; set; }

    public string Sku { get; set; } = string.Empty;
    public int Quantity { get; set; }

    /// <summary>One of <see cref="SalesOrderStatus"/>.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Why the reservation was rejected, the invoice refused or the stock released.</summary>
    public string? StatusReason { get; set; }

    public string? InvoiceNumber { get; set; }
    public decimal? Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>The states of a <see cref="SalesOrder"/>.</summary>
public static class SalesOrderStatus
{
    /// <summary>The stock is taken off hand and held for the order.</summary>
    public const string Reserved = "Reserved";

    /// <summary>There was not enough stock; nothing is held.</summary>
    public const string Rejected = "Rejected";

    /// <summary>The order is invoiced.</summary>
    public const string Invoiced = "Invoiced";

    /// <summary>ERP would not invoice the order; the stock is still held.</summary>
    public const string InvoiceRefused = "InvoiceRefused";

    /// <summary>The held stock is back on hand.</summary>
    public const string Released = "Released";
}
