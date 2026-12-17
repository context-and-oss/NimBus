using Crm.Api.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Newtonsoft.Json;

namespace Crm.Api;

public class CrmDbContext(DbContextOptions<CrmDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<Audit> Audits => Set<Audit>();
    public DbSet<Order> Orders => Set<Order>();

    /// <summary>
    /// Creates the list indexes on a database that already exists. The model below declares
    /// the same indexes, but it only reaches a database that is created from it, and start-up
    /// creates the tables once and upgrades them with SQL after that. Safe to run every start.
    /// Keep each INCLUDE list equal to the entity's other columns: ListSortIndexTests checks it.
    /// </summary>
    public const string ListIndexUpgradeSql = @"
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Accounts_CreatedAt_Id' AND object_id = OBJECT_ID('dbo.Accounts'))
            CREATE INDEX IX_Accounts_CreatedAt_Id ON dbo.Accounts (CreatedAt DESC, Id) INCLUDE (LegalName, TaxId, CountryCode, ErpCustomerId, ErpCustomerNumber, UpdatedAt, Origin, IsDeleted);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Contacts_CreatedAt_Id' AND object_id = OBJECT_ID('dbo.Contacts'))
            CREATE INDEX IX_Contacts_CreatedAt_Id ON dbo.Contacts (CreatedAt DESC, Id) INCLUDE (AccountId, FirstName, LastName, Email, Phone, UpdatedAt, Origin, IsDeleted);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Orders_CreatedAt_Id' AND object_id = OBJECT_ID('dbo.Orders'))
            CREATE INDEX IX_Orders_CreatedAt_Id ON dbo.Orders (CreatedAt DESC, Id) INCLUDE (AccountId, Sku, Quantity, UnitPrice, Status, StatusReason, InvoiceNumber, UpdatedAt);";

    /// <summary>
    /// Creates the Orders table on a database from before the order process; the model declares
    /// it for a new one. Safe to run every start, and it has to run before
    /// <see cref="ListIndexUpgradeSql"/>, which indexes the table.
    /// </summary>
    public const string OrderTableUpgradeSql = @"
        IF OBJECT_ID(N'dbo.Orders', N'U') IS NULL
            CREATE TABLE dbo.Orders (
                Id UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_Orders PRIMARY KEY,
                AccountId UNIQUEIDENTIFIER NOT NULL,
                Sku NVARCHAR(40) NOT NULL,
                Quantity INT NOT NULL,
                UnitPrice DECIMAL(18,2) NOT NULL,
                Status NVARCHAR(20) NOT NULL,
                StatusReason NVARCHAR(400) NULL,
                InvoiceNumber NVARCHAR(40) NULL,
                CreatedAt DATETIMEOFFSET NOT NULL,
                UpdatedAt DATETIMEOFFSET NULL
            );";

    // Properties that are bookkeeping rather than user-visible state — never
    // emit a field-diff audit row for these. IsDeleted flips become a single
    // Deleted summary row instead (see ProjectAuditEntries).
    private static readonly HashSet<string> IgnoredProperties =
        new(StringComparer.Ordinal) { "Id", "CreatedAt", "UpdatedAt", "IsDeleted" };

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Account>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.LegalName).IsRequired().HasMaxLength(200);
            e.Property(x => x.CountryCode).IsRequired().HasMaxLength(2);
            e.Property(x => x.TaxId).HasMaxLength(40);
            e.Property(x => x.ErpCustomerNumber).HasMaxLength(40);
            // The list is paged newest first, then by Id. Without an index on that order every
            // page sorts the whole table, which took over a second for 21,000 contacts. The
            // index carries the other columns too: with the key alone, SQL Server looks up
            // every row a deep page skips, which costs more than the sort it replaces.
            e.HasIndex(x => new { x.CreatedAt, x.Id }).IsDescending(true, false)
                .IncludeProperties(x => new { x.LegalName, x.TaxId, x.CountryCode, x.ErpCustomerId, x.ErpCustomerNumber, x.UpdatedAt, x.Origin, x.IsDeleted });
        });

        modelBuilder.Entity<Contact>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.FirstName).IsRequired().HasMaxLength(100);
            e.Property(x => x.LastName).IsRequired().HasMaxLength(100);
            e.Property(x => x.Email).HasMaxLength(200);
            e.Property(x => x.Phone).HasMaxLength(40);
            e.HasIndex(x => x.AccountId);
            e.HasIndex(x => new { x.CreatedAt, x.Id }).IsDescending(true, false)
                .IncludeProperties(x => new { x.AccountId, x.FirstName, x.LastName, x.Email, x.Phone, x.UpdatedAt, x.Origin, x.IsDeleted });
        });

        modelBuilder.Entity<Order>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Sku).IsRequired().HasMaxLength(40);
            e.Property(x => x.UnitPrice).HasPrecision(18, 2);
            e.Property(x => x.Status).IsRequired().HasMaxLength(20);
            e.Property(x => x.StatusReason).HasMaxLength(400);
            e.Property(x => x.InvoiceNumber).HasMaxLength(40);
            e.HasIndex(x => new { x.CreatedAt, x.Id }).IsDescending(true, false)
                .IncludeProperties(x => new { x.AccountId, x.Sku, x.Quantity, x.UnitPrice, x.Status, x.StatusReason, x.InvoiceNumber, x.UpdatedAt });
        });

        modelBuilder.Entity<Audit>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.EntityType).IsRequired().HasMaxLength(50);
            e.Property(x => x.Action).IsRequired().HasMaxLength(20);
            e.Property(x => x.FieldName).HasMaxLength(100);
            e.Property(x => x.Origin).HasMaxLength(10);
            e.HasIndex(x => new { x.EntityType, x.EntityId });
        });
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        ProjectAuditEntries();
        return await base.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private void ProjectAuditEntries()
    {
        var now = DateTimeOffset.UtcNow;
        var rows = new List<Audit>();

        foreach (var entry in ChangeTracker.Entries().ToList())
        {
            // Only audit the entity types the demo cares about; never audit
            // Audit rows themselves (would loop and double-write on every save).
            var (entityType, entityId, origin) = ResolveEntity(entry.Entity);
            if (entityType is null) continue;

            switch (entry.State)
            {
                case EntityState.Added:
                    rows.Add(new Audit
                    {
                        Id = Guid.NewGuid(),
                        EntityType = entityType,
                        EntityId = entityId,
                        Action = "Created",
                        NewValue = SnapshotJson(entry),
                        Timestamp = now,
                        Origin = origin,
                    });
                    break;

                case EntityState.Modified:
                    var deletedFlagChanged = false;
                    foreach (var prop in entry.Properties)
                    {
                        var name = prop.Metadata.Name;
                        if (name == "IsDeleted" && prop.IsModified
                            && Equals(prop.OriginalValue, false) && Equals(prop.CurrentValue, true))
                        {
                            deletedFlagChanged = true;
                            continue;
                        }
                        if (IgnoredProperties.Contains(name)) continue;
                        if (!prop.IsModified) continue;
                        if (Equals(prop.OriginalValue, prop.CurrentValue)) continue;

                        rows.Add(new Audit
                        {
                            Id = Guid.NewGuid(),
                            EntityType = entityType,
                            EntityId = entityId,
                            Action = "Updated",
                            FieldName = name,
                            OldValue = Format(prop.OriginalValue),
                            NewValue = Format(prop.CurrentValue),
                            Timestamp = now,
                            Origin = origin,
                        });
                    }
                    if (deletedFlagChanged)
                    {
                        rows.Add(new Audit
                        {
                            Id = Guid.NewGuid(),
                            EntityType = entityType,
                            EntityId = entityId,
                            Action = "Deleted",
                            Timestamp = now,
                            Origin = origin,
                        });
                    }
                    break;

                case EntityState.Deleted:
                    rows.Add(new Audit
                    {
                        Id = Guid.NewGuid(),
                        EntityType = entityType,
                        EntityId = entityId,
                        Action = "Deleted",
                        Timestamp = now,
                        Origin = origin,
                    });
                    break;
            }
        }

        if (rows.Count > 0) Audits.AddRange(rows);
    }

    private static (string? type, Guid id, string? origin) ResolveEntity(object entity) => entity switch
    {
        Account a => ("Account", a.Id, NullIfEmpty(a.Origin)),
        Contact c => ("Contact", c.Id, NullIfEmpty(c.Origin)),
        // An order is only ever placed in CRM; its later changes are the process manager's reports.
        Order o => ("Order", o.Id, "Crm"),
        _ => (null, Guid.Empty, null),
    };

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static string? Format(object? value) => value switch
    {
        null => null,
        DateTimeOffset dto => dto.ToString("O"),
        DateTime dt => dt.ToString("O"),
        _ => value.ToString(),
    };

    private static string SnapshotJson(EntityEntry entry)
    {
        var bag = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in entry.Properties)
        {
            var name = prop.Metadata.Name;
            if (IgnoredProperties.Contains(name)) continue;
            bag[name] = prop.CurrentValue;
        }
        return JsonConvert.SerializeObject(bag);
    }
}
