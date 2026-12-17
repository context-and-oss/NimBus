using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NimBus.Core.Events;

namespace CrmErpDemo.Contracts.Commands;

[Description("Command from the order process manager: reserve stock in ERP for this order. Exactly one consumer (ErpEndpoint), which answers with ErpStockReserved or ErpStockRejected.")]
[SessionKey(nameof(OrderId))]
public class ReserveOrderStock : Command
{
    public static readonly ReserveOrderStock Example = new()
    {
        OrderId = Guid.Parse("0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61"),
        Sku = "CHAIR-01",
        Quantity = 4,
    };

    [Required]
    [Description("The CRM order identifier. Workflow id and session key of every message in the order process.")]
    public Guid OrderId { get; set; }

    [Required]
    [Description("The stock keeping unit to reserve.")]
    public string Sku { get; set; } = string.Empty;

    [Range(1, 10000)]
    [Description("How many units to reserve.")]
    public int Quantity { get; set; }
}
