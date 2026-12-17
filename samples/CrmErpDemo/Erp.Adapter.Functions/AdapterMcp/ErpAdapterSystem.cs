using CrmErpDemo.Contracts.Commands;
using CrmErpDemo.Contracts.Events;
using Erp.Adapter.Functions.Clients;
using NimBus.Adapter.Mcp;

namespace Erp.Adapter.Functions.AdapterMcp;

/// <summary>
/// What the ERP adapter's MCP server shows of ERP: a customer by the CRM account it
/// came from, a sales order by its order id, how each message the adapter handles maps to ERP's
/// fields, and whether ERP is reachable. Everything is read through the adapter's own ERP clients.
/// </summary>
public sealed class ErpAdapterSystem(IErpApiClient erp, IServiceModeClient modes) : IAdapterSystem
{
    /// <summary>An ERP customer, keyed by the CRM account id it was created from.</summary>
    public const string Customer = "customer";

    /// <summary>ERP's side of a sales order, keyed by the order id CRM gave it.</summary>
    public const string SalesOrder = "salesOrder";

    private static readonly Dictionary<string, string> OrderSettings = new()
    {
        ["entity"] = SalesOrder,
        ["key"] = "the order id (a guid), the same in CRM, the order process manager and ERP",
        ["steps"] = "PUT /api/sales-orders/{orderId}/reservation, /invoice and /release; each answers with an event and changes nothing when repeated",
        ["outcomes"] = "too little stock, an unknown customer and a customer on credit hold are answered with an event (ErpStockRejected, ErpInvoiceRefused); the command still completes",
        ["serviceMode"] = "while ERP is in service mode the adapter rejects every message, which dead-letters it",
    };

    private static readonly Dictionary<string, string> Settings = new()
    {
        ["entity"] = Customer,
        ["key"] = "the CRM account id (a guid); ERP stores it on the customer as CrmAccountId",
        ["customerUpsert"] = "PUT /api/customers/by-crm/{crmAccountId}: creates the customer once, then updates it",
        ["countryCodeRule"] = "ISO 3166-1 alpha-2; ERP refuses any other value with 422",
        ["retries"] = "NimBus retries a rate-limited pricing call (ErpPricingThrottledException) up to 3 times; any other failure is Failed on its first attempt",
        ["serviceMode"] = "while ERP is in service mode the adapter rejects every message, which dead-letters it",
    };

