using NimBus.Core.Messages.PII;

namespace Crm.Adapter.Clients;

/// <summary>
/// A CRM contact as crm-api returns it, read for the adapter MCP server's <c>contact</c> record.
/// </summary>
public sealed class CrmContactRecord
{
    public Guid Id { get; set; }

    public Guid? AccountId { get; set; }

    public string FirstName { get; set; } = string.Empty;

    public string LastName { get; set; } = string.Empty;

    // Masked as on the ERP contact events that fill it.
    [Sensitive(Mode = MaskMode.Hash)]
    public string? Email { get; set; }

    [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 3)]
    public string? Phone { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public string Origin { get; set; } = string.Empty;

    public bool IsDeleted { get; set; }
}
