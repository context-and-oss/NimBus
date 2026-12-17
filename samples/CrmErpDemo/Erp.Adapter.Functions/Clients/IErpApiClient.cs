namespace Erp.Adapter.Functions.Clients;

public interface IErpApiClient
{
    Task<ErpCustomerResponse> UpsertCustomerAsync(Guid crmAccountId, CustomerUpsertPayload payload, CancellationToken ct);
    Task UpsertContactAsync(Guid contactId, ContactUpsertPayload payload, CancellationToken ct);
    Task MarkCustomerByCrmIdDeletedAsync(Guid crmAccountId, CancellationToken ct);
    Task MarkContactDeletedAsync(Guid contactId, CancellationToken ct);

    /// <summary>Looks up the ERP customer linked to a CRM account; null when none exists.</summary>
    Task<ErpCustomerStatusResponse?> GetCustomerByCrmAccountIdAsync(Guid crmAccountId, CancellationToken ct);

    /// <summary>The whole ERP customer linked to a CRM account, for the adapter MCP server; null when none exists.</summary>
    Task<ErpCustomerRecord?> GetCustomerByCrmIdAsync(Guid crmAccountId, CancellationToken ct);

    /// <summary>Places the ERP customer linked to a CRM account on credit hold; false when no customer exists.</summary>
    Task<bool> PlaceCreditHoldByCrmIdAsync(Guid crmAccountId, string? reason, CancellationToken ct);

    /// <summary>Asks ERP to reserve stock for an order. ERP answers with an event; a repeat changes nothing.</summary>
    Task ReserveOrderStockAsync(Guid orderId, ReserveStockPayload payload, CancellationToken ct);

    /// <summary>Asks ERP to invoice an order whose stock is reserved. ERP answers with an event; a repeat changes nothing.</summary>
    Task IssueOrderInvoiceAsync(Guid orderId, IssueInvoicePayload payload, CancellationToken ct);

    /// <summary>Asks ERP to put an order's reserved stock back on hand. ERP answers with an event; a repeat changes nothing.</summary>
    Task ReleaseOrderStockAsync(Guid orderId, ReleaseStockPayload payload, CancellationToken ct);

    /// <summary>ERP's side of a sales order, for the adapter MCP server; null when ERP has none for the order.</summary>
    Task<ErpSalesOrderRecord?> GetSalesOrderAsync(Guid orderId, CancellationToken ct);
}

// CorrelationId is the command's: ERP answers in the same conversation, so the whole order
// reads as one in nimbus-ops.
public record ReserveStockPayload(string Sku, int Quantity, string? CorrelationId);
public record IssueInvoicePayload(Guid AccountId, Guid? ErpCustomerId, decimal UnitPrice, string? CorrelationId);
public record ReleaseStockPayload(string? Reason, string? CorrelationId);

/// <summary>ERP's side of a sales order as erp-api returns it from <c>GET /api/sales-orders/{orderId}</c>.</summary>
public sealed record ErpSalesOrderRecord(
    Guid Id, Guid? CustomerId, Guid? CrmAccountId, string Sku, int Quantity, string Status, string? StatusReason,
    string? InvoiceNumber, decimal? Amount, DateTimeOffset CreatedAt, DateTimeOffset? UpdatedAt);

public record CustomerUpsertPayload(Guid? ErpCustomerId, string LegalName, string? TaxId, string CountryCode);
// CrmAccountId carries the CRM account id from the inbound event. The ERP API
// resolves it to a local Customer.Id via Customers.CrmAccountId before storing
// the contact, so the contact ends up linked to the correct ERP customer.
public record ContactUpsertPayload(Guid? CrmAccountId, string FirstName, string LastName, string? Email, string? Phone);
public record ErpCustomerResponse(Guid Id, string CustomerNumber, string LegalName);
public record ErpCustomerStatusResponse(Guid Id, string CustomerNumber, string LegalName, bool CreditHold, bool IsDeleted);
