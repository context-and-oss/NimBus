namespace Erp.Api.Entities;

/// <summary>A stocked product. The rows come from the demo's fixed product catalog.</summary>
public class Item
{
    public string Sku { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }

    /// <summary>Units free to reserve. A reservation takes them off; a release puts them back.</summary>
    public int OnHand { get; set; }
}
