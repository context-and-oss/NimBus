using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NimBus.Core.Events;

namespace CrmErpDemo.Contracts.Commands;

[Description("Command from the order process manager: invoice this order in ERP. Exactly one consumer (ErpEndpoint), which answers with ErpInvoiceIssued or ErpInvoiceRefused.")]
[SessionKey(nameof(OrderId))]
public class IssueOrderInvoice : Command
{
    public static readonly IssueOrderInvoice Example = new()
    {
        OrderId = Guid.Parse("0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61"),
        AccountId = Guid.Parse("6f1c0a5e-4b2d-4e8a-9c3f-1a2b3c4d5e01"),
        ErpCustomerId = Guid.Parse("0b9e0c56-2f7a-4c1e-9d3e-6a1b2c3d4e5f"),
        Sku = "CHAIR-01",
        Quantity = 4,
        UnitPrice = 1295.00m,
    };

    [Required]
    [Description("The CRM order identifier. Workflow id and session key of every message in the order process.")]
    public Guid OrderId { get; set; }

    [Required]
    [Description("The CRM account to invoice. ERP invoices the customer linked to it.")]
    public Guid AccountId { get; set; }

    [Description("The ERP customer to invoice, as CRM named it when the order was placed. ERP falls back to the customer linked to AccountId when it is null.")]
    public Guid? ErpCustomerId { get; set; }

    [Required]
    [Description("The stock keeping unit on the invoice line.")]
    public string Sku { get; set; } = string.Empty;

    [Range(1, 10000)]
    [Description("How many units to invoice.")]
    public int Quantity { get; set; }

    [Range(0, 1000000)]
    [Description("Price of one unit.")]
    public decimal UnitPrice { get; set; }
}
