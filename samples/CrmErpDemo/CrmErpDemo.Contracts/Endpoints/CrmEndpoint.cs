using CrmErpDemo.Contracts.Commands;
using CrmErpDemo.Contracts.Events;
using NimBus.Core.Endpoints;

namespace CrmErpDemo.Contracts.Endpoints;

public class CrmEndpoint : Endpoint
{
    public CrmEndpoint()
    {
        Produces<CrmAccountCreated>();
        Produces<CrmAccountUpdated>();
        Produces<CrmAccountDeleted>();
        Produces<CrmContactCreated>();
        Produces<CrmContactUpdated>();
        Produces<CrmContactDeleted>();

        // Request/reply request (answered on CrmEndpoint-reply) and the
        // credit-hold command (single consumer: ErpEndpoint).
        Produces<ErpCreditCheckRequested>();
        Produces<PlaceCustomerOnCreditHold>();

        // Order process: a placed order starts it, and the process manager reports back.
        Produces<CrmOrderPlaced>();
        Consumes<OrderStatusChanged>();

        Consumes<ErpCustomerCreated>();
        Consumes<ErpCustomerUpdated>();
        Consumes<ErpCustomerDeleted>();
        Consumes<ErpContactCreated>();
        Consumes<ErpContactUpdated>();
        Consumes<ErpContactDeleted>();

        // Submitted by the external PartnerPortal as a raw CloudEvents message on the
        // PartnerInbound topic; there is no NimBus producer endpoint for it.
        Consumes<PartnerLeadSubmitted>();
    }

    public override ISystem System => new CrmSystem();

    public override string Description =>
        "CRM adapter endpoint. Publishes Crm-prefixed Account/Contact events; consumes Erp-prefixed acknowledgments and counter-updates.";
}

internal sealed class CrmSystem : ISystem
{
    public string SystemId => "Crm";
}
