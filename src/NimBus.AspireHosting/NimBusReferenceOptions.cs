namespace NimBus.AspireHosting;

/// <summary>What an endpoint gets from <c>WithReference(nimbus, o => …)</c> beyond the Service Bus.</summary>
public sealed class NimBusReferenceOptions
{
    private readonly List<string> _endpointIds = [];

    internal bool IncludesDatabase { get; private set; }

    internal IReadOnlyList<string> EndpointIds => _endpointIds;

    /// <summary>
    /// Names the NimBus endpoint this app hosts, by its id in the platform catalog (the endpoint's
    /// class name, such as <c>nameof(BillingEndpoint)</c>). Call it once per endpoint the app hosts.
    /// </summary>
    /// <remarks>
    /// Required in publish/deploy mode when the stack uses Azure Service Bus: the app's managed
    /// identity gets Data Sender on that endpoint's own topic and Data Receiver on its subscriptions,
    /// and no other Service Bus access. Name only endpoints the app hosts, because the roles are full
    /// authority over the endpoint. Optional in run mode, where it assigns nothing.
    /// </remarks>
    /// <param name="endpointId">The endpoint's id, which is also its topic's name.</param>
    /// <returns>These options, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="endpointId"/> cannot be an endpoint's id.</exception>
    public NimBusReferenceOptions Endpoint(string endpointId)
    {
        NimBusEndpointRoles.ValidateEndpointId(endpointId);
        if (!_endpointIds.Contains(endpointId, StringComparer.OrdinalIgnoreCase))
            _endpointIds.Add(endpointId);
        return this;
    }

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
