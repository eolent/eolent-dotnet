using System.Collections.Generic;
using Eolent.Billing.Domain;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.Contract;

/// <summary>A small application context: one tenant-scoped entity, one that is not, and the outbox of the base context.</summary>
public sealed class BillingContext(DbContextOptions<BillingContext> options, ITenantContext tenant, IModuleCatalog? catalog = null, IEnumerable<IModuleModel>? models = null)
    : EolentDbContext(options, tenant, catalog, models)
{
    public DbSet<Invoice> Invoices => Set<Invoice>();

    public DbSet<Listed> Listed => Set<Listed>();

    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<Currency> Currencies => Set<Currency>();

    public DbSet<Charge> Charges => Set<Charge>();

    public DbSet<Ticket> Tickets => Set<Ticket>();

    public DbSet<Memo> Memos => Set<Memo>();

    public DbSet<LateEntity> Late => Set<LateEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Currency>();
        modelBuilder.Entity<Memo>().HasIndex(static n => new { n.TenantId, n.Code }).IsUnique();
        modelBuilder.Entity<Account>().HasIndex(static a => new { a.TenantId, a.Code }).IsUnique();
        modelBuilder.Entity<Badge>().HasIndex(static b => b.Code).IsUnique();
        modelBuilder.Entity<Charge>(charge => charge.OwnsMoney(static c => c.Price).OwnsMoney(static c => c.Tax));
        modelBuilder.Entity<LateEntity>(); // after the base call, on purpose
    }
}
