using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NimBus.Core.Events;

namespace CrmErpDemo.Contracts.Events;

[Description("Published by the order process manager each time an order's workflow moves on. CRM stores the status it is told; it decides nothing. Session-keyed on OrderId, so CRM receives an order's statuses in the order they happened.")]
[SessionKey(nameof(OrderId))]
public class OrderStatusChanged : Event
{
    public static readonly OrderStatusChanged Example = new()
    {
        OrderId = Guid.Parse("0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61"),
        Status = OrderStatus.Invoiced,
        InvoiceNumber = "INV-200031",
        ChangedAt = new DateTimeOffset(2026, 9, 21, 9, 30, 6, TimeSpan.Zero),
    };

    [Required]
    [Description("The CRM order identifier. Workflow id and session key of every message in the order process.")]
    public Guid OrderId { get; set; }

    [Required]
    [Description("The status the order's workflow has reached.")]
    public OrderStatus Status { get; set; }

    [Description("The ERP invoice number, once the order is invoiced.")]
    public string? InvoiceNumber { get; set; }

    [Description("Why the order was rejected or cancelled, as ERP gave it.")]
    public string? Reason { get; set; }

    [Description("When the process manager recorded the status.")]
    public DateTimeOffset ChangedAt { get; set; }
}

/// <summary>Where an order is in its process, as the process manager reports it to CRM.</summary>
public enum OrderStatus
{
    /// <summary>Placed in CRM; the process manager has not reported yet.</summary>
    Placed = 0,

    /// <summary>ERP holds the stock; the invoice is requested.</summary>
    Reserved = 1,

    /// <summary>ERP could not reserve the stock. Final.</summary>
    Rejected = 2,

    /// <summary>ERP invoiced the order. Final.</summary>
    Invoiced = 3,

    /// <summary>ERP refused the invoice; the reserved stock is being released.</summary>
    Cancelling = 4,

    /// <summary>The reserved stock is back on hand. Final.</summary>
    Cancelled = 5,
}
