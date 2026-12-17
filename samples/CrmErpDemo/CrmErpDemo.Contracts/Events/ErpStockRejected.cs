using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NimBus.Core.Events;

namespace CrmErpDemo.Contracts.Events;

[Description("Published by ERP when it cannot reserve the stock for an order. A business outcome, not a failure: the command that asked completes.")]
[SessionKey(nameof(OrderId))]
public class ErpStockRejected : Event
{
    public static readonly ErpStockRejected Example = new()
    {
        OrderId = Guid.Parse("0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61"),
        Sku = "CHAIR-01",
        RequestedQuantity = 40,
        AvailableQuantity = 12,
        Reason = "Only 12 of CHAIR-01 on hand, 40 requested",
    };

    [Required]
    [Description("The CRM order identifier. Workflow id and session key of every message in the order process.")]
    public Guid OrderId { get; set; }

    [Required]
    [Description("The stock keeping unit that could not be reserved.")]
    public string Sku { get; set; } = string.Empty;

    [Description("How many units the order asked for.")]
    public int RequestedQuantity { get; set; }

    [Description("How many units ERP had on hand. Zero for an item ERP does not carry.")]
    public int AvailableQuantity { get; set; }

    [Required]
    [Description("Why ERP rejected the reservation, in words a salesperson can read.")]
    public string Reason { get; set; } = string.Empty;
}
