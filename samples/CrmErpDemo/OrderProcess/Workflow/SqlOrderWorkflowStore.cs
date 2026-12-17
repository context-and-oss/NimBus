using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NimBus.Outbox.SqlServer;

namespace OrderProcess.Workflow;

/// <summary>
/// Keeps the workflows in SQL Server. One physical connection and transaction is shared by
/// Entity Framework and the NimBus outbox: registering the outbox alone would not do that, as
/// without an ambient transaction it commits each message on a connection of its own.
/// </summary>
public sealed class SqlOrderWorkflowStore(IDbContextFactory<OrderProcessDbContext> contexts) : IOrderWorkflowStore
{
    // SQL Server's "cannot insert duplicate key" errors: a second writer created the same row.
    private const int UniqueConstraintViolation = 2627;
    private const int DuplicateKeyRow = 2601;

    /// <inheritdoc />
    public async Task RunAsync(Func<IOrderWorkflowTransaction, Task> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var connection = (SqlConnection)db.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);

        // Disposed without a commit, the transaction rolls back: that is what happens when
        // work throws.
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await db.Database.UseTransactionAsync(transaction, cancellationToken);
        using (SqlServerOutboxAmbientTransaction.Begin(connection, transaction))
        {
            await work(new Transaction(db));
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private sealed class Transaction(OrderProcessDbContext db) : IOrderWorkflowTransaction
    {
        public Task<OrderWorkflow?> FindAsync(Guid orderId, CancellationToken cancellationToken) =>
            db.Workflows.FirstOrDefaultAsync(workflow => workflow.Id == orderId, cancellationToken);

        public Task<bool> HasProcessedAsync(Guid orderId, string messageId, CancellationToken cancellationToken) =>
            db.ProcessedMessages.AnyAsync(
                processed => processed.WorkflowId == orderId && processed.MessageId == messageId,
                cancellationToken);

        public async Task SaveAsync(OrderWorkflow workflow, string processedMessageId, DateTimeOffset processedAt, CancellationToken cancellationToken)
        {
            if (db.Entry(workflow).State == EntityState.Detached)
            {
                db.Workflows.Add(workflow);
            }

            db.ProcessedMessages.Add(new ProcessedMessage
            {
                WorkflowId = workflow.Id,
                MessageId = processedMessageId,
                ProcessedAt = processedAt,
            });

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException exception)
            {
                throw new OrderWorkflowConflictException($"Order workflow {workflow.Id:D} was changed by another writer.", exception);
            }
            catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: UniqueConstraintViolation or DuplicateKeyRow })
            {
                throw new OrderWorkflowConflictException($"Order workflow {workflow.Id:D} was written by another writer first.", exception);
            }
        }
    }
}
