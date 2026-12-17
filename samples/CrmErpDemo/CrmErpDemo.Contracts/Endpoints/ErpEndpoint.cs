using CrmErpDemo.Contracts.Commands;
using CrmErpDemo.Contracts.Events;
using NimBus.Core.Endpoints;

namespace CrmErpDemo.Contracts.Endpoints;

public class ErpEndpoint : Endpoint, ICloudEventsAware
{
    public ErpEndpoint()
    {
        Produces<ErpCustomerCreated>();
        Produces<ErpCustomerUpdated>();
        Produces<ErpCustomerDeleted>();
        Produces<ErpContactCreated>();
        Produces<ErpContactUpdated>();
        Produces<ErpContactDeleted>();

        Consumes<CrmAccountCreated>();
        Consumes<CrmAccountUpdated>();
        Consumes<CrmAccountDeleted>();
        Consumes<CrmContactCreated>();
        Consumes<CrmContactUpdated>();
        Consumes<CrmContactDeleted>();

        // Credit-check request (answered over the reply subscription) and the
        // credit-hold command — ErpEndpoint must stay this command's ONLY
        // consumer, or platform validation fails provisioning.
        Consumes<ErpCreditCheckRequested>();
        Consumes<PlaceCustomerOnCreditHold>();

        // Order process: the process manager sends one command per step, and each is
        // answered with an outcome event. As above, ErpEndpoint is each command's only consumer.
        Consumes<ReserveOrderStock>();
        Consumes<IssueOrderInvoice>();
        Consumes<ReleaseOrderStock>();
        Produces<ErpStockReserved>();
        Produces<ErpStockRejected>();
        Produces<ErpInvoiceIssued>();
        Produces<ErpInvoiceRefused>();
        Produces<ErpStockReleased>();
    }

    public override ISystem System => new ErpSystem();

    public override string Description =>
        "ERP adapter endpoint. Consumes Crm-prefixed Account/Contact events and acknowledges with ErpCustomerCreated. Publishes its events as CloudEvents 1.0 (binary mode) so external consumers such as the PartnerPortal can read them without NimBus.";

    public string CloudEventsContentMode => "binary";

    public string CloudEventsSource => "urn:crmerpdemo:erp";
}

internal sealed class ErpSystem : ISystem
{
    public string SystemId => "Erp";
}
