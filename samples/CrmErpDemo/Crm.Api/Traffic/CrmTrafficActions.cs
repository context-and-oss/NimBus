using CrmErpDemo.Contracts.Demo.Traffic;

namespace Crm.Api.Traffic;

/// <summary>
/// A simulated CRM user: creates, edits and deletes accounts and contacts through crm-api's own
/// routes, so every action publishes its <c>CrmAccount*</c>/<c>CrmContact*</c> event exactly as
/// one made in crm-web does.
/// </summary>
public sealed class CrmTrafficActions(HttpClient http, LoopbackAddress loopback, IConfiguration configuration)
    : LoopbackTrafficActions(http, loopback, configuration)
{
    /// <summary>What a hurried user types for the United Kingdom. The ISO code is GB, so ERP rejects it.</summary>
    public const string SloppyCountry = "UK";

    /// <summary>The share of simulated accounts that get <see cref="SloppyCountry"/> while sloppy data entry is on.</summary>
    public const double SloppyShare = 0.2;

    private const string Accounts = "/api/accounts";
    private const string Contacts = "/api/contacts";

    /// <inheritdoc />
    protected override IReadOnlyList<string> Countries => DemoFakeData.CrmCountries;

    /// <inheritdoc />
    public override Task<string> RunAsync(TrafficActionKind kind, TrafficSettings settings, CancellationToken cancellationToken) => kind switch
    {
        TrafficActionKind.AccountCreate => CreateAccountAsync(settings, cancellationToken),
        TrafficActionKind.AccountUpdate => UpdateAccountAsync(settings, cancellationToken),
        TrafficActionKind.AccountDelete => DeleteAccountAsync(settings, cancellationToken),
        TrafficActionKind.ContactCreate => CreateContactAsync(cancellationToken),
        TrafficActionKind.ContactUpdate => UpdateContactAsync(cancellationToken),
        _ => DeleteContactAsync(cancellationToken),
    };

    private async Task<string> CreateAccountAsync(TrafficSettings settings, CancellationToken cancellationToken)
    {
        var account = await WriteAsync<AccountRow>(HttpMethod.Post, Accounts, Company(settings), cancellationToken).ConfigureAwait(false);
        return $"Created account {account.LegalName}";
    }

    private async Task<string> UpdateAccountAsync(TrafficSettings settings, CancellationToken cancellationToken)
    {
        if (Fake.PickOrDefault(await ListAsync<AccountRow>(Accounts, cancellationToken).ConfigureAwait(false)) is not { } target)
            return await CreateAccountAsync(settings, cancellationToken).ConfigureAwait(false);
        var account = await WriteAsync<AccountRow>(HttpMethod.Put, $"{Accounts}/{target.Id}", Company(settings), cancellationToken).ConfigureAwait(false);
        return $"Updated account {account.LegalName}";
    }

    private async Task<string> DeleteAccountAsync(TrafficSettings settings, CancellationToken cancellationToken)
    {
        if (Fake.PickOrDefault(await ListAsync<AccountRow>(Accounts, cancellationToken).ConfigureAwait(false)) is not { } target)
            return await CreateAccountAsync(settings, cancellationToken).ConfigureAwait(false);
        await WriteAsync<AccountRow>(HttpMethod.Delete, $"{Accounts}/{target.Id}", null, cancellationToken).ConfigureAwait(false);
        return $"Deleted account {target.LegalName}";
    }

    private async Task<string> CreateContactAsync(CancellationToken cancellationToken)
    {
        // About 70% of contacts belong to an existing account; the rest are unlinked.
        var accounts = await ListAsync<AccountRow>(Accounts, cancellationToken).ConfigureAwait(false);
        var account = Random.NextDouble() < 0.7 ? Fake.PickOrDefault(accounts) : null;
        var person = Fake.Person();
        var contact = await WriteAsync<ContactRow>(
            HttpMethod.Post,
            Contacts,
            new { person.FirstName, person.LastName, person.Email, person.Phone, AccountId = account?.Id },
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
            new { person.FirstName, person.LastName, person.Email, person.Phone, target.AccountId },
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

    // CRM saves and publishes the country as typed; with sloppy data entry about one in five
    // accounts gets "UK", which ERP is the system to reject.
    private object Company(TrafficSettings settings)
    {
        var company = Fake.Company();
        var country = settings.Sloppy && Random.NextDouble() < SloppyShare ? SloppyCountry : company.CountryCode;
        return new { company.LegalName, company.TaxId, CountryCode = country };
    }

    private sealed record AccountRow(Guid Id, string LegalName);

    private sealed record ContactRow(Guid Id, string FirstName, string LastName, Guid? AccountId);
}
