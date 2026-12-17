using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NimBus.Core.Events;

namespace CrmErpDemo.Contracts.Events;

[Description("Published by ERP when the stock reserved for an order is back on hand.")]
[SessionKey(nameof(OrderId))]
public class ErpStockReleased : Event
{
    public static readonly ErpStockReleased Example = new()
    {
        OrderId = Guid.Parse("0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61"),
        Sku = "CHAIR-01",
        Quantity = 4,
    };

    [Required]
    [Description("The CRM order identifier. Workflow id and session key of every message in the order process.")]
    public Guid OrderId { get; set; }

    [Required]
    [Description("The stock keeping unit released.")]
    public string Sku { get; set; } = string.Empty;

    [Description("How many units went back on hand.")]
    public int Quantity { get; set; }
}
