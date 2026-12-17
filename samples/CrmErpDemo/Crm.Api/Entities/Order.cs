namespace Crm.Api.Entities;

/// <summary>
/// A sales order placed in CRM. CRM decides only that it is placed: from then on the order
/// process manager drives it, and CRM stores the status the process manager reports.
/// </summary>
public class Order
{
    public Guid Id { get; set; }
    public Guid AccountId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }

    /// <summary>
    /// The name of an <see cref="CrmErpDemo.Contracts.Events.OrderStatus"/>: Placed until the
    /// process manager reports, then whatever it reported last.
    /// </summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Why the order was rejected or cancelled, as ERP gave it.</summary>
    public string? StatusReason { get; set; }

    public string? InvoiceNumber { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}