    private static readonly Dictionary<string, AdapterMapping> Mappings = new(StringComparer.Ordinal)
    {
        [nameof(CrmAccountCreated)] = Mapping(
            new AdapterFieldMapping(nameof(CrmAccountCreated.AccountId), "CrmAccountId", "The customer's key; a new customer gets the next CustomerNumber"),
            new AdapterFieldMapping(nameof(CrmAccountCreated.LegalName), "LegalName"),
            new AdapterFieldMapping(nameof(CrmAccountCreated.TaxId), "TaxId"),
            new AdapterFieldMapping(nameof(CrmAccountCreated.CountryCode), "CountryCode", "Must be ISO 3166-1 alpha-2")),
        [nameof(CrmAccountUpdated)] = Mapping(
            new AdapterFieldMapping(nameof(CrmAccountUpdated.AccountId), "CrmAccountId"),
            new AdapterFieldMapping(nameof(CrmAccountUpdated.ErpCustomerId), "Id", "Finds the customer when no customer carries the CRM account id yet"),
            new AdapterFieldMapping(nameof(CrmAccountUpdated.LegalName), "LegalName"),
            new AdapterFieldMapping(nameof(CrmAccountUpdated.TaxId), "TaxId"),
            new AdapterFieldMapping(nameof(CrmAccountUpdated.CountryCode), "CountryCode", "Must be ISO 3166-1 alpha-2")),
        [nameof(CrmAccountDeleted)] = Mapping(
            new AdapterFieldMapping(nameof(CrmAccountDeleted.AccountId), "CrmAccountId", "The customer is kept and marked IsDeleted")),
        [nameof(CrmContactCreated)] = ContactMapping(),
        [nameof(CrmContactUpdated)] = ContactMapping(),
        [nameof(CrmContactDeleted)] = Mapping(
            new AdapterFieldMapping(nameof(CrmContactDeleted.ContactId), "ErpContact.Id", "The contact is kept and marked IsDeleted")),
        [nameof(ErpCreditCheckRequested)] = Mapping(
            new AdapterFieldMapping(nameof(ErpCreditCheckRequested.AccountId), "CrmAccountId", "Read only: answers NotFound, Deleted, OnHold or Active")),
        [nameof(PlaceCustomerOnCreditHold)] = Mapping(
            new AdapterFieldMapping(nameof(PlaceCustomerOnCreditHold.AccountId), "CrmAccountId", "Sets CreditHold; a customer that does not exist yet is skipped"),
            new AdapterFieldMapping(nameof(PlaceCustomerOnCreditHold.Reason), "(not stored)")),
        [nameof(ReserveOrderStock)] = OrderMapping(
            new AdapterFieldMapping(nameof(ReserveOrderStock.OrderId), "SalesOrder.Id", "Creates the sales order, Reserved or Rejected"),
            new AdapterFieldMapping(nameof(ReserveOrderStock.Sku), "SalesOrder.Sku", "The item whose OnHand is reduced"),
            new AdapterFieldMapping(nameof(ReserveOrderStock.Quantity), "SalesOrder.Quantity", "Taken off Item.OnHand when that many are on hand")),
        [nameof(IssueOrderInvoice)] = OrderMapping(
            new AdapterFieldMapping(nameof(IssueOrderInvoice.OrderId), "SalesOrder.Id", "Must be Reserved"),
            new AdapterFieldMapping(nameof(IssueOrderInvoice.ErpCustomerId), "SalesOrder.CustomerId", "The customer to invoice; none, a deleted one, or one on credit hold refuses the invoice"),
            new AdapterFieldMapping(nameof(IssueOrderInvoice.AccountId), "SalesOrder.CrmAccountId", "Finds the customer by its CrmAccountId when ErpCustomerId is null"),
            new AdapterFieldMapping(nameof(IssueOrderInvoice.UnitPrice), "SalesOrder.Amount", "Amount = Quantity x UnitPrice"),
            new AdapterFieldMapping(nameof(IssueOrderInvoice.Sku), "(not used: the reservation stored it)"),
            new AdapterFieldMapping(nameof(IssueOrderInvoice.Quantity), "(not used: the reservation stored it)")),
        [nameof(ReleaseOrderStock)] = OrderMapping(
            new AdapterFieldMapping(nameof(ReleaseOrderStock.OrderId), "SalesOrder.Id", "Its quantity goes back on Item.OnHand and the order becomes Released"),
            new AdapterFieldMapping(nameof(ReleaseOrderStock.Reason), "SalesOrder.StatusReason")),
    };

    /// <inheritdoc />
    public IReadOnlyCollection<string> Entities { get; } = [Customer, SalesOrder];

    /// <inheritdoc />
    public async Task<object?> GetRecordAsync(string entity, string key, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(key, out var id))
            return null;
        return entity == SalesOrder
            ? await erp.GetSalesOrderAsync(id, cancellationToken)
            : await erp.GetCustomerByCrmIdAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public AdapterMapping? GetMapping(string eventTypeId) => Mappings.GetValueOrDefault(eventTypeId);

    /// <inheritdoc />
    public async Task<AdapterHealth> GetHealthAsync(CancellationToken cancellationToken)
    {
        var probe = await modes.ProbeAsync(cancellationToken);
        if (!probe.Reachable)
            return new AdapterHealth(false, probe.Problem ?? "erp-api did not answer");
        return probe.ServiceMode
            ? new AdapterHealth(false, "ERP is in service mode: the adapter rejects every message until it ends")
            : new AdapterHealth(true, "erp-api answered and ERP is not in service mode");
    }

    private static AdapterMapping Mapping(params AdapterFieldMapping[] fields) => new() { Fields = fields, Settings = Settings };

    private static AdapterMapping OrderMapping(params AdapterFieldMapping[] fields) => new() { Fields = fields, Settings = OrderSettings };

    private static AdapterMapping ContactMapping() => Mapping(
        new AdapterFieldMapping(nameof(CrmContactCreated.ContactId), "ErpContact.Id"),
        new AdapterFieldMapping(nameof(CrmContactCreated.AccountId), "ErpContact.CustomerId", "ERP resolves the CRM account id to its customer's Id"),
        new AdapterFieldMapping(nameof(CrmContactCreated.FirstName), "ErpContact.FirstName"),
        new AdapterFieldMapping(nameof(CrmContactCreated.LastName), "ErpContact.LastName"),
        new AdapterFieldMapping(nameof(CrmContactCreated.Email), "ErpContact.Email"),
        new AdapterFieldMapping(nameof(CrmContactCreated.Phone), "ErpContact.Phone"));
}
