using CrmErpDemo.Contracts.Events;
using Microsoft.Extensions.Logging;
using NimBus.SDK;
using NimBus.SDK.EventHandlers;

namespace OrderProcess.Workflow;

/// <summary>
/// Applies one inbound message to an order's workflow. The rules of the order are in
/// <see cref="OrderWorkflow"/>; this is the part every transition shares, and the part that
/// makes a transition safe to repeat:
/// <list type="number">
/// <item>A message the workflow has already handled changes nothing and sends nothing.</item>
/// <item>The new state, the record of the handled message and the outgoing messages are
/// committed in one transaction (the outgoing messages go to the outbox).</item>
/// <item>A save that finds the workflow changed by another writer is thrown away, and the
/// transition starts over from what is stored now.</item>
/// </list>
/// </summary>
public sealed class OrderProcessManager(
    IOrderWorkflowStore store,
    IPublisherClient publisher,
    TimeProvider time,
    ILogger<OrderProcessManager> logger)
{
    // Messages of one order arrive on one session, one at a time, so a conflict takes a second
    // instance or an operator's resubmit racing a redelivery. Three tries is plenty; a message
    // that still conflicts fails and is retried by redelivery.
    private const int MaxAttempts = 3;

    /// <summary>Starts the workflow of a placed order.</summary>
    public Task StartAsync(CrmOrderPlaced placed, IEventHandlerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(placed);
        ArgumentNullException.ThrowIfNull(context);

        return ExecuteAsync(
            placed.OrderId,
            context,
            (workflow, now) => workflow is null
                ? OrderWorkflow.Start(placed, context.MessageId, context.CorrelationId ?? string.Empty, now)
                : throw new InvalidOperationException(
                    $"Order {placed.OrderId:D} already has a workflow ({workflow.Status}); a second {nameof(CrmOrderPlaced)} cannot start it again."),
            cancellationToken);
    }

    /// <summary>Applies <paramref name="transition"/> to the workflow of an order that has started.</summary>
    public Task AdvanceAsync(
        Guid orderId,
        IEventHandlerContext context,
        Func<OrderWorkflow, DateTimeOffset, IReadOnlyList<OutgoingMessage>> transition,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(transition);

        return ExecuteAsync(
            orderId,
            context,
            (workflow, now) => workflow is null
                ? throw new InvalidOperationException(
                    $"Order {orderId:D} has no workflow; {context.EventType} arrived for an order this process manager never saw placed.")
                : (workflow, transition(workflow, now)),
            cancellationToken);
    }

    // What the outgoing messages inherit. The parent and the session are the inbound message's.
    // The conversation and the origin are the workflow's own, stored when the order started:
    // an answer to a command an operator resubmitted arrives with the resubmission's
    // correlation id, and ERP's answers name no origin, so copying either from the inbound
    // message would split one order into several conversations.
    private static EventHandlerContext LineageOf(OrderWorkflow workflow, IEventHandlerContext inbound) => new()
    {
        MessageId = inbound.MessageId,
        EventId = inbound.EventId,
        EventType = inbound.EventType,
        SessionId = inbound.SessionId,
        ParentMessageId = inbound.ParentMessageId,
        CorrelationId = string.IsNullOrWhiteSpace(workflow.CorrelationId) ? inbound.CorrelationId : workflow.CorrelationId,
        OriginatingMessageId = string.IsNullOrWhiteSpace(workflow.OriginatingMessageId) ? inbound.OriginatingMessageId : workflow.OriginatingMessageId,
    };

    private async Task ExecuteAsync(
        Guid orderId,
        IEventHandlerContext context,
        Func<OrderWorkflow?, DateTimeOffset, (OrderWorkflow Workflow, IReadOnlyList<OutgoingMessage> Outgoing)> apply,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await store.RunAsync(
                    async transaction =>
                    {
                        if (await transaction.HasProcessedAsync(orderId, context.MessageId, cancellationToken))
                        {
                            logger.LogInformation(
                                "Order {OrderId}: message {MessageId} ({EventType}) was already handled; nothing to do",
                                orderId, context.MessageId, context.EventType);
                            return;
                        }

                        var now = time.GetUtcNow();
                        var (workflow, outgoing) = apply(await transaction.FindAsync(orderId, cancellationToken), now);

                        // Save first: the version check runs here, so an attempt that lost to
                        // another writer has published nothing by the time it finds out.
                        await transaction.SaveAsync(workflow, context.MessageId, now, cancellationToken);

                        var lineage = LineageOf(workflow, context);
                        foreach (var message in outgoing)
                        {
                            await publisher.PublishFromContext(message.Message, lineage, message.MessageId, cancellationToken);
                        }

                        logger.LogInformation(
                            "Order {OrderId}: {EventType} moved the workflow to {Status}, sending {Outgoing}",
                            orderId, context.EventType, workflow.Status, string.Join(", ", outgoing.Select(message => message.MessageId)));
                    },
                    cancellationToken);
                return;
            }
            catch (OrderWorkflowConflictException) when (attempt < MaxAttempts)
            {
                logger.LogInformation(
                    "Order {OrderId}: the workflow changed while handling {MessageId}; starting over (attempt {Attempt})",
                    orderId, context.MessageId, attempt + 1);
            }
        }
    }
}
