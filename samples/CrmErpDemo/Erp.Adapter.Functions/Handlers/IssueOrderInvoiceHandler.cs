using CrmErpDemo.Contracts.Commands;
using Erp.Adapter.Functions.Clients;
using Microsoft.Extensions.Logging;
using NimBus.SDK.EventHandlers;

namespace Erp.Adapter.Functions.Handlers;

/// <summary>
/// Executes the second step of the order process: asks ERP to invoice the order. ERP answers
/// with ErpInvoiceIssued, or with ErpInvoiceRefused when it has no customer for the account or
/// the customer is on credit hold. A refusal is an answer, not a failure.
/// </summary>
public sealed class IssueOrderInvoiceHandler(
    IErpApiClient erp,
    IServiceModeClient modeClient,
    ILogger<IssueOrderInvoiceHandler> logger)
    : IEventHandler<IssueOrderInvoice>
{
    public async Task Handle(IssueOrderInvoice message, IEventHandlerContext context, CancellationToken cancellationToken = default)
    {
        await ErrorModeGuard.ThrowIfEnabledAsync(modeClient, context, logger, cancellationToken);

        logger.LogInformation("Invoicing order {OrderId} to CRM account {AccountId}", message.OrderId, message.AccountId);
        await erp.IssueOrderInvoiceAsync(
            message.OrderId,
            new IssueInvoicePayload(message.AccountId, message.ErpCustomerId, message.UnitPrice, context.CorrelationId),
            cancellationToken);
    }
}
