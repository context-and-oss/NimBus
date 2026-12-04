using NimBus.Core.Endpoints;

namespace CrmErpDemo.Contracts.LoadTest;

/// <summary>
/// The demo catalog plus the two endpoints of the load test's pipeline path. The provisioner and
/// nimbus-ops use it only under the load-test switch (<c>NIMBUS_LOADTEST=true</c>), so a normal demo
/// run has no load-test topics and shows no load-test endpoints.
/// </summary>
public class CrmErpLoadTestPlatformConfiguration : CrmErpPlatformConfiguration
{
    /// <summary>Creates the demo catalog and adds the load-test endpoints to it.</summary>
    public CrmErpLoadTestPlatformConfiguration()
    {
        AddEndpoint(new LoadSourceEndpoint());
        AddEndpoint(new LoadSinkEndpoint());
    }
}

/// <summary>The endpoint the load-test tool publishes <see cref="LoadTestMessage"/> on.</summary>
public class LoadSourceEndpoint : Endpoint
{
    /// <summary>The endpoint's id, which is also its topic.</summary>
    public const string EndpointId = nameof(LoadSourceEndpoint);

    /// <summary>Declares what the endpoint produces.</summary>
    public LoadSourceEndpoint()
    {
        Produces<LoadTestMessage>();
    }

    /// <inheritdoc />
    public override ISystem System => new LoadTestSystem();

    /// <inheritdoc />
    public override string Description =>
        "Load-test source. The load-test tool publishes LoadTestMessage here on the pipeline path; it consumes nothing.";
}

/// <summary>The endpoint the load-test tool handles <see cref="LoadTestMessage"/> on.</summary>
public class LoadSinkEndpoint : Endpoint
{
    /// <summary>The endpoint's id, which is also its topic and its subscription.</summary>
    public const string EndpointId = nameof(LoadSinkEndpoint);

    /// <summary>Declares what the endpoint consumes.</summary>
    public LoadSinkEndpoint()
    {
        Consumes<LoadTestMessage>();
    }

    /// <inheritdoc />
    public override ISystem System => new LoadTestSystem();

    /// <inheritdoc />
    public override string Description =>
        "Load-test sink. The load-test tool hosts its subscriber and handles LoadTestMessage; it publishes nothing.";
}

internal sealed class LoadTestSystem : ISystem
{
    public string SystemId => "LoadTest";
}
