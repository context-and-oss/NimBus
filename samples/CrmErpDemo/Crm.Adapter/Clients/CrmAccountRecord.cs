using NimBus.Core.Messages.PII;

namespace Crm.Adapter.Clients;

/// <summary>
/// A CRM account as crm-api returns it, read for the adapter MCP server's <c>account</c> record.
/// </summary>
public sealed class CrmAccountRecord
{
    public Guid Id { get; set; }

    public string LegalName { get; set; } = string.Empty;

    // Masked as on the ERP customer events that fill it: the last four characters stay visible.
    [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)]
    public string? TaxId { get; set; }

    public string CountryCode { get; set; } = string.Empty;

    public Guid? ErpCustomerId { get; set; }

    public string? ErpCustomerNumber { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public string Origin { get; set; } = string.Empty;

    public bool IsDeleted { get; set; }
}
