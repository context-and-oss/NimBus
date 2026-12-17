using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NimBus.Core.Events;

namespace CrmErpDemo.Contracts.Events;

[Description("Published by ERP when the stock for an order is reserved. The stock on hand is already reduced.")]
[SessionKey(nameof(OrderId))]
public class ErpStockReserved : Event
{
    public static readonly ErpStockReserved Example = new()
    {
        OrderId = Guid.Parse("0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61"),
        Sku = "CHAIR-01",
        Quantity = 4,
        ReservedAt = new DateTimeOffset(2026, 9, 21, 9, 30, 2, TimeSpan.Zero),
    };

    [Required]
    [Description("The CRM order identifier. Workflow id and session key of every message in the order process.")]
    public Guid OrderId { get; set; }

    [Required]
    [Description("The stock keeping unit reserved.")]
    public string Sku { get; set; } = string.Empty;

    [Description("How many units are reserved.")]
    public int Quantity { get; set; }

    [Description("When ERP reserved the stock.")]
    public DateTimeOffset ReservedAt { get; set; }
}
