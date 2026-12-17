namespace CrmErpDemo.Contracts.Demo.Traffic;

/// <summary>
/// What one simulated user does. "Account" is the company record: a CRM account or an ERP customer.
/// </summary>
public enum TrafficActionKind
{
    /// <summary>Creates an account (CRM) or customer (ERP).</summary>
    AccountCreate,

    /// <summary>Edits an existing account or customer.</summary>
    AccountUpdate,

    /// <summary>Deletes an existing account or customer.</summary>
    AccountDelete,

    /// <summary>Creates a contact.</summary>
    ContactCreate,

    /// <summary>Edits an existing contact.</summary>
    ContactUpdate,

    /// <summary>Deletes an existing contact.</summary>
    ContactDelete,

    /// <summary>
    /// The user's part in the order process: a CRM user places a sales order, an ERP user
    /// receives goods for the item that is lowest, so the orders keep finding stock.
    /// </summary>
    OrderActivity,
}

/// <summary>Performs simulated user actions against one demo API.</summary>
public interface ITrafficActions
{
    /// <summary>Performs <paramref name="kind"/> and describes what it did, such as "Created account Acme GmbH".</summary>
    /// <exception cref="HttpRequestException">The API rejected the action.</exception>
    Task<string> RunAsync(TrafficActionKind kind, TrafficSettings settings, CancellationToken cancellationToken);
}

/// <summary>Which action a simulated user takes next.</summary>
public static class TrafficMix
{
    // Everyday use, as crm-web's browser simulator did: biased toward creates so the data stays
    // populated, deletes occasional. About one action in fifteen belongs to the order process;
    // each order is nine messages, so more would crowd out the entity sync.
    private static readonly (TrafficActionKind Kind, int Weight)[] Everyday =
    [
        (TrafficActionKind.AccountCreate, 25),
        (TrafficActionKind.AccountUpdate, 20),
        (TrafficActionKind.AccountDelete, 10),
        (TrafficActionKind.ContactCreate, 25),
        (TrafficActionKind.ContactUpdate, 15),
        (TrafficActionKind.ContactDelete, 5),
        (TrafficActionKind.OrderActivity, 7),
    ];

    // An import only creates records.
    private static readonly (TrafficActionKind Kind, int Weight)[] Import =
    [
        (TrafficActionKind.AccountCreate, 1),
        (TrafficActionKind.ContactCreate, 1),
    ];

    /// <summary>The action for a uniform random number <paramref name="random"/> in [0, 1).</summary>
    public static TrafficActionKind Pick(TrafficPattern pattern, double random)
    {
        var weights = pattern == TrafficPattern.BatchImport ? Import : Everyday;
        var remaining = random * weights.Sum(w => w.Weight);
        foreach (var (kind, weight) in weights)
        {
            if (remaining < weight) return kind;
            remaining -= weight;
        }

        return weights[^1].Kind;
    }
}
