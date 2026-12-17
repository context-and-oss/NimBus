namespace CrmErpDemo.Contracts.Demo;

/// <summary>One product the demo sells.</summary>
/// <param name="Sku">The stock keeping unit, the key in both systems.</param>
/// <param name="Name">The name shown to people.</param>
/// <param name="UnitPrice">The price of one unit.</param>
/// <param name="OpeningStock">The stock ERP starts with, and returns to on a data reset.</param>
public sealed record Product(string Sku, string Name, decimal UnitPrice, int OpeningStock);

/// <summary>
/// The products of the order showcase. Fixed and shared, so CRM can offer exactly what ERP
/// stocks without a product sync between them.
/// </summary>
public static class ProductCatalog
{
    /// <summary>Every product, in the order the web apps list them.</summary>
    public static IReadOnlyList<Product> All { get; } =
    [
        new("CHAIR-01", "Office chair", 1295.00m, 120),
        new("DESK-02", "Height-adjustable desk", 3495.00m, 60),
        new("LAMP-03", "Desk lamp", 349.00m, 200),
        new("SHELF-04", "Bookshelf", 899.00m, 80),
        new("BOARD-05", "Whiteboard", 649.00m, 40),
    ];

    /// <summary>The product with this SKU, or null.</summary>
    public static Product? Find(string? sku) =>
        All.FirstOrDefault(product => string.Equals(product.Sku, sku, StringComparison.Ordinal));
}
