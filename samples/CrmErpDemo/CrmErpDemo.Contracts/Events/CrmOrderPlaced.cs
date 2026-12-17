using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NimBus.Core.Events;

namespace CrmErpDemo.Contracts.Events;

[Description("Published by CRM when a sales order is placed. Starts the order process: the process manager (OrderProcessEndpoint) is its only consumer.")]
[SessionKey(nameof(OrderId))]
public class CrmOrderPlaced : Event
{
    public static readonly CrmOrderPlaced Example = new()
    {
        OrderId = Guid.Parse("0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61"),
        AccountId = Guid.Parse("6f1c0a5e-4b2d-4e8a-9c3f-1a2b3c4d5e01"),
        ErpCustomerId = Guid.Parse("0b9e0c56-2f7a-4c1e-9d3e-6a1b2c3d4e5f"),
        Sku = "CHAIR-01",
        Quantity = 4,
        UnitPrice = 1295.00m,
        PlacedAt = new DateTimeOffset(2026, 9, 21, 9, 30, 0, TimeSpan.Zero),
    };

    [Required]
    [Description("The CRM order identifier. Workflow id and session key of every message in the order process.")]
    public Guid OrderId { get; set; }

    [Required]
    [Description("The CRM account the order is for.")]
    public Guid AccountId { get; set; }

    [Description("The ERP customer the account is linked to, when CRM knows it. Null for an account ERP has not answered for yet.")]
    public Guid? ErpCustomerId { get; set; }

    [Required]
    [Description("The stock keeping unit ordered.")]
    public string Sku { get; set; } = string.Empty;

    [Range(1, 10000)]
    [Description("How many units are ordered.")]
    public int Quantity { get; set; }

    [Range(0, 1000000)]
    [Description("Price of one unit, as quoted in CRM.")]
    public decimal UnitPrice { get; set; }

    [Description("When the order was placed in CRM.")]
    public DateTimeOffset PlacedAt { get; set; }
}
