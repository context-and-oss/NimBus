using Microsoft.EntityFrameworkCore;
using OrderProcess.Workflow;

namespace OrderProcess;

/// <summary>
/// The process manager's own database: one row per order workflow, and the ids of the messages
/// each workflow has handled. The NimBus outbox table lives in the same database, which is what
/// lets a state change and the messages it sends commit as one transaction.
/// </summary>
public class OrderProcessDbContext(DbContextOptions<OrderProcessDbContext> options) : DbContext(options)
{
    public DbSet<OrderWorkflow> Workflows => Set<OrderWorkflow>();
    public DbSet<ProcessedMessage> ProcessedMessages => Set<ProcessedMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OrderWorkflow>(e =>
        {
            e.ToTable("OrderWorkflows");
            e.HasKey(x => x.Id);
            // The status is stored by name, so the table reads without the enum at hand.
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            // The optimistic version check: an UPDATE that finds another Version changes no row,
            // and EF reports that as a concurrency failure.
            e.Property(x => x.Version).IsRowVersion();
            e.Property(x => x.CorrelationId).IsRequired().HasMaxLength(200);
            e.Property(x => x.OriginatingMessageId).IsRequired().HasMaxLength(200);
            e.Property(x => x.Sku).IsRequired().HasMaxLength(40);
            e.Property(x => x.UnitPrice).HasPrecision(18, 2);
            e.Property(x => x.InvoiceNumber).HasMaxLength(40);
            e.Property(x => x.Reason).HasMaxLength(400);
        });

        modelBuilder.Entity<ProcessedMessage>(e =>
        {
            e.ToTable("ProcessedMessages");
            e.HasKey(x => new { x.WorkflowId, x.MessageId });
            e.Property(x => x.MessageId).HasMaxLength(200);
        });
    }
}

/// <summary>A message an order workflow has handled. A redelivery of it changes nothing.</summary>
public class ProcessedMessage
{
    public Guid WorkflowId { get; set; }
    public string MessageId { get; set; } = string.Empty;
    public DateTimeOffset ProcessedAt { get; set; }
}
