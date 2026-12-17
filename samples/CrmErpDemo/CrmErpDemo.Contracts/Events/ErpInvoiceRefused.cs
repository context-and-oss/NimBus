using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NimBus.Core.Events;

namespace CrmErpDemo.Contracts.Events;

[Description("Published by ERP when it will not invoice an order, for example because the customer is on credit hold. A business outcome, not a failure: the process manager releases the reserved stock.")]
[SessionKey(nameof(OrderId))]
public class ErpInvoiceRefused : Event
{
    public static readonly ErpInvoiceRefused Example = new()
    {
        OrderId = Guid.Parse("0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61"),
        Reason = "Customer C-100245 is on credit hold",
    };

    [Required]
    [Description("The CRM order identifier. Workflow id and session key of every message in the order process.")]
    public Guid OrderId { get; set; }

    [Required]
    [Description("Why ERP refused to invoice, in words a salesperson can read.")]
    public string Reason { get; set; } = string.Empty;
}
