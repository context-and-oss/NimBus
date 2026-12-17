namespace OrderProcess.Workflow;

/// <summary>Where the order workflows are kept.</summary>
public interface IOrderWorkflowStore
{
    /// <summary>
    /// Runs <paramref name="work"/> as one transaction. A message published inside it is written
    /// to the outbox in that same transaction, so the new state and the messages it sends are
    /// committed together or not at all. Nothing is committed when <paramref name="work"/> throws.
    /// </summary>
    Task RunAsync(Func<IOrderWorkflowTransaction, Task> work, CancellationToken cancellationToken);
}

/// <summary>The store inside one transaction.</summary>
public interface IOrderWorkflowTransaction
{
    /// <summary>The workflow of an order, or null when none has started.</summary>
    Task<OrderWorkflow?> FindAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Whether the workflow has already handled the message with this id.</summary>
    Task<bool> HasProcessedAsync(Guid orderId, string messageId, CancellationToken cancellationToken);

    /// <summary>
    /// Saves the workflow and records <paramref name="processedMessageId"/> as handled.
    /// </summary>
    /// <exception cref="OrderWorkflowConflictException">
    /// Another writer changed the workflow since <see cref="FindAsync"/> read it.
    /// </exception>
    Task SaveAsync(OrderWorkflow workflow, string processedMessageId, DateTimeOffset processedAt, CancellationToken cancellationToken);
}

/// <summary>The workflow changed between reading and saving it. Nothing was saved.</summary>
public sealed class OrderWorkflowConflictException : Exception
{
    public OrderWorkflowConflictException()
    {
    }

    public OrderWorkflowConflictException(string message)
        : base(message)
    {
    }

    public OrderWorkflowConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
