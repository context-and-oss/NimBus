using CrmErpDemo.Contracts.Events;
using NimBus.Core.Endpoints;

namespace CrmErpDemo.Contracts.Endpoints;

/// <summary>Agent Zone: pre-provisioned endpoint carrying dynamically-typed agent events.</summary>
public sealed class AgentZoneEndpoint : Endpoint
{
    public AgentZoneEndpoint()
    {
        Consumes<CrmContactCreated>();
    }

    public override string Description =>
        "Agent Zone endpoint. Consumes CrmContactCreated and parks agent-targeted events as Pending+Handoff for external agents to pull and settle via REST.";
}
