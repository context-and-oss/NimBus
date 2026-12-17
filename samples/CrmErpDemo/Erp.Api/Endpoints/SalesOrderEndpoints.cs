using System.Globalization;
using CrmErpDemo.Contracts.Events;
using Erp.Api.Entities;
using Microsoft.EntityFrameworkCore;
using NimBus.SDK;

namespace Erp.Api.Endpoints;

/// <summary>
/// The order process on the ERP side. The order process manager sends ERP one command per step
/// (reserve stock, issue invoice, release stock); the adapter turns each into one of the three
/// PUT routes below, and each route answers with an event through the outbox.
/// </summary>
public static class SalesOrderEndpoints
{
    public static void MapSalesOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var orders = app.MapGroup("/api/sales-orders");

        orders.MapGet("/", async (
            int? page, int? pageSize, string? q, string? status,
            HttpResponse response, ErpDbContext db, CancellationToken cancellationToken) =>
        {
            IQueryable<SalesOrder> rows = db.SalesOrders;
            if (!string.IsNullOrWhiteSpace(status))
            {
                rows = rows.Where(o => o.Status == status);
            }

            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim();
                rows = rows.Where(o =>
                    o.Sku.Contains(term) || o.Status.Contains(term) ||
                    (o.InvoiceNumber != null && o.InvoiceNumber.Contains(term)));
            }

            // Each row carries its customer's name and number, so the list does not have to
            // load the customers to show them.
            return await rows
                .OrderByDescending(o => o.CreatedAt).ThenBy(o => o.Id)
                .Select(o => new SalesOrderListItem(
                    o.Id, o.CustomerId, o.CrmAccountId, o.Sku, o.Quantity, o.Status, o.StatusReason, o.InvoiceNumber, o.Amount,
                    o.CreatedAt, o.UpdatedAt,
                    db.Customers.Where(c => c.Id == o.CustomerId).Select(c => c.LegalName).FirstOrDefault(),
                    db.Customers.Where(c => c.Id == o.CustomerId).Select(c => c.CustomerNumber).FirstOrDefault()))
                .ToListResultAsync(page, pageSize, response, cancellationToken);
        });

        orders.MapGet("/{id:guid}", async (Guid id, ErpDbContext db) =>
            await db.SalesOrders.FindAsync(id) is { } order ? Results.Ok(order) : Results.NotFound());

        // ReserveOrderStock. Takes the stock and answers ErpStockReserved, or leaves it and
        // answers ErpStockRejected: too little stock is an outcome of the order, not a failure
        // of the message. The order row and the answer commit together, so a repeat of the
        // command finds the row and publishes nothing a second time.
        orders.MapPut("/{orderId:guid}/reservation", async (
            Guid orderId, ReserveStockRequest request, ErpDbContext db, IPublisherClient publisher) =>
        {
            if (string.IsNullOrWhiteSpace(request.Sku) || request.Quantity < 1)
                return Results.Problem(detail: "Sku and a quantity of at least 1 are required.", statusCode: StatusCodes.Status422UnprocessableEntity, title: "ERP rejected the reservation");

            if (await db.SalesOrders.FindAsync(orderId) is { } existing)
                return Results.Ok(existing);

            var order = new SalesOrder
            {
                Id = orderId,
                Sku = request.Sku,
                Quantity = request.Quantity,
                CreatedAt = DateTimeOffset.UtcNow,
            };

            await OutboxScope.RunAsync(db, async () =>
            {
                // One statement checks and takes the stock, so two orders for the last units
                // cannot both get them.
                var taken = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE dbo.Items SET OnHand = OnHand - {request.Quantity} WHERE Sku = {request.Sku} AND OnHand >= {request.Quantity}");

                if (taken == 1)
                {
                    order.Status = SalesOrderStatus.Reserved;
                    db.SalesOrders.Add(order);
                    await db.SaveChangesAsync();
                    await Reply(publisher, orderId, request.CorrelationId, new ErpStockReserved
                    {
                        OrderId = orderId,
                        Sku = order.Sku,
                        Quantity = order.Quantity,
                        ReservedAt = order.CreatedAt,
                    });
                    return;
                }

                var onHand = await db.Items.Where(item => item.Sku == request.Sku).Select(item => (int?)item.OnHand).FirstOrDefaultAsync();
                order.Status = SalesOrderStatus.Rejected;
                order.StatusReason = onHand is { } available
                    ? string.Create(CultureInfo.InvariantCulture, $"Only {available} of {request.Sku} on hand, {request.Quantity} requested")
                    : $"ERP does not stock {request.Sku}";
                db.SalesOrders.Add(order);
                await db.SaveChangesAsync();
                await Reply(publisher, orderId, request.CorrelationId, new ErpStockRejected
                {
                    OrderId = orderId,
                    Sku = order.Sku,
                    RequestedQuantity = order.Quantity,
                    AvailableQuantity = onHand ?? 0,
                    Reason = order.StatusReason,
                });
            });
            return Results.Ok(order);
        });

        // IssueOrderInvoice. Answers ErpInvoiceIssued, or ErpInvoiceRefused when ERP has no
        // customer for the order or the customer is on credit hold. The customer is the one CRM
        // named, else the one linked to the CRM account: a customer that began in ERP does not
        // carry a CRM account id, so the account id alone would not find it. A refusal is again an
        // outcome: the process manager reacts to it by releasing the stock.
        orders.MapPut("/{orderId:guid}/invoice", async (
            Guid orderId, IssueInvoiceRequest request, ErpDbContext db, IPublisherClient publisher) =>
        {
            var order = await db.SalesOrders.FindAsync(orderId);
            if (order is null) return Results.NotFound();
            if (order.Status is SalesOrderStatus.Invoiced or SalesOrderStatus.InvoiceRefused) return Results.Ok(order);
            if (order.Status != SalesOrderStatus.Reserved)
                return Results.Problem(detail: $"Sales order {orderId} is {order.Status}; only a Reserved order can be invoiced.", statusCode: StatusCodes.Status409Conflict, title: "ERP cannot invoice the order");

            var customer = request.ErpCustomerId is { } customerId
                ? await db.Customers.FirstOrDefaultAsync(c => c.Id == customerId && !c.IsDeleted)
                : await db.Customers.FirstOrDefaultAsync(c => c.CrmAccountId == request.AccountId && !c.IsDeleted);
            var refusal = customer switch
            {
                null when request.ErpCustomerId is not null => $"ERP has no active customer {request.ErpCustomerId}",
                null => $"No ERP customer is linked to CRM account {request.AccountId}",
                { CreditHold: true } => $"Customer {customer.CustomerNumber} is on credit hold",
                _ => null,
            };
            // Drawn before the transaction: a number lost to a rollback is a gap, not a duplicate.
            var invoiceNumber = refusal is null ? await db.NextInvoiceNumberAsync() : null;

            await OutboxScope.RunAsync(db, async () =>
            {
                order.CrmAccountId = request.AccountId;
                order.CustomerId = customer?.Id;
                order.UpdatedAt = DateTimeOffset.UtcNow;

                if (refusal is not null)
                {
                    order.Status = SalesOrderStatus.InvoiceRefused;
                    order.StatusReason = refusal;
                    await db.SaveChangesAsync();
                    await Reply(publisher, orderId, request.CorrelationId, new ErpInvoiceRefused { OrderId = orderId, Reason = refusal });
                    return;
                }

                order.Status = SalesOrderStatus.Invoiced;
                order.InvoiceNumber = invoiceNumber;
                order.Amount = order.Quantity * request.UnitPrice;
                await db.SaveChangesAsync();
                await Reply(publisher, orderId, request.CorrelationId, new ErpInvoiceIssued
                {
                    OrderId = orderId,
                    InvoiceNumber = invoiceNumber!,
                    Amount = order.Amount.Value,
                    IssuedAt = order.UpdatedAt.Value,
                });
            });
            return Results.Ok(order);
        });

        // ReleaseOrderStock, the compensation: puts the held stock back and answers
        // ErpStockReleased.
        orders.MapPut("/{orderId:guid}/release", async (
            Guid orderId, ReleaseStockRequest request, ErpDbContext db, IPublisherClient publisher) =>
        {
            var order = await db.SalesOrders.FindAsync(orderId);
            if (order is null) return Results.NotFound();
            if (order.Status == SalesOrderStatus.Released) return Results.Ok(order);
            if (order.Status is not (SalesOrderStatus.Reserved or SalesOrderStatus.InvoiceRefused))
                return Results.Problem(detail: $"Sales order {orderId} is {order.Status} and holds no stock to release.", statusCode: StatusCodes.Status409Conflict, title: "ERP cannot release the stock");

            await OutboxScope.RunAsync(db, async () =>
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE dbo.Items SET OnHand = OnHand + {order.Quantity} WHERE Sku = {order.Sku}");
                order.Status = SalesOrderStatus.Released;
                order.StatusReason = request.Reason ?? order.StatusReason;
                order.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
                await Reply(publisher, orderId, request.CorrelationId, new ErpStockReleased
                {
                    OrderId = orderId,
                    Sku = order.Sku,
                    Quantity = order.Quantity,
                });
            });
            return Results.Ok(order);
        });

        var items = app.MapGroup("/api/items");

        items.MapGet("/", async (ErpDbContext db, CancellationToken cancellationToken) =>
            Results.Ok(await db.Items.OrderBy(item => item.Sku).ToListAsync(cancellationToken)));

        // A goods receipt: more stock on hand. Publishes nothing.
        items.MapPost("/{sku}/restock", async (string sku, RestockRequest request, ErpDbContext db) =>
        {
            if (request.Quantity is < 1 or > MaxRestock)
                return Results.Problem(detail: $"quantity must be between 1 and {MaxRestock}.", statusCode: StatusCodes.Status422UnprocessableEntity, title: "ERP rejected the goods receipt");

            var updated = await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE dbo.Items SET OnHand = OnHand + {request.Quantity} WHERE Sku = {sku}");
            return updated == 1
                ? Results.Ok(await db.Items.AsNoTracking().FirstAsync(item => item.Sku == sku))
                : Results.NotFound();
        });
    }

    /// <summary>The most one goods receipt can add.</summary>
    public const int MaxRestock = 10000;

    // An answer stays in the conversation of the command it answers: it carries that
    // command's correlation id, so the whole order shows as one conversation. A caller that
    // sends none (a test, a script) gets a new one.
    private static Task Reply(IPublisherClient publisher, Guid orderId, string? correlationId, NimBus.Core.Events.IEvent answer) =>
        publisher.Publish(
            answer,
            orderId.ToString(),
            string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString() : correlationId,
            messageId: null);
}

/// <summary>The body of the stock reservation route.</summary>
public record ReserveStockRequest(string Sku, int Quantity, string? CorrelationId = null);

/// <summary>The body of the invoice route.</summary>
public record IssueInvoiceRequest(Guid AccountId, decimal UnitPrice, string? CorrelationId = null, Guid? ErpCustomerId = null);

/// <summary>The body of the stock release route.</summary>
public record ReleaseStockRequest(string? Reason, string? CorrelationId = null);

/// <summary>The body of the goods receipt route.</summary>
public record RestockRequest(int Quantity);

/// <summary>A sales order in the list, with the name and number of its customer.</summary>
public sealed record SalesOrderListItem(
    Guid Id, Guid? CustomerId, Guid? CrmAccountId, string Sku, int Quantity, string Status, string? StatusReason,
    string? InvoiceNumber, decimal? Amount, DateTimeOffset CreatedAt, DateTimeOffset? UpdatedAt,
    string? CustomerLegalName, string? CustomerNumber);
