using Crm.Adapter.Clients;
using CrmErpDemo.Contracts.Events;
using NimBus.Adapter.Mcp;

namespace Crm.Adapter.AdapterMcp;

/// <summary>
/// What the CRM adapter's MCP server shows of CRM: an account by the ERP customer it
/// is linked to, a contact and an order by their ids, how each event the adapter handles maps to CRM's fields, and
/// whether CRM is reachable. Everything is read through the adapter's own crm-api clients.
/// </summary>
public sealed class CrmAdapterSystem(ICrmApiClient crm, IErrorModeClient modes) : IAdapterSystem
{
    /// <summary>A CRM account, keyed by the ERP customer id it is linked to.</summary>
    public const string Account = "account";

    /// <summary>A CRM contact, keyed by its id, which CRM and ERP share.</summary>
    public const string Contact = "contact";

    /// <summary>A CRM order, keyed by its id, which CRM, the order process manager and ERP share.</summary>
    public const string Order = "order";

    private static readonly Dictionary<string, string> Common = new()
    {
        ["inbox"] = "a redelivery of the same Service Bus message is skipped as DuplicateDetected; a resubmit has a new message id and runs the handler again, so every write is an idempotent upsert",
        ["circuitBreaker"] = "opens when half of at least 5 messages in 60 s fail, stays open 20 s, then lets 2 probes through",
        ["outage"] = "while the CRM outage simulation is on every crm-api call answers 503 before it leaves the adapter",
    };

    private static readonly Dictionary<string, string> AccountSettings = new(Common)
    {
        ["entity"] = Account,
        ["key"] = "the ERP customer id (a guid); CRM stores it on the account as ErpCustomerId",
        ["accountUpsert"] = "PUT /api/accounts/external/{erpCustomerId}: finds the account by ErpCustomerId, else by the CrmAccountId sent, else creates one with Origin Erp",
        ["linkErp"] = "POST /api/accounts/{crmAccountId}/link-erp, for a customer CRM created: 404 when CRM has no such account",
    };

    private static readonly Dictionary<string, string> ContactSettings = new(Common)
    {
        ["entity"] = Contact,
        ["key"] = "the contact id (a guid), shared by CRM and ERP; a partner lead's LeadId becomes its contact's id",
        ["contactUpsert"] = "PUT /api/contacts/upsert/{contactId}: creates the contact once, then updates it",
        ["accountLink"] = "CRM resolves the ERP customer id to the account carrying it as ErpCustomerId; with none the contact is stored without an account",
    };

    private static readonly Dictionary<string, string> OrderSettings = new(Common)
    {
        ["entity"] = Order,
        ["key"] = "the order id (a guid), the same in CRM, the order process manager and ERP",
        ["orderStatus"] = "PUT /api/orders/{orderId}/status: stores the status as reported; 404 when CRM has no such order",
        ["ordering"] = "the statuses of one order arrive on one session, in the order the process manager published them, so the last one stored is the current one",
    };

