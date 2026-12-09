namespace NimBus.AspireHosting;

/// <summary>What an endpoint gets from <c>WithReference(nimbus, o => …)</c> beyond the Service Bus.</summary>
public sealed class NimBusReferenceOptions
{
    internal bool IncludesDatabase { get; private set; }

    /// <summary>
    /// Also passes the NimBus SQL Server database as the <c>nimbus</c> connection string
    /// (<c>ConnectionStrings__nimbus</c>), for an inbox or outbox kept there, and waits for it.
    /// Not available when the stack's store is Cosmos DB.
    /// </summary>
    /// <returns>These options, for chaining.</returns>
    public NimBusReferenceOptions Database()
    {
        IncludesDatabase = true;
        return this;
    }
}
