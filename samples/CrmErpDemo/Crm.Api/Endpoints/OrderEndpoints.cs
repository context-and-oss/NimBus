using Crm.Api.Entities;
using CrmErpDemo.Contracts.Demo;
using CrmErpDemo.Contracts.Events;
using Microsoft.EntityFrameworkCore;
using NimBus.SDK;

namespace Crm.Api.Endpoints;

/// <summary>
/// Sales orders. Placing one publishes CrmOrderPlaced, which starts the order process; after
/// that CRM only records the status the process manager reports (OrderStatusChanged, through
/// the adapter).
/// </summary>
public static class OrderEndpoints
{
    /// <summary>The most units one order can ask for; the contracts allow the same.</summary>
    public const int MaxQuantity = 10000;

    public static void MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/orders");

        // Paged like /api/accounts. Each row carries its account's name, so the Orders list does
        // not have to load every account to show it.
        group.MapGet("/", async (
            int? page, int? pageSize, string? q, string? status, Guid? accountId,
            HttpResponse response, CrmDbContext db, CancellationToken cancellationToken) =>
        {
            IQueryable<Order> orders = db.Orders;
            if (!string.IsNullOrWhiteSpace(status))
            {
                orders = orders.Where(o => o.Status == status);
            }

            if (accountId is { } account)
            {
                orders = orders.Where(o => o.AccountId == account);
            }

            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim();
                orders = orders.Where(o =>
                    o.Sku.Contains(term) || o.Status.Contains(term) ||
                    (o.InvoiceNumber != null && o.InvoiceNumber.Contains(term)));
            }

            return await orders
                .OrderByDescending(o => o.CreatedAt).ThenBy(o => o.Id)
                .Select(o => new OrderListItem(
                    o.Id, o.AccountId, o.Sku, o.Quantity, o.UnitPrice, o.Status, o.StatusReason, o.InvoiceNumber,
                    o.CreatedAt, o.UpdatedAt,
                    db.Accounts.Where(a => a.Id == o.AccountId).Select(a => a.LegalName).FirstOrDefault()))
                .ToListResultAsync(page, pageSize, response, cancellationToken);
        });

        group.MapGet("/{id:guid}", async (Guid id, CrmDbContext db) =>
            await db.Orders.FindAsync(id) is { } order ? Results.Ok(order) : Results.NotFound());

        // Places an order: one product, at the catalog's price. Saved, then published straight
        // to Service Bus, as every CRM event is.
        group.MapPost("/", async (PlaceOrderRequest request, CrmDbContext db, IPublisherClient publisher) =>
        {
            if (ProductCatalog.Find(request.Sku) is not { } product)
                return Invalid($"'{request.Sku}' is not a product. Known: {string.Join(", ", ProductCatalog.All.Select(p => p.Sku))}.");
            if (request.Quantity is < 1 or > MaxQuantity)
                return Invalid($"quantity must be between 1 and {MaxQuantity}.");
            var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == request.AccountId && !a.IsDeleted);
            if (account is null)
                return Invalid($"Account {request.AccountId} does not exist.");

            var order = new Order
            {
                Id = Guid.NewGuid(),
                AccountId = request.AccountId,
                Sku = product.Sku,
                Quantity = request.Quantity,
                UnitPrice = product.UnitPrice,
                Status = nameof(OrderStatus.Placed),
                CreatedAt = DateTimeOffset.UtcNow,
            };

            db.Orders.Add(order);
            await db.SaveChangesAsync();
            await publisher.Publish(new CrmOrderPlaced
            {
                OrderId = order.Id,
                AccountId = order.AccountId,
                // The customer ERP knows the account as. An account that began in ERP is known
                // there by this id only: ERP was never told the CRM account id.
                ErpCustomerId = account.ErpCustomerId,
                Sku = order.Sku,
                Quantity = order.Quantity,
                UnitPrice = order.UnitPrice,
                PlacedAt = order.CreatedAt,
            });
            return Results.Created($"/api/orders/{order.Id}", order);
        });

        // Called by the CRM adapter for each OrderStatusChanged. The statuses of one order
        // arrive in the order they happened (one session per order), so the last one stored is
        // the current one. Publishes nothing.
        group.MapPut("/{id:guid}/status", async (Guid id, OrderStatusRequest request, CrmDbContext db) =>
        {
            if (!Enum.TryParse<OrderStatus>(request.Status, ignoreCase: false, out var status) || !Enum.IsDefined(status))
                return Invalid($"'{request.Status}' is not an order status.");

            var order = await db.Orders.FindAsync(id);
            if (order is null) return Results.NotFound();

            order.Status = status.ToString();
            order.InvoiceNumber = request.InvoiceNumber ?? order.InvoiceNumber;
            order.StatusReason = request.Reason ?? order.StatusReason;
            order.UpdatedAt = request.ChangedAt ?? DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            return Results.Ok(order);
        });

        // What can be ordered: the demo's fixed catalog, which ERP stocks.
        app.MapGet("/api/products", () => Results.Ok(ProductCatalog.All));
    }

    private static IResult Invalid(string detail) =>
        Results.Problem(detail: detail, statusCode: StatusCodes.Status422UnprocessableEntity, title: "CRM rejected the order");
}

/// <summary>The body of <c>POST /api/orders</c>.</summary>
public record PlaceOrderRequest(Guid AccountId, string Sku, int Quantity);

/// <summary>The body of <c>PUT /api/orders/{id}/status</c>.</summary>
public record OrderStatusRequest(string Status, string? InvoiceNumber, string? Reason, DateTimeOffset? ChangedAt);

/// <summary>An order in the list, with the name of its account.</summary>
public sealed record OrderListItem(
    Guid Id, Guid AccountId, string Sku, int Quantity, decimal UnitPrice, string Status, string? StatusReason,
    string? InvoiceNumber, DateTimeOffset CreatedAt, DateTimeOffset? UpdatedAt, string? AccountLegalName);
