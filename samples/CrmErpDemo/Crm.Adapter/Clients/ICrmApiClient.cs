namespace Crm.Adapter.Clients;

public interface ICrmApiClient
{
    Task LinkErpAsync(Guid accountId, Guid erpCustomerId, string customerNumber, CancellationToken ct);
    Task UpsertFromErpAsync(Guid erpCustomerId, AccountUpsertPayload payload, CancellationToken ct);
    Task UpsertContactAsync(Guid contactId, ContactPayload payload, CancellationToken ct);
    Task MarkAccountByErpIdDeletedAsync(Guid erpCustomerId, CancellationToken ct);
    Task MarkContactDeletedAsync(Guid contactId, CancellationToken ct);

    // Reads for the adapter MCP server: null when crm-api has no such record.
    Task<CrmAccountRecord?> GetAccountByErpCustomerIdAsync(Guid erpCustomerId, CancellationToken ct);
    Task<CrmContactRecord?> GetContactAsync(Guid contactId, CancellationToken ct);
    Task<CrmOrderRecord?> GetOrderAsync(Guid orderId, CancellationToken ct);

    /// <summary>Stores the status the order process manager reported for an order.</summary>
    Task SetOrderStatusAsync(Guid orderId, OrderStatusPayload payload, CancellationToken ct);
}

public record OrderStatusPayload(string Status, string? InvoiceNumber, string? Reason, DateTimeOffset ChangedAt);

/// <summary>A CRM order as crm-api returns it, read for the adapter MCP server's <c>order</c> record.</summary>
public sealed record CrmOrderRecord(
    Guid Id, Guid AccountId, string Sku, int Quantity, decimal UnitPrice, string Status, string? StatusReason,
    string? InvoiceNumber, DateTimeOffset CreatedAt, DateTimeOffset? UpdatedAt);

// ErpCustomerId carries the ERP customer id from the inbound event. The CRM API
// resolves it to a local Account.Id via Accounts.ErpCustomerId before storing
// the contact, so the contact ends up linked to the correct CRM account.
// Origin defaults to "Erp" (the pre-existing behavior); the partner-lead handler
// passes "Partner" so partner-sourced contacts are distinguishable in the CRM UI.
public record ContactPayload(Guid? ErpCustomerId, string FirstName, string LastName, string? Email, string? Phone, string Origin = "Erp");
public record AccountUpsertPayload(Guid? CrmAccountId, string LegalName, string? TaxId, string CountryCode, string? CustomerNumber);
