using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NimBus.Core.Events;

namespace CrmErpDemo.Contracts.Events;

[Description("Published by ERP when it has invoiced an order.")]
[SessionKey(nameof(OrderId))]
public class ErpInvoiceIssued : Event
{
    public static readonly ErpInvoiceIssued Example = new()
    {
        OrderId = Guid.Parse("0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61"),
        InvoiceNumber = "INV-200031",
        Amount = 5180.00m,
        IssuedAt = new DateTimeOffset(2026, 9, 21, 9, 30, 5, TimeSpan.Zero),
    };

    [Required]
    [Description("The CRM order identifier. Workflow id and session key of every message in the order process.")]
    public Guid OrderId { get; set; }

    [Required]
    [Description("The ERP invoice number (human-readable reference).")]
    public string InvoiceNumber { get; set; } = string.Empty;

    [Description("The invoiced amount: quantity times unit price.")]
    public decimal Amount { get; set; }

    [Description("When ERP issued the invoice.")]
    public DateTimeOffset IssuedAt { get; set; }
}