    private static readonly Dictionary<string, AdapterMapping> Mappings = new(StringComparer.Ordinal)
    {
        [nameof(OrderStatusChanged)] = new()
        {
            Fields =
            [
                new(nameof(OrderStatusChanged.OrderId), "Id", "The order's key"),
                new(nameof(OrderStatusChanged.Status), "Status", "Stored by name: Reserved, Rejected, Invoiced, Cancelling or Cancelled"),
                new(nameof(OrderStatusChanged.InvoiceNumber), "InvoiceNumber", "Kept when the event carries none"),
                new(nameof(OrderStatusChanged.Reason), "StatusReason", "Kept when the event carries none"),
                new(nameof(OrderStatusChanged.ChangedAt), "UpdatedAt"),
            ],
            Settings = OrderSettings,
        },
        [nameof(ErpCustomerCreated)] = new()
        {
            Fields =
            [
                new(nameof(ErpCustomerCreated.Origin), "(routing)", "Crm: links the CRM account named by AccountId; Erp: upserts an account by ErpCustomerId"),
                new(nameof(ErpCustomerCreated.AccountId), "Id", "Origin Crm only: the CRM account to link"),
                new(nameof(ErpCustomerCreated.ErpCustomerId), "ErpCustomerId", "The account's key"),
                new(nameof(ErpCustomerCreated.CustomerNumber), "ErpCustomerNumber"),
                new(nameof(ErpCustomerCreated.LegalName), "LegalName", "Origin Erp only"),
                new(nameof(ErpCustomerCreated.TaxId), "TaxId", "Origin Erp only"),
                new(nameof(ErpCustomerCreated.CountryCode), "CountryCode", "Origin Erp only"),
            ],
            Settings = AccountSettings,
        },
        [nameof(ErpCustomerUpdated)] = new()
        {
            Fields =
            [
                new(nameof(ErpCustomerUpdated.ErpCustomerId), "ErpCustomerId", "The account's key"),
                new(nameof(ErpCustomerUpdated.CrmAccountId), "Id", "Finds the account when none carries the ERP customer id yet; AccountId when null"),
                new(nameof(ErpCustomerUpdated.CustomerNumber), "ErpCustomerNumber"),
                new(nameof(ErpCustomerUpdated.LegalName), "LegalName"),
                new(nameof(ErpCustomerUpdated.TaxId), "TaxId"),
                new(nameof(ErpCustomerUpdated.CountryCode), "CountryCode"),
            ],
            Settings = AccountSettings,
        },
        [nameof(ErpCustomerDeleted)] = new()
        {
            Fields = [new(nameof(ErpCustomerDeleted.ErpCustomerId), "ErpCustomerId", "The account is kept and marked IsDeleted; none found is not an error")],
            Settings = AccountSettings,
        },
        [nameof(ErpContactCreated)] = ContactMapping(),
        [nameof(ErpContactUpdated)] = ContactMapping(),
        [nameof(ErpContactDeleted)] = new()
        {
            Fields = [new(nameof(ErpContactDeleted.ContactId), "Id", "The contact is kept and marked IsDeleted; none found is not an error")],
            Settings = ContactSettings,
        },
        [nameof(PartnerLeadSubmitted)] = new()
        {
            Fields =
            [
                new(nameof(PartnerLeadSubmitted.LeadId), "Id", "The new contact's id; Origin Partner, no account"),
                new(nameof(PartnerLeadSubmitted.FirstName), "FirstName"),
                new(nameof(PartnerLeadSubmitted.LastName), "LastName"),
                new(nameof(PartnerLeadSubmitted.Email), "Email"),
                new(nameof(PartnerLeadSubmitted.Phone), "Phone"),
                new(nameof(PartnerLeadSubmitted.CompanyName), "(not stored)"),
            ],
            Settings = ContactSettings,
        },
    };

    /// <inheritdoc />
    public IReadOnlyCollection<string> Entities { get; } = [Account, Contact, Order];

    /// <inheritdoc />
    public async Task<object?> GetRecordAsync(string entity, string key, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(key, out var id))
            return null;

        if (string.Equals(entity, Order, StringComparison.OrdinalIgnoreCase))
            return await crm.GetOrderAsync(id, cancellationToken);

        return string.Equals(entity, Contact, StringComparison.OrdinalIgnoreCase)
            ? await crm.GetContactAsync(id, cancellationToken)
            : await crm.GetAccountByErpCustomerIdAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public AdapterMapping? GetMapping(string eventTypeId) => Mappings.GetValueOrDefault(eventTypeId);

    /// <inheritdoc />
    public async Task<AdapterHealth> GetHealthAsync(CancellationToken cancellationToken)
    {
        var probe = await modes.ProbeAsync(cancellationToken);
        if (!probe.Reachable)
            return new AdapterHealth(false, probe.Problem ?? "crm-api did not answer");
        return probe.Outage
            ? new AdapterHealth(false, "The CRM outage simulation is on: every crm-api call answers 503 until it is turned off")
            : new AdapterHealth(true, "crm-api answered and the CRM outage simulation is off");
    }

    private static AdapterMapping ContactMapping() => new()
    {
        Fields =
        [
            new(nameof(ErpContactCreated.ContactId), "Id", "The contact's key"),
            new(nameof(ErpContactCreated.CustomerId), "AccountId", "CRM resolves the ERP customer id to its account's Id"),
            new(nameof(ErpContactCreated.FirstName), "FirstName"),
            new(nameof(ErpContactCreated.LastName), "LastName"),
            new(nameof(ErpContactCreated.Email), "Email"),
            new(nameof(ErpContactCreated.Phone), "Phone"),
        ],
        Settings = ContactSettings,
    };
}
