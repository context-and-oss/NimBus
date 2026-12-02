namespace CrmErpDemo.Contracts.Demo.Traffic;

/// <summary>A generated company: what a simulated user types into the account or customer form.</summary>
public sealed record FakeCompany(string LegalName, string CountryCode, string TaxId);

/// <summary>A generated person: what a simulated user types into the contact form.</summary>
public sealed record FakePerson(string FirstName, string LastName, string Email, string Phone);

/// <summary>
/// The demo's small in-house faker, ported from the web apps' <c>fakeData.ts</c> so simulated
/// traffic produces the same kind of rows as the forms' "Fill with fake data" buttons.
/// </summary>
public sealed class DemoFakeData(Random random, IReadOnlyList<string> countries)
{
    /// <summary>
    /// The countries a regional hub claims (routing-keys showcase), so CRM accounts split between
    /// the Nordic and DACH hubs.
    /// </summary>
    public static readonly IReadOnlyList<string> CrmCountries = ["DE", "AT", "CH", "DK", "SE", "NO", "FI"];

    /// <summary>The countries erp-web's form offers.</summary>
    public static readonly IReadOnlyList<string> ErpCountries = ["DE", "DK", "SE", "NO", "FI", "GB", "FR", "NL", "ES", "IT", "US"];

    private static readonly string[] Companies =
    [
        "Contoso", "Acme", "Globex", "Initech", "Umbrella", "Soylent", "Stark Industries", "Wayne Enterprises",
        "Pied Piper", "Hooli", "Massive Dynamic", "Cyberdyne", "Tyrell", "Aperture", "Black Mesa",
    ];

    private static readonly string[] Suffixes = ["A/S", "GmbH", "Ltd", "Inc", "BV", "AB", "Oy", "SA", "NV"];

    private static readonly string[] FirstNames =
    [
        "Anna", "Bjarke", "Camilla", "David", "Elisabeth", "Frederik", "Gitte", "Henrik", "Ida", "Jens",
        "Karen", "Lars", "Mette", "Niels", "Ole", "Pia", "Rasmus", "Signe", "Thomas", "Ulla",
    ];

    private static readonly string[] LastNames =
    [
        "Hansen", "Nielsen", "Jensen", "Pedersen", "Andersen", "Sørensen", "Larsen", "Christensen",
        "Kristensen", "Olsen", "Rasmussen", "Madsen", "Thomsen", "Schmidt", "Mortensen",
    ];

    private static readonly string[] EmailDomains = ["example.com", "example.dk", "example.de", "example.io", "test.local"];

    private static readonly string[] PhonePrefixes = ["+45", "+49", "+46", "+47", "+44", "+33", "+1"];

    private const string SuffixAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    /// <summary>A company with a random legal name, one of the configured countries and a tax id.</summary>
    public FakeCompany Company() => new(
        $"{Pick(Companies)} {Pick(Suffixes)} {Chars(SuffixAlphabet, 3)}",
        Pick(countries),
        $"TAX-{Chars("0123456789", 7)}");

    /// <summary>A person with a matching email address and a phone number.</summary>
    public FakePerson Person()
    {
        var first = Pick(FirstNames);
        var last = Pick(LastNames);
        return new FakePerson(
            first,
            last,
            $"{first.ToLowerInvariant()}.{last.ToLowerInvariant()}@{Pick(EmailDomains)}",
            $"{Pick(PhonePrefixes)} {Chars("0123456789", 2)} {Chars("0123456789", 2)} {Chars("0123456789", 2)} {Chars("0123456789", 2)}");
    }

    /// <summary>A random element of <paramref name="items"/>, or the default when it is empty.</summary>
    public T? PickOrDefault<T>(IReadOnlyList<T> items) => items.Count == 0 ? default : items[random.Next(items.Count)];

    private T Pick<T>(IReadOnlyList<T> items) => items[random.Next(items.Count)];

    private string Chars(string alphabet, int length) =>
        string.Create(length, (alphabet, random), static (span, state) =>
        {
            for (var i = 0; i < span.Length; i++) span[i] = state.alphabet[state.random.Next(state.alphabet.Length)];
        });
}
