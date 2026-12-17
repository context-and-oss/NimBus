using CrmErpDemo.Contracts.Demo.Traffic;

namespace Erp.Api.Traffic;

/// <summary>
/// A simulated ERP user: creates, edits and deletes customers and contacts through erp-api's own
/// routes, so every action publishes its <c>ErpCustomer*</c>/<c>ErpContact*</c> event through the
/// outbox exactly as one made in erp-web does. It also receives goods, which publishes nothing
/// and keeps the simulated orders from running the stock out.
/// </summary>
public sealed class ErpTrafficActions(HttpClient http, LoopbackAddress loopback, IConfiguration configuration)
    : LoopbackTrafficActions(http, loopback, configuration)
{
    /// <summary>The units one simulated goods receipt adds.</summary>
    public const int RestockQuantity = 25;

    private const string Customers = "/api/customers";
    private const string Contacts = "/api/contacts";
    private const string Items = "/api/items";

    /// <inheritdoc />
    protected override IReadOnlyList<string> Countries => DemoFakeData.ErpCountries;

    /// <inheritdoc />
    public override Task<string> RunAsync(TrafficActionKind kind, TrafficSettings settings, CancellationToken cancellationToken) => kind switch
    {
        TrafficActionKind.AccountCreate => CreateCustomerAsync(cancellationToken),
        TrafficActionKind.AccountUpdate => UpdateCustomerAsync(cancellationToken),
        TrafficActionKind.AccountDelete => DeleteCustomerAsync(cancellationToken),
        TrafficActionKind.ContactCreate => CreateContactAsync(cancellationToken),
        TrafficActionKind.ContactUpdate => UpdateContactAsync(cancellationToken),
        TrafficActionKind.ContactDelete => DeleteContactAsync(cancellationToken),
        TrafficActionKind.OrderActivity => RestockAsync(cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "ERP has no simulated action of this kind."),
    };

    private async Task<string> CreateCustomerAsync(CancellationToken cancellationToken)
    {
        var customer = await WriteAsync<CustomerRow>(HttpMethod.Post, Customers, Fake.Company(), cancellationToken).ConfigureAwait(false);
        return $"Created customer {customer.LegalName}";
    }

    private async Task<string> UpdateCustomerAsync(CancellationToken cancellationToken)
    {
        if (Fake.PickOrDefault(await ListAsync<CustomerRow>(Customers, cancellationToken).ConfigureAwait(false)) is not { } target)
            return await CreateCustomerAsync(cancellationToken).ConfigureAwait(false);
        var customer = await WriteAsync<CustomerRow>(HttpMethod.Put, $"{Customers}/{target.Id}", Fake.Company(), cancellationToken).ConfigureAwait(false);
        return $"Updated customer {customer.LegalName}";
    }

    private async Task<string> DeleteCustomerAsync(CancellationToken cancellationToken)
    {
        if (Fake.PickOrDefault(await ListAsync<CustomerRow>(Customers, cancellationToken).ConfigureAwait(false)) is not { } target)
            return await CreateCustomerAsync(cancellationToken).ConfigureAwait(false);
        await WriteAsync<CustomerRow>(HttpMethod.Delete, $"{Customers}/{target.Id}", null, cancellationToken).ConfigureAwait(false);
        return $"Deleted customer {target.LegalName}";
    }

    private async Task<string> CreateContactAsync(CancellationToken cancellationToken)
    {
        // About 70% of contacts belong to an existing customer; the rest are unlinked.
        var customers = await ListAsync<CustomerRow>(Customers, cancellationToken).ConfigureAwait(false);
        var customer = Random.NextDouble() < 0.7 ? Fake.PickOrDefault(customers) : null;
        var person = Fake.Person();
        var contact = await WriteAsync<ContactRow>(
            HttpMethod.Post,
            Contacts,
            new { person.FirstName, person.LastName, person.Email, person.Phone, CustomerId = customer?.Id },
            cancellationToken).ConfigureAwait(false);
        return $"Created contact {contact.FirstName} {contact.LastName}";
    }

    private async Task<string> UpdateContactAsync(CancellationToken cancellationToken)
    {
        if (Fake.PickOrDefault(await ListAsync<ContactRow>(Contacts, cancellationToken).ConfigureAwait(false)) is not { } target)
            return await CreateContactAsync(cancellationToken).ConfigureAwait(false);
        var person = Fake.Person();
        var contact = await WriteAsync<ContactRow>(
            HttpMethod.Put,
            $"{Contacts}/{target.Id}",
            new { person.FirstName, person.LastName, person.Email, person.Phone, target.CustomerId },
            cancellationToken).ConfigureAwait(false);
        return $"Updated contact {contact.FirstName} {contact.LastName}";
    }

    private async Task<string> DeleteContactAsync(CancellationToken cancellationToken)
    {
        if (Fake.PickOrDefault(await ListAsync<ContactRow>(Contacts, cancellationToken).ConfigureAwait(false)) is not { } target)
            return await CreateContactAsync(cancellationToken).ConfigureAwait(false);
        await WriteAsync<ContactRow>(HttpMethod.Delete, $"{Contacts}/{target.Id}", null, cancellationToken).ConfigureAwait(false);
        return $"Deleted contact {target.FirstName} {target.LastName}";
    }

    // A goods receipt for the item that is lowest, as a purchaser watching the stock would.
    private async Task<string> RestockAsync(CancellationToken cancellationToken)
    {
        var items = await ListAsync<ItemRow>(Items, cancellationToken).ConfigureAwait(false);
        if (items.MinBy(item => item.OnHand) is not { } lowest)
            return "No items to restock";

        await WriteAsync<ItemRow>(HttpMethod.Post, $"{Items}/{lowest.Sku}/restock", new { Quantity = RestockQuantity }, cancellationToken).ConfigureAwait(false);
        return $"Received {RestockQuantity} x {lowest.Name}";
    }

    private sealed record CustomerRow(Guid Id, string LegalName);

    private sealed record ItemRow(string Sku, string Name, int OnHand);

    private sealed record ContactRow(Guid Id, string FirstName, string LastName, Guid? CustomerId);
}
