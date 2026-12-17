using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NimBus.Core.Events;

namespace CrmErpDemo.Contracts.Commands;

[Description("Compensation command from the order process manager: put the stock reserved for this order back on hand. Exactly one consumer (ErpEndpoint), which answers with ErpStockReleased.")]
[SessionKey(nameof(OrderId))]
public class ReleaseOrderStock : Command
{
    public static readonly ReleaseOrderStock Example = new()
    {
        OrderId = Guid.Parse("0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61"),
        Reason = "Customer C-100245 is on credit hold",
    };

    [Required]
    [Description("The CRM order identifier. Workflow id and session key of every message in the order process.")]
    public Guid OrderId { get; set; }

    [Description("Why the reservation is released, recorded in the ERP audit trail.")]
    public string? Reason { get; set; }
}
