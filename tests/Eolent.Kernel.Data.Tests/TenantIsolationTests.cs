using System;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Tests;

public sealed class TenantIsolationTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private sealed class BillingContext(DbContextOptions<BillingContext> options, ITenantContext tenant, IModuleCatalog? catalog = null)
        : EolentDbContext(options, tenant, catalog)
    {
        public DbSet<Invoice> Invoices => Set<Invoice>();

        public DbSet<Currency> Currencies => Set<Currency>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Currency>();
        }
    }

    // EF builds the model once per context type, so each model-check test needs a type of its own.
    private sealed class DisagreeingContext(DbContextOptions<DisagreeingContext> options, ITenantContext tenant, IModuleCatalog catalog)
        : EolentDbContext(options, tenant, catalog)
    {
        public DbSet<Invoice> Invoices => Set<Invoice>();
    }

    private sealed class ReceiptContext(DbContextOptions<ReceiptContext> options, ITenantContext tenant, IModuleCatalog catalog)
        : EolentDbContext(options, tenant, catalog)
    {
        public DbSet<Receipt> Receipts => Set<Receipt>();
    }

    private static DbContextOptions<T> Options<T>(string database)
        where T : DbContext
        => new DbContextOptionsBuilder<T>().UseInMemoryDatabase(database).Options;

    private static BillingContext Context(string database) => new(Options<BillingContext>(database), new AmbientTenantContext());

    [Fact]
    public async Task A_tenant_sees_only_its_own_rows_and_a_row_of_another_tenant_looks_like_it_does_not_exist()
    {
        var database = Guid.NewGuid().ToString();
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Invoices.Add(new Invoice { Number = "A-1" });
            await db.SaveChangesAsync();
        }

        Guid foreignId;
        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            var own = new Invoice { Number = "B-1" };
            db.Invoices.Add(own);
            await db.SaveChangesAsync();
            foreignId = (await db.Invoices.IgnoreQueryFilters().SingleAsync(i => i.Number == "A-1")).Id;

            Assert.Equal(["B-1"], await db.Invoices.Select(i => i.Number).ToListAsync());
            Assert.Null(await db.Invoices.SingleOrDefaultAsync(i => i.Id == foreignId));
            Assert.Equal(1, await db.Invoices.CountAsync());
        }
    }

    [Fact]
    public async Task Find_by_key_in_a_fresh_context_does_not_return_a_row_of_another_tenant()
    {
        var database = Guid.NewGuid().ToString();
        Guid id;
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            var invoice = new Invoice { Number = "A-1" };
            db.Invoices.Add(invoice);
            await db.SaveChangesAsync();
            id = invoice.Id;
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            Assert.Null(await db.Invoices.FindAsync(id));
        }
    }

    [Fact]
    public async Task The_filter_follows_the_current_tenant_of_each_context_instance_not_the_first_one_that_built_the_model()
    {
        var database = Guid.NewGuid().ToString();
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Invoices.Add(new Invoice { Number = "A-1" });
            await db.SaveChangesAsync();
            Assert.Single(await db.Invoices.ToListAsync());
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            Assert.Empty(await db.Invoices.ToListAsync());
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            Assert.Single(await db.Invoices.ToListAsync());
        }
    }

    [Fact]
    public async Task A_query_with_no_tenant_fails_instead_of_reading_across_tenants()
    {
        await using var db = Context(Guid.NewGuid().ToString());

        await Assert.ThrowsAsync<TenantRequiredException>(() => db.Invoices.ToListAsync());
        await Assert.ThrowsAsync<TenantRequiredException>(() => db.Invoices.CountAsync());
    }

    [Fact]
    public async Task Saving_a_tenant_scoped_row_with_no_tenant_fails()
    {
        await using var db = Context(Guid.NewGuid().ToString());
        db.Invoices.Add(new Invoice { Number = "x" });

        await Assert.ThrowsAsync<TenantRequiredException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task A_row_is_stamped_with_the_current_tenant_and_cannot_be_added_for_another()
    {
        var database = Guid.NewGuid().ToString();
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            var invoice = new Invoice { Number = "A-1" };
            db.Invoices.Add(invoice);
            await db.SaveChangesAsync();
            Assert.Equal(TenantA, invoice.TenantId);

            db.Invoices.Add(new Invoice { Number = "forged", TenantId = TenantB });
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task The_tenant_of_a_row_is_immutable()
    {
        var database = Guid.NewGuid().ToString();
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Invoices.Add(new Invoice { Number = "A-1" });
            await db.SaveChangesAsync();

            var invoice = await db.Invoices.SingleAsync();
            invoice.TenantId = TenantB;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Contains("immutable", exception.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_row_of_another_tenant_cannot_be_updated_or_deleted_even_when_attached_by_hand()
    {
        var database = Guid.NewGuid().ToString();
        Guid id;
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            var invoice = new Invoice { Number = "A-1" };
            db.Invoices.Add(invoice);
            await db.SaveChangesAsync();
            id = invoice.Id;
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            var foreign = new Invoice { Id = id, TenantId = TenantA, Number = "hacked" };
            db.Invoices.Attach(foreign).State = EntityState.Modified;
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

            await using var db2 = Context(database);
            db2.Invoices.Remove(db2.Invoices.Attach(new Invoice { Id = id, TenantId = TenantA }).Entity);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db2.SaveChangesAsync());
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            Assert.Equal("A-1", (await db.Invoices.SingleAsync()).Number);
        }
    }

    [Fact]
    public async Task A_row_of_another_tenant_cannot_be_changed_by_attaching_it_with_a_forged_tenant_id()
    {
        var database = Guid.NewGuid().ToString();
        Guid id;
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            var invoice = new Invoice { Number = "A-1" };
            db.Invoices.Add(invoice);
            await db.SaveChangesAsync();
            id = invoice.Id;
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var update = Context(database);
            update.Invoices.Attach(new Invoice { Id = id, TenantId = TenantB, Number = "hacked" }).State = EntityState.Modified;
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => update.SaveChangesAsync());

            await using var delete = Context(database);
            delete.Invoices.Remove(delete.Invoices.Attach(new Invoice { Id = id, TenantId = TenantB }).Entity);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => delete.SaveChangesAsync());
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            Assert.Equal("A-1", (await db.Invoices.SingleAsync()).Number);
        }
    }

    [Fact]
    public async Task An_entity_that_is_not_tenant_scoped_is_not_filtered_and_needs_no_tenant()
    {
        var database = Guid.NewGuid().ToString();
        await using (var db = Context(database))
        {
            db.Currencies.Add(new Currency { Code = "CZK" });
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            Assert.Equal(["CZK"], await db.Currencies.Select(c => c.Code).ToListAsync());
        }
    }

    private static IModuleCatalog Catalog(string entitiesJson)
    {
        var manifest = $$"""{ "manifestVersion": "0.2", "name": "billing", "version": "0.1.0", "entities": {{entitiesJson}} }""";
        var services = new ServiceCollection();
        services.AddEolent(b => b.AddModule(new Json(manifest)));
        return services.BuildServiceProvider().GetRequiredService<IModuleCatalog>();
    }

    private sealed class Json(string json) : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(json, "billing", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    [Fact]
    public async Task The_model_is_accepted_when_it_agrees_with_the_manifest()
    {
        var catalog = Catalog("""[{ "name": "Invoice" }, { "name": "Currency", "tenancy": "none" }]""");
        await using var db = new BillingContext(Options<BillingContext>(Guid.NewGuid().ToString()), new AmbientTenantContext(), catalog);

        Assert.NotNull(db.Model.FindEntityType(typeof(Invoice)));
    }

    [Fact]
    public void A_tenant_scoped_entity_that_does_not_implement_ITenantScoped_stops_the_model_from_building()
    {
        var catalog = Catalog("""[{ "name": "Receipt" }]""");
        using var db = new ReceiptContext(Options<ReceiptContext>(Guid.NewGuid().ToString()), new AmbientTenantContext(), catalog);

        var exception = Assert.Throws<ManifestException>(() => db.Model);

        Assert.Contains("does not implement ITenantScoped", Assert.Single(exception.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void An_entity_that_is_tenant_scoped_in_code_but_none_in_the_manifest_stops_the_model_from_building()
    {
        var catalog = Catalog("""[{ "name": "Invoice", "tenancy": "none" }]""");
        using var db = new DisagreeingContext(Options<DisagreeingContext>(Guid.NewGuid().ToString()), new AmbientTenantContext(), catalog);

        var exception = Assert.Throws<ManifestException>(() => db.Model);

        Assert.Contains("implements ITenantScoped", Assert.Single(exception.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void Pascal_case_names_map_hyphenated_module_names_to_namespaces()
    {
        Assert.Equal("UserAdmin", ManifestNaming.PascalModule("user-admin"));
        Assert.Equal("Billing.Invoices", ManifestNaming.PascalModule("billing.invoices"));
    }
}
